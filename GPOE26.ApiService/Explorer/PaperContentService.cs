using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using GPOE26.ServiceDefaults.Llm;
using Microsoft.Extensions.Logging;
using UglyToad.PdfPig;

namespace GPOE26.ApiService.Explorer;

public sealed record PaperAuthorDto(
    string Name,
    string? ResearcherId = null,
    string? Affiliation = null,
    string? AvatarUrl = null,
    string? GoogleScholarUrl = null,
    bool Verified = false);

public sealed record PaperSectionDto(
    string Id,
    string? Number,
    string Title,
    int Level,
    int StartPage,
    int CharStart = 0,
    int CharEnd = 0);

public sealed record PaperFigureDto(
    string Url,
    string? Caption,
    int? PageNumber = null);

public sealed record PaperDetailDto(
    string Id,
    string Version,
    IReadOnlyList<string> Versions,
    string Title,
    IReadOnlyList<string> Authors,
    IReadOnlyList<PaperAuthorDto> EnrichedAuthors,
    string Abstract,
    DateTimeOffset PublishedAt,
    string Url,
    string PdfUrl,
    string? ThumbnailUrl,
    IReadOnlyList<string> Categories,
    string BibTeX,
    int PageCount,
    int Views,
    bool HasFullText,
    IReadOnlyList<PaperSectionDto> Sections,
    IReadOnlyList<PaperFigureDto> Figures);

public sealed record PaperOverviewDto(
    string PaperId,
    string Language,
    string Markdown,
    bool IsAiGenerated,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<PaperFigureDto> Figures,
    string? Notice = null);

public sealed record PaperFullTextDto(
    string Id,
    string Title,
    IReadOnlyList<string> Authors,
    string Abstract,
    int PageCount,
    IReadOnlyList<PaperSectionDto> Sections,
    IReadOnlyList<PaperFigureDto> Figures,
    string FullText);

public sealed record PaperContentCacheEntry(
    PaperDetailDto Detail,
    string FullText,
    IReadOnlyList<string> PageTexts,
    DateTimeOffset ExpiresAt);

public sealed class PaperContentCache(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, PaperContentCacheEntry> _papers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresAt, PaperOverviewDto Overview)> _overviews = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresAt, byte[] Bytes)> _pdfs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _views = new(StringComparer.OrdinalIgnoreCase);

    private const int MaxPapers = 80;
    private const int MaxPdfs = 24;
    public static readonly TimeSpan PaperTtl = TimeSpan.FromHours(2);
    public static readonly TimeSpan OverviewTtl = TimeSpan.FromHours(6);
    public static readonly TimeSpan PdfTtl = TimeSpan.FromMinutes(30);

    public int IncrementViews(string paperId) =>
        _views.AddOrUpdate(NormalizePaperId(paperId), 1, (_, current) => current + 1);

    public int GetViews(string paperId) =>
        _views.TryGetValue(NormalizePaperId(paperId), out var v) ? v : 0;

    public bool TryGetPaper(string paperId, out PaperContentCacheEntry entry)
    {
        var key = NormalizePaperId(paperId);
        if (_papers.TryGetValue(key, out var found) && found.ExpiresAt > _time.GetUtcNow())
        {
            entry = found;
            return true;
        }
        entry = null!;
        return false;
    }

    public void SetPaper(string paperId, PaperDetailDto detail, string fullText, IReadOnlyList<string> pageTexts)
    {
        var now = _time.GetUtcNow();
        if (_papers.Count >= MaxPapers)
        {
            foreach (var pair in _papers)
            {
                if (pair.Value.ExpiresAt <= now)
                    _papers.TryRemove(pair.Key, out _);
            }
            if (_papers.Count >= MaxPapers)
                _papers.Clear();
        }
        _papers[NormalizePaperId(paperId)] = new PaperContentCacheEntry(detail, fullText, pageTexts, now + PaperTtl);
    }

    public bool TryGetOverview(string paperId, string lang, out PaperOverviewDto overview)
    {
        var key = $"{NormalizePaperId(paperId)}:{NormalizeLang(lang)}";
        if (_overviews.TryGetValue(key, out var found) && found.ExpiresAt > _time.GetUtcNow())
        {
            overview = found.Overview;
            return true;
        }
        overview = null!;
        return false;
    }

    public void SetOverview(string paperId, string lang, PaperOverviewDto overview)
    {
        var now = _time.GetUtcNow();
        var key = $"{NormalizePaperId(paperId)}:{NormalizeLang(lang)}";
        if (_overviews.Count >= MaxPapers * 2)
        {
            foreach (var pair in _overviews)
            {
                if (pair.Value.ExpiresAt <= now)
                    _overviews.TryRemove(pair.Key, out _);
            }
        }
        _overviews[key] = (now + OverviewTtl, overview);
    }

    public bool TryGetPdf(string paperId, out byte[] bytes)
    {
        var key = NormalizePaperId(paperId);
        if (_pdfs.TryGetValue(key, out var found) && found.ExpiresAt > _time.GetUtcNow())
        {
            bytes = found.Bytes;
            return true;
        }
        bytes = [];
        return false;
    }

    public void SetPdf(string paperId, byte[] bytes)
    {
        var now = _time.GetUtcNow();
        if (_pdfs.Count >= MaxPdfs)
        {
            foreach (var pair in _pdfs)
            {
                if (pair.Value.ExpiresAt <= now)
                    _pdfs.TryRemove(pair.Key, out _);
            }
            if (_pdfs.Count >= MaxPdfs)
                _pdfs.Clear();
        }
        _pdfs[NormalizePaperId(paperId)] = (now + PdfTtl, bytes);
    }

    public static string NormalizePaperId(string raw)
    {
        var trimmed = (raw ?? "").Trim();
        trimmed = Regex.Replace(trimmed, @"^arxiv:", "", RegexOptions.IgnoreCase);
        trimmed = Regex.Replace(trimmed, @"v\d+$", "", RegexOptions.IgnoreCase);
        return trimmed;
    }

    public static string NormalizeLang(string? lang) =>
        string.Equals(lang?.Trim(), "en", StringComparison.OrdinalIgnoreCase) ? "en" : "fr";
}

