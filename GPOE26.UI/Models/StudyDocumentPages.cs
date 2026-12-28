using System.Text.RegularExpressions;

namespace GPOE26.UI.Models;

/// <summary>Page extraite d'un document personnel (PDF, livre, fiche Markdown ou code).</summary>
public sealed record StudyDocumentPage(int Number, string Text, int WordCount);

/// <summary>
/// Découpage paginé des documents extraits (<c>[p. N]</c>), extraction des citations cliquables
/// et recherche locale par mots-clés pour le lecteur split-screen et le mode hors ligne.
/// </summary>
public static partial class StudyDocumentPages
{
    [GeneratedRegex(@"(?:^|\n)\s*\[p\.\s*(\d+)\]\s*(?:\r?\n|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PageHeaderRegex();

    [GeneratedRegex(@"\[p\.?\s*(\d+)\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PageCiteRegex();

    [GeneratedRegex(@"[\p{L}\p{N}]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "le", "la", "les", "un", "une", "des", "du", "de", "d", "et", "ou", "en", "au", "aux",
        "ce", "cet", "cette", "ces", "se", "sa", "son", "ses", "mon", "ma", "mes", "ton", "ta", "tes",
        "que", "qui", "quoi", "dont", "dans", "sur", "sous", "avec", "sans", "pour", "par", "pas", "plus",
        "est", "sont", "etre", "être", "fait", "faire", "peut", "comment", "pourquoi", "quel", "quelle",
        "quels", "quelles", "explique", "expliquer", "resume", "résume", "résumer", "page", "document",
        "the", "and", "for", "with", "that", "this", "from", "what", "how", "why"
    };

    /// <summary>Découpe le texte extrait en pages numérotées à partir des marqueurs <c>[p. N]</c>.</summary>
    public static List<StudyDocumentPage> ParsePages(string? extractedText)
    {
        if (string.IsNullOrWhiteSpace(extractedText))
            return [];

        var normalized = extractedText.Replace("\r\n", "\n").Trim();
        var matches = PageHeaderRegex().Matches(normalized);
        if (matches.Count == 0)
            return [new StudyDocumentPage(1, normalized, CountWords(normalized))];

        var pages = new List<StudyDocumentPage>(matches.Count);
        for (var i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            if (!int.TryParse(m.Groups[1].Value, out var pageNum) || pageNum <= 0)
                pageNum = i + 1;

            var start = m.Index + m.Length;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : normalized.Length;
            var body = end > start ? normalized[start..end].Trim() : "";
            pages.Add(new StudyDocumentPage(pageNum, body, CountWords(body)));
        }

        return pages;
    }

    /// <summary>Extrait la liste ordonnée des numéros de pages cités sous la forme <c>[p. N]</c>.</summary>
    public static List<int> ExtractCitedPages(string? text, int? maxPage = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        var set = new SortedSet<int>();
        foreach (Match m in PageCiteRegex().Matches(text))
        {
            if (int.TryParse(m.Groups[1].Value, out var n) && n >= 1 && (maxPage is null || n <= maxPage.Value))
                set.Add(n);
        }
        return [.. set];
    }

    /// <summary>Sélectionne les pages les plus pertinentes pour une question ou recherche utilisateur.</summary>
    public static List<StudyDocumentPage> FindRelevantPages(
        IReadOnlyList<StudyDocumentPage> pages,
        string? query,
        int? activePage = null,
        int maxResults = 3)
    {
        if (pages.Count == 0 || maxResults <= 0)
            return [];

        var tokens = TokenizeQuery(query);
        if (tokens.Count == 0)
        {
            var ordered = new List<StudyDocumentPage>();
            if (activePage is { } ap && pages.FirstOrDefault(p => p.Number == ap) is { } current)
                ordered.Add(current);
            foreach (var p in pages)
            {
                if (ordered.Count >= maxResults) break;
                if (ordered.All(x => x.Number != p.Number))
                    ordered.Add(p);
            }
            return ordered;
        }

        var scored = pages
            .Select(p =>
            {
                var score = 0;
                foreach (var t in tokens)
                {
                    if (p.Text.Contains(t, StringComparison.OrdinalIgnoreCase))
                        score += t.Length >= 5 ? 3 : 2;
                }
                if (activePage is { } ap && p.Number == ap)
                    score += 1;
                return (Page: p, Score: score);
            })
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Page.Number)
            .Take(maxResults)
            .Select(x => x.Page)
            .ToList();

        if (scored.Count > 0)
            return scored;

        if (activePage is { } fallbackPage && pages.FirstOrDefault(p => p.Number == fallbackPage) is { } active)
            return [active];

        return pages.Take(maxResults).ToList();
    }

    private static List<string> TokenizeQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in TokenRegex().Matches(query))
        {
            var tok = m.Value;
            if (!StopWords.Contains(tok))
                set.Add(tok);
        }
        return [.. set];
    }

    private static int CountWords(string text) =>
        string.IsNullOrWhiteSpace(text) ? 0 : TokenRegex().Matches(text).Count;
}