/// <summary>
/// Charge le contenu complet d'un article arXiv (métadonnées Atom, figures &amp; sommaire HTML5,
/// texte intégral extrait du PDF page par page via PdfPig), génère le BibTeX et l'aperçu IA structuré
/// (AI Overview) avec citations de pages [pN], et expose la recherche plein texte pour l'assistant.
/// </summary>
public sealed class PaperContentService(
    IHttpClientFactory httpFactory,
    PaperContentCache cache,
    ArxivExplorerService explorer,
    ResearcherProfileService researchers,
    LlmClient? llm = null,
    ILogger<PaperContentService>? logger = null)
{
    private static readonly Regex ValidArxivIdRegex = new(
        @"^([a-z\-]+/\d{7}|\d{4}\.\d{4,5})(v\d+)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex VersionRegex = new(@"v(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HtmlHeadingRegex = new(
        @"<h([2-4])\b[^>]*?(?:id\s*=\s*[""']([^""']+)[""'])?[^>]*>(.*?)</h\1>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex HtmlFigureRegex = new(
        @"<figure\b[^>]*>(.*?)</figure>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex ImgSrcRegex = new(
        @"<img\b[^>]*?\bsrc\s*=\s*[""']([^""']+)[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FigCaptionRegex = new(
        @"<figcaption\b[^>]*>(.*?)</figcaption>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex NumberedHeadingRegex = new(
        @"^(?:(?<num>(?:\d+(?:\.\d+){0,2}|[A-Z](?:\.\d+){0,2}))\.?\s+)(?<title>[A-Z][^\n]{2,95})$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex StandardSectionRegex = new(
        @"^(Abstract|Introduction|Related Work|Background|Preliminaries|Method|Methodology|Approach|Architecture|Experiments?|Evaluation|Results?|Ablation(?:\s+Studies?)?|Discussion|Limitations?|Conclusion|References|Appendix)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private const long MaxPdfBytes = 30 * 1024 * 1024;
    private const int MaxHtmlBytes = 512 * 1024;
    private const int MaxExtractedPages = 80;

    public static bool IsValidArxivId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && ValidArxivIdRegex.IsMatch(PaperContentCache.NormalizePaperId(id));

    public async Task<PaperContentCacheEntry?> LoadPaperAsync(string paperId, bool recordView, CancellationToken ct)
    {
        var normalized = PaperContentCache.NormalizePaperId(paperId);
        if (!IsValidArxivId(normalized))
            return null;

        if (cache.TryGetPaper(normalized, out var cached))
        {
            if (recordView)
            {
                var views = cache.IncrementViews(normalized);
                cached = cached with { Detail = cached.Detail with { Views = views } };
            }
            return cached;
        }

        var metadata = await FetchArxivMetadataAsync(normalized, ct);
        if (metadata is null)
            return null;

        // Lancer en parallèle : extraction PDF (texte intégral), HTML5 (figures + sections propres), enrichissement auteurs
        var pdfTask = FetchAndExtractPdfAsync(normalized, ct);
        var htmlTask = FetchHtmlStructureAsync(normalized, ct);
        var authorsTask = researchers.EnrichAuthorsAsync(metadata.Authors, maxResolve: 6, ct);

        await Task.WhenAll(pdfTask, htmlTask, authorsTask);

        var (pageTexts, fullText) = pdfTask.Result;
        var (htmlSections, htmlFigures) = htmlTask.Result;
        var enrichedAuthors = authorsTask.Result;

        var sections = BuildSections(htmlSections, pageTexts, fullText);
        var thumb = htmlFigures.FirstOrDefault()?.Url;
        var viewsCount = recordView ? cache.IncrementViews(normalized) : Math.Max(1, cache.GetViews(normalized));
        var bibtex = BuildBibTeX(metadata.Id, metadata.Title, metadata.Authors, metadata.PublishedAt);

        var detail = new PaperDetailDto(
            Id: metadata.Id,
            Version: metadata.Version,
            Versions: metadata.Versions,
            Title: metadata.Title,
            Authors: metadata.Authors,
            EnrichedAuthors: enrichedAuthors,
            Abstract: metadata.Abstract,
            PublishedAt: metadata.PublishedAt,
            Url: metadata.Url,
            PdfUrl: $"https://arxiv.org/pdf/{Uri.EscapeDataString(metadata.Id)}.pdf",
            ThumbnailUrl: thumb,
            Categories: metadata.Categories,
            BibTeX: bibtex,
            PageCount: pageTexts.Count,
            Views: viewsCount,
            HasFullText: !string.IsNullOrWhiteSpace(fullText),
            Sections: sections,
            Figures: htmlFigures);

        cache.SetPaper(normalized, detail, fullText, pageTexts);
        return cache.TryGetPaper(normalized, out var stored) ? stored : new PaperContentCacheEntry(detail, fullText, pageTexts, DateTimeOffset.UtcNow.AddHours(2));
    }

    public async Task<byte[]?> GetPdfBytesAsync(string paperId, CancellationToken ct)
    {
        var normalized = PaperContentCache.NormalizePaperId(paperId);
        if (!IsValidArxivId(normalized))
            return null;

        if (cache.TryGetPdf(normalized, out var cached))
            return cached;

        try
        {
            var client = httpFactory.CreateClient("arxiv-web");
            using var response = await client.GetAsync($"pdf/{Uri.EscapeDataString(normalized)}.pdf", HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                return null;

            if (response.Content.Headers.ContentLength is > MaxPdfBytes)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            var buffer = new byte[32 * 1024];
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > MaxPdfBytes) return null;
                ms.Write(buffer, 0, read);
            }

            var bytes = ms.ToArray();
            if (bytes.Length < 4 || bytes[0] != (byte)'%' || bytes[1] != (byte)'P' || bytes[2] != (byte)'D' || bytes[3] != (byte)'F')
                return null;

            cache.SetPdf(normalized, bytes);
            return bytes;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            logger?.LogWarning(ex, "Impossible de télécharger le PDF arXiv:{PaperId}", normalized);
            return null;
        }
    }

    public async Task<PaperOverviewDto?> GetOrGenerateOverviewAsync(
        string paperId,
        string? language,
        bool forceRegenerate,
        CancellationToken ct)
    {
        var normalized = PaperContentCache.NormalizePaperId(paperId);
        var lang = PaperContentCache.NormalizeLang(language);
        if (!IsValidArxivId(normalized))
            return null;

        if (!forceRegenerate && cache.TryGetOverview(normalized, lang, out var cached))
            return cached;

        var loaded = await LoadPaperAsync(normalized, recordView: false, ct);
        if (loaded is null)
            return null;

        var detail = loaded.Detail;
        var hasFullText = !string.IsNullOrWhiteSpace(loaded.FullText);

        if (llm is not null && llm.IsConfigured)
        {
            try
            {
                var contextText = BuildOverviewContext(detail, loaded.FullText, loaded.PageTexts);
                var langInstruction = lang == "en"
                    ? "Write the entire overview in clear, idiomatic academic English."
                    : "Rédige l'intégralité de cet aperçu en français clair, rigoureux et fluide (comme un article éditorial scientifique).";

                var systemPrompt = $"""
                    Tu rédiges un « AI Overview » éditorial approfondi (style alphaXiv) à partir du texte intégral d'un article scientifique.
                    - {langInstruction}
                    - Ne te contente JAMAIS de paraphraser l'abstract : explique le problème concret, l'intuition centrale, l'architecture ou la méthode étape par étape, les résultats clés chiffrés (benchmarks, ablations) et les limites réelles tirées du texte intégral.
                    - Insère des citations de pages précises sous la forme [p1], [p4], [p7] là où les résultats ou mécanismes apparaissent dans le PDF.
                    - Structure le texte en 4 à 6 sections claires avec des titres `## ...` informatifs (pas de titre H1, il est déjà affiché en haut de la page).
                    - Utilise LaTeX ($...$, $$...$$) pour les équations clés si pertinent, et des tableaux Markdown concis pour comparer les résultats importants.
                    - Reste 100 % fidèle au texte source : n'invente aucun chiffre ni référence absente.
                    """;

                var userPrompt = $"""
                    Article : {detail.Title}
                    Auteurs : {string.Join(", ", detail.Authors)}
                    arXiv : {detail.Id} ({detail.PageCount} pages)

                    Résumé officiel :
                    {detail.Abstract}

                    Sommaire détecté :
                    {string.Join("\n", detail.Sections.Take(20).Select(s => $"- {(string.IsNullOrEmpty(s.Number) ? "" : s.Number + " ")}{s.Title} (p. {s.StartPage})"))}

                    Extrait structuré du texte intégral :
                    {contextText}
                    """;

                var generated = await llm.CompleteAsync(
                    [new LlmMessage("system", systemPrompt), new LlmMessage("user", userPrompt)],
                    maxTokens: 2800,
                    temperature: 0.35,
                    ct: ct);

                var cleaned = LlmClient.StripThinking(generated)?.Trim();
                if (!string.IsNullOrWhiteSpace(cleaned))
                {
                    var dto = new PaperOverviewDto(
                        PaperId: detail.Id,
                        Language: lang,
                        Markdown: cleaned,
                        IsAiGenerated: true,
                        GeneratedAt: DateTimeOffset.UtcNow,
                        Figures: detail.Figures.Take(4).ToList());
                    cache.SetOverview(normalized, lang, dto);
                    return dto;
                }
            }
            catch (Exception ex) when (ex is LlmUnavailableException or HttpRequestException or TaskCanceledException)
            {
                logger?.LogWarning(ex, "Génération AI Overview impossible pour arXiv:{PaperId}, repli structuré", normalized);
            }
        }

        // Repli structuré basé sur le texte intégral extrait (jamais uniquement l'abstract si le PDF est disponible)
        var fallbackMarkdown = BuildStructuredFallbackOverview(detail, loaded.PageTexts, lang);
        var fallback = new PaperOverviewDto(
            PaperId: detail.Id,
            Language: lang,
            Markdown: fallbackMarkdown,
            IsAiGenerated: false,
            GeneratedAt: DateTimeOffset.UtcNow,
            Figures: detail.Figures.Take(4).ToList(),
            Notice: hasFullText
                ? (lang == "en"
                    ? "Structured overview extracted directly from the full PDF (configure an LLM key for narrative AI synthesis)."
                    : "Synthèse structurée extraite directement du texte intégral du PDF (configurez une clé LLM pour une rédaction narrative IA).")
                : null);
        cache.SetOverview(normalized, lang, fallback);
        return fallback;
    }

    public async Task<IReadOnlyList<ArxivPaper>> GetRelatedPapersAsync(string paperId, CancellationToken ct)
    {
        var loaded = await LoadPaperAsync(paperId, recordView: false, ct);
        if (loaded is null)
            return [];

        var keywords = ExtractTitleKeywords(loaded.Detail.Title);
        if (string.IsNullOrWhiteSpace(keywords))
            return [];

        try
        {
            var res = await explorer.SearchAsync(
                new ArxivSearchRequest(keywords, "latest", null, null, null, false, null, Limit: 8),
                null,
                null,
                ct);

            return res.Papers
                .Where(p => !string.Equals(PaperContentCache.NormalizePaperId(p.Id), loaded.Detail.Id, StringComparison.OrdinalIgnoreCase))
                .Take(5)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>Recherche les passages les plus pertinents dans le texte intégral paginé d'un article.</summary>
    public static IReadOnlyList<(int PageNumber, string Excerpt)> SearchPassages(
        IReadOnlyList<string> pageTexts,
        string query,
        int maxPassages = 6,
        int maxCharsPerPassage = 1600)
    {
        if (pageTexts.Count == 0) return [];

        var terms = Tokenize(query).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var scored = new List<(int Page, double Score, string Text)>();

        for (var i = 0; i < pageTexts.Count; i++)
        {
            var pageText = pageTexts[i];
            if (string.IsNullOrWhiteSpace(pageText)) continue;

            // Découper chaque page en blocs pour cibler précisément le bon paragraphe
            var chunks = SplitChunks(pageText, maxCharsPerPassage);
            foreach (var chunk in chunks)
            {
                var tokens = Tokenize(chunk).ToList();
                if (tokens.Count == 0) continue;

                double score = 0;
                if (terms.Count > 0)
                {
                    var matchedDistinct = 0;
                    foreach (var term in terms)
                    {
                        var count = tokens.Count(t => t.Equals(term, StringComparison.OrdinalIgnoreCase) || t.StartsWith(term, StringComparison.OrdinalIgnoreCase));
                        if (count > 0)
                        {
                            matchedDistinct++;
                            score += 1.0 + Math.Log(1 + count);
                        }
                    }
                    score += matchedDistinct * 1.5;
                }
                else
                {
                    score = i < 3 ? 2.0 : 1.0;
                }

                if (score > 0)
                    scored.Add((i + 1, score, chunk));
            }
        }

        if (scored.Count == 0)
        {
            return pageTexts
                .Take(Math.Min(maxPassages, pageTexts.Count))
                .Select((text, idx) => (idx + 1, TrimText(text, maxCharsPerPassage)))
                .ToList();
        }

        return scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Page)
            .Take(maxPassages)
            .OrderBy(x => x.Page)
            .Select(x => (x.Page, x.Text))
            .ToList();
    }

    /// <summary>Extrait le contenu d'une section précise (par numéro ou titre) depuis les pages extraites.</summary>
    public static string? ReadSection(
        IReadOnlyList<PaperSectionDto> sections,
        IReadOnlyList<string> pageTexts,
        string sectionQuery,
        int maxChars = 6000)
    {
        if (sections.Count == 0 || pageTexts.Count == 0 || string.IsNullOrWhiteSpace(sectionQuery))
            return null;

        var needle = sectionQuery.Trim();
        var matchIdx = -1;
        for (var i = 0; i < sections.Count; i++)
        {
            var s = sections[i];
            if (string.Equals(s.Id, needle, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Number, needle, StringComparison.OrdinalIgnoreCase)
                || s.Title.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                matchIdx = i;
                break;
            }
        }

        if (matchIdx < 0) return null;

        var startPage = Math.Clamp(sections[matchIdx].StartPage, 1, pageTexts.Count);
        var endPage = matchIdx + 1 < sections.Count
            ? Math.Clamp(sections[matchIdx + 1].StartPage, startPage, pageTexts.Count)
            : Math.Min(pageTexts.Count, startPage + 2);

        var sb = new StringBuilder();
        for (var p = startPage; p <= endPage && sb.Length < maxChars; p++)
        {
            sb.Append("[p. ").Append(p).AppendLine("]");
            sb.AppendLine(pageTexts[p - 1]);
        }
        return TrimText(sb.ToString(), maxChars);
    }

    public static string BuildBibTeX(string id, string title, IReadOnlyList<string> authors, DateTimeOffset publishedAt)
    {
        var year = publishedAt.Year > 1990 ? publishedAt.Year : DateTimeOffset.UtcNow.Year;
        var firstAuthor = authors.FirstOrDefault() ?? "author";
        var lastName = firstAuthor.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "author";
        var slugAuthor = Regex.Replace(lastName.ToLowerInvariant(), @"[^a-z0-9]", "");
        var firstWord = Regex.Replace(
            title.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(w => w.Length > 3)?.ToLowerInvariant() ?? "paper",
            @"[^a-z0-9]", "");
        var key = $"{(slugAuthor.Length > 0 ? slugAuthor : "arxiv")}{year}{firstWord}";
        var authorsLine = string.Join(" and ", authors);
        var safeTitle = title.Replace("{", "\\{").Replace("}", "\\}");

        return $$"""
            @misc{{{key}},
              title={{{safeTitle}}},
              author={{{authorsLine}}},
              year={{{year}}},
              eprint={{{id}}},
              archivePrefix={arXiv},
              url={https://arxiv.org/abs/{{id}}}
            }
            """;
    }

    public static IReadOnlyList<PaperSectionDto> ExtractSectionsFromPages(IReadOnlyList<string> pageTexts)
    {
        var sections = new List<PaperSectionDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var p = 0; p < pageTexts.Count; p++)
        {
            var lines = pageTexts[p].Split('\n');
            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();
                if (line.Length is < 3 or > 110) continue;
                if (line.EndsWith('.') && !NumberedHeadingRegex.IsMatch(line)) continue;

                var numMatch = NumberedHeadingRegex.Match(line);
                if (numMatch.Success)
                {
                    var num = numMatch.Groups["num"].Value.TrimEnd('.');
                    var title = numMatch.Groups["title"].Value.Trim();
                    if (title.Length < 3 || title.Count(char.IsDigit) > title.Length / 2) continue;
                    var level = num.Count(c => c == '.') switch { 0 => 1, 1 => 2, _ => 3 };
                    var id = $"section-{sections.Count + 1}";
                    if (seen.Add($"{num}:{title}"))
                        sections.Add(new PaperSectionDto(id, num, title, level, p + 1));
                    continue;
                }

                if (StandardSectionRegex.IsMatch(line) && seen.Add(line))
                {
                    sections.Add(new PaperSectionDto($"section-{sections.Count + 1}", null, line, 1, p + 1));
                }
            }
        }

        return sections.Take(60).ToList();
    }

    private sealed record ArxivAtomMetadata(
        string Id,
        string Version,
        IReadOnlyList<string> Versions,
        string Title,
        IReadOnlyList<string> Authors,
        string Abstract,
        DateTimeOffset PublishedAt,
        string Url,
        IReadOnlyList<string> Categories);

    private async Task<ArxivAtomMetadata?> FetchArxivMetadataAsync(string normalizedId, CancellationToken ct)
    {
        try
        {
            var client = httpFactory.CreateClient("arxiv-api");
            using var response = await client.GetAsync($"api/query?id_list={Uri.EscapeDataString(normalizedId)}", ct);
            if (!response.IsSuccessStatusCode)
                return null;

            var xml = await response.Content.ReadAsStringAsync(ct);
            var doc = XDocument.Parse(xml);
            var entry = doc.Root?.Elements(Atom + "entry").FirstOrDefault();
            if (entry is null) return null;

            var link = entry.Element(Atom + "id")?.Value.Trim() ?? $"https://arxiv.org/abs/{normalizedId}";
            var rawId = link.Split('/').LastOrDefault() ?? normalizedId;
            var versionMatch = VersionRegex.Match(rawId);
            var versionNum = versionMatch.Success && int.TryParse(versionMatch.Groups[1].Value, out var v) ? v : 1;
            var version = $"v{versionNum}";
            var versions = Enumerable.Range(1, Math.Max(1, versionNum)).Select(i => $"v{i}").ToArray();

            var title = NormalizeSpaces(entry.Element(Atom + "title")?.Value);
            var abs = NormalizeSpaces(entry.Element(Atom + "summary")?.Value);
            if (string.IsNullOrWhiteSpace(title)) return null;

            var authors = entry.Elements(Atom + "author")
                .Select(a => NormalizeSpaces(a.Element(Atom + "name")?.Value))
                .Where(n => n.Length > 0)
                .ToArray();

            var publishedRaw = entry.Element(Atom + "published")?.Value;
            var published = DateTimeOffset.TryParse(publishedRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
                ? dt
                : DateTimeOffset.UtcNow;

            var categories = entry.Elements(Atom + "category")
                .Select(c => c.Attribute("term")?.Value?.Trim())
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            return new ArxivAtomMetadata(normalizedId, version, versions, title, authors, abs, published, link, categories);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
        {
            logger?.LogWarning(ex, "Échec chargement métadonnées arXiv:{PaperId}", normalizedId);
            return null;
        }
    }

    private async Task<(IReadOnlyList<string> PageTexts, string FullText)> FetchAndExtractPdfAsync(string normalizedId, CancellationToken ct)
    {
        var pdfBytes = await GetPdfBytesAsync(normalizedId, ct);
        if (pdfBytes is null || pdfBytes.Length == 0)
            return ([], "");

        try
        {
            using var ms = new MemoryStream(pdfBytes);
            using var doc = PdfDocument.Open(ms);
            var pages = new List<string>();
            var sb = new StringBuilder();
            var count = 0;

            foreach (var page in doc.GetPages())
            {
                if (++count > MaxExtractedPages) break;
                var raw = page.Text ?? "";
                var cleaned = CleanPdfPageText(raw);
                pages.Add(cleaned);
                if (cleaned.Length > 0)
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append("[p. ").Append(page.Number).AppendLine("]");
                    sb.AppendLine(cleaned);
                }
            }

            return (pages, sb.ToString().Trim());
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Extraction PdfPig échouée pour arXiv:{PaperId}", normalizedId);
            return ([], "");
        }
    }

    private async Task<(IReadOnlyList<PaperSectionDto> Sections, IReadOnlyList<PaperFigureDto> Figures)> FetchHtmlStructureAsync(
        string normalizedId, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));

            var client = httpFactory.CreateClient("arxiv-web");
            using var response = await client.GetAsync($"html/{Uri.EscapeDataString(normalizedId)}", HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!response.IsSuccessStatusCode)
                return ([], []);

            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
            var buffer = new byte[MaxHtmlBytes];
            var total = 0;
            while (total < MaxHtmlBytes)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total, MaxHtmlBytes - total), cts.Token);
                if (read == 0) break;
                total += read;
            }
            var html = Encoding.UTF8.GetString(buffer, 0, total);
            var baseUri = response.RequestMessage?.RequestUri ?? new Uri($"https://arxiv.org/html/{Uri.EscapeDataString(normalizedId)}/");
            var effectiveBase = baseUri.AbsoluteUri.EndsWith('/')
                ? baseUri
                : new Uri(baseUri.AbsoluteUri.Contains("/html/", StringComparison.OrdinalIgnoreCase)
                    ? baseUri.AbsoluteUri[..(baseUri.AbsoluteUri.IndexOf("/html/", StringComparison.OrdinalIgnoreCase) + 6)]
                    : baseUri.AbsoluteUri + "/");

            var sections = new List<PaperSectionDto>();
            foreach (Match m in HtmlHeadingRegex.Matches(html))
            {
                var level = Math.Clamp(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) - 1, 1, 3);
                var rawText = StripHtml(m.Groups[3].Value);
                if (string.IsNullOrWhiteSpace(rawText) || rawText.Length > 120) continue;
                if (rawText.Equals("Abstract", StringComparison.OrdinalIgnoreCase) && sections.Count == 0) continue;

                string? number = null;
                var title = rawText;
                var numMatch = NumberedHeadingRegex.Match(rawText);
                if (numMatch.Success)
                {
                    number = numMatch.Groups["num"].Value.TrimEnd('.');
                    title = numMatch.Groups["title"].Value.Trim();
                }

                var id = string.IsNullOrWhiteSpace(m.Groups[2].Value) ? $"section-{sections.Count + 1}" : m.Groups[2].Value;
                sections.Add(new PaperSectionDto(id, number, title, level, StartPage: 1));
                if (sections.Count >= 60) break;
            }

            var figures = new List<PaperFigureDto>();
            var seenImg = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match figMatch in HtmlFigureRegex.Matches(html))
            {
                var figHtml = figMatch.Groups[1].Value;
                var imgMatch = ImgSrcRegex.Match(figHtml);
                if (!imgMatch.Success) continue;
                var resolved = ResolveFigureUrl(imgMatch.Groups[1].Value.Trim(), baseUri, effectiveBase);
                if (resolved is null || !seenImg.Add(resolved)) continue;

                var capMatch = FigCaptionRegex.Match(figHtml);
                var caption = capMatch.Success ? TrimText(StripHtml(capMatch.Groups[1].Value), 380) : null;
                figures.Add(new PaperFigureDto(resolved, caption));
                if (figures.Count >= 8) break;
            }

            // Repli sur la première figure si aucune balise <figure>
            if (figures.Count == 0)
            {
                var first = ArxivThumbnailResolver.ExtractFirstFigureUrl(html, baseUri);
                if (first is not null)
                    figures.Add(new PaperFigureDto(first, null));
            }

            return (sections, figures);
        }
        catch
        {
            return ([], []);
        }
    }

    private static IReadOnlyList<PaperSectionDto> BuildSections(
        IReadOnlyList<PaperSectionDto> htmlSections,
        IReadOnlyList<string> pageTexts,
        string fullText)
    {
        if (htmlSections.Count > 0)
        {
            // Aligner chaque section HTML5 sur sa vraie page dans le PDF extrait
            var aligned = new List<PaperSectionDto>(htmlSections.Count);
            var lastPage = 1;
            foreach (var sec in htmlSections)
            {
                var foundPage = FindSectionPage(pageTexts, sec.Number, sec.Title, lastPage);
                if (foundPage > 0) lastPage = foundPage;
                aligned.Add(sec with { StartPage = lastPage });
            }
            return aligned;
        }

        if (pageTexts.Count > 0)
            return ExtractSectionsFromPages(pageTexts);

        return [];
    }

    private static int FindSectionPage(IReadOnlyList<string> pageTexts, string? number, string title, int startFromPage)
    {
        if (pageTexts.Count == 0) return 1;
        var cleanTitle = title.Trim();
        var needleWithNum = string.IsNullOrWhiteSpace(number) ? cleanTitle : $"{number} {cleanTitle}";

        for (var i = Math.Max(0, startFromPage - 1); i < pageTexts.Count; i++)
        {
            if (pageTexts[i].Contains(needleWithNum, StringComparison.OrdinalIgnoreCase)
                || (cleanTitle.Length >= 6 && pageTexts[i].Contains(cleanTitle, StringComparison.OrdinalIgnoreCase)))
                return i + 1;
        }
        return startFromPage;
    }

    private static string BuildOverviewContext(PaperDetailDto detail, string fullText, IReadOnlyList<string> pageTexts)
    {
        if (pageTexts.Count == 0)
            return detail.Abstract;

        // Sélectionner un panorama représentatif de tout l'article (début, méthode au milieu, résultats/conclusion à la fin)
        const int maxBudget = 24000;
        if (fullText.Length <= maxBudget)
            return fullText;

        var sb = new StringBuilder();
        var total = pageTexts.Count;
        var picked = new SortedSet<int>();

        // Toujours pages 1..4 (intro + début méthode)
        for (var p = 0; p < Math.Min(4, total); p++) picked.Add(p);
        // Pages clés du milieu (méthode + évaluation)
        if (total > 6)
        {
            picked.Add(total / 3);
            picked.Add(total / 2);
            picked.Add((total * 2) / 3);
        }
        // Dernières pages utiles avant les références (résultats + conclusion)
        var conclusionIdx = Math.Max(0, total - 3);
        for (var p = total - 1; p >= 0; p--)
        {
            if (pageTexts[p].Contains("Conclusion", StringComparison.OrdinalIgnoreCase))
            {
                conclusionIdx = p;
                break;
            }
        }
        picked.Add(conclusionIdx);
        if (conclusionIdx > 0) picked.Add(conclusionIdx - 1);

        var perPage = Math.Max(1400, maxBudget / Math.Max(1, picked.Count));
        foreach (var idx in picked)
        {
            sb.Append("[p. ").Append(idx + 1).AppendLine("]");
            sb.AppendLine(TrimText(pageTexts[idx], perPage));
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string BuildStructuredFallbackOverview(PaperDetailDto detail, IReadOnlyList<string> pageTexts, string lang)
    {
        var sb = new StringBuilder();
        var isEn = lang == "en";

        sb.AppendLine(isEn ? "## Core Contribution" : "## Contribution principale");
        sb.AppendLine($"{detail.Abstract} [p1]");
        sb.AppendLine();

        if (detail.Sections.Count > 0)
        {
            sb.AppendLine(isEn ? "## Paper Structure & Key Sections" : "## Structure et sections clés de l'article");
            foreach (var sec in detail.Sections.Where(s => s.Level <= 2).Take(12))
            {
                var prefix = string.IsNullOrWhiteSpace(sec.Number) ? "" : $"**{sec.Number}** ";
                var snippet = "";
                if (pageTexts.Count >= sec.StartPage)
                {
                    var page = pageTexts[sec.StartPage - 1];
                    var idx = page.IndexOf(sec.Title, StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        var after = page[Math.Min(page.Length, idx + sec.Title.Length)..].Trim();
                        snippet = after.Length > 0 ? " — " + TrimText(NormalizeSpaces(after), 220) : "";
                    }
                }
                sb.AppendLine($"- {prefix}**{sec.Title}** [p{sec.StartPage}]{snippet}");
            }
            sb.AppendLine();
        }

        if (pageTexts.Count > 2)
        {
            var conclusion = pageTexts
                .Select((text, idx) => (Page: idx + 1, Text: text))
                .FirstOrDefault(p => p.Text.Contains("Conclusion", StringComparison.OrdinalIgnoreCase));

            if (conclusion.Page > 0)
            {
                var idx = conclusion.Text.IndexOf("Conclusion", StringComparison.OrdinalIgnoreCase);
                var excerpt = TrimText(NormalizeSpaces(conclusion.Text[idx..]), 700);
                sb.AppendLine(isEn ? "## Conclusion Excerpt" : "## Extrait de la conclusion");
                sb.AppendLine($"{excerpt} [p{conclusion.Page}]");
            }
        }

        return sb.ToString().Trim();
    }

    private static string? ResolveFigureUrl(string raw, Uri baseUri, Uri effectiveBase)
    {
        if (raw.Length == 0 || raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return null;
        if (raw.Contains("static.arxiv.org", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("arxiv-logo", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("cornell", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("badge", StringComparison.OrdinalIgnoreCase)
            || raw.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            return null;

        if (Uri.TryCreate(raw, UriKind.Absolute, out var abs) && abs.Scheme is "https" or "http")
            return abs.AbsoluteUri;

        var resolvedBase = raw.Contains('/') ? effectiveBase : (baseUri.AbsoluteUri.EndsWith('/') ? baseUri : new Uri(baseUri.AbsoluteUri + "/"));
        return Uri.TryCreate(resolvedBase, raw, out var resolved) && resolved.Scheme is "https" or "http"
            ? resolved.AbsoluteUri
            : null;
    }

    private static string ExtractTitleKeywords(string title)
    {
        var stopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "the", "and", "for", "with", "from", "that", "this", "into", "over", "using", "via",
            "toward", "towards", "based", "beyond", "under", "through", "models", "model", "learning"
        };
        var words = Regex.Matches(title, @"[A-Za-z0-9\-]{3,}")
            .Select(m => m.Value)
            .Where(w => !stopWords.Contains(w))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5);
        return string.Join(' ', words);
    }

    private static string CleanPdfPageText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var normalized = raw.Replace("\r\n", "\n").Replace('\r', '\n');
        normalized = Regex.Replace(normalized, @"[ \t]+", " ");
        normalized = Regex.Replace(normalized, @"\n{3,}", "\n\n");
        return normalized.Trim();
    }

    private static IEnumerable<string> SplitChunks(string text, int maxChars)
    {
        if (text.Length <= maxChars)
        {
            yield return text;
            yield break;
        }
        var offset = 0;
        while (offset < text.Length)
        {
            var len = Math.Min(maxChars, text.Length - offset);
            if (offset + len < text.Length)
            {
                var breakAt = text.LastIndexOf('\n', offset + len, Math.Min(300, len));
                if (breakAt > offset + maxChars / 2) len = breakAt - offset;
            }
            yield return text.Substring(offset, len).Trim();
            offset += Math.Max(1, len);
        }
    }

    private static IEnumerable<string> Tokenize(string text) =>
        Regex.Matches(text.ToLowerInvariant(), @"[\p{L}\p{N}]{3,}")
            .Select(m => m.Value)
            .Where(w => w is not ("the" or "and" or "for" or "les" or "des" or "une" or "dans" or "pour" or "avec" or "sur" or "par" or "est" or "sont" or "this" or "that" or "from" or "with" or "que" or "qui"));

    private static string StripHtml(string html)
    {
        var text = Regex.Replace(html, @"<[^>]+>", " ");
        return NormalizeSpaces(WebUtility.HtmlDecode(text));
    }

    private static string NormalizeSpaces(string? value) =>
        string.Join(' ', (value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string TrimText(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[..(maxChars - 1)].TrimEnd() + "…";
}
