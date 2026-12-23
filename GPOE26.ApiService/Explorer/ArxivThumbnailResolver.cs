using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace GPOE26.ApiService.Explorer;

/// <summary>
/// Cache borné des vignettes / figures principales extraites des pages HTML officielles d'arXiv (https://arxiv.org/html/{id}).
/// </summary>
public sealed class ArxivThumbnailCache(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresAt, string? Url)> _entries = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxEntries = 500;
    public static readonly TimeSpan HitTtl = TimeSpan.FromMinutes(60);
    public static readonly TimeSpan MissTtl = TimeSpan.FromMinutes(20);

    public bool TryGet(string paperId, out string? url)
    {
        if (_entries.TryGetValue(paperId, out var entry) && entry.ExpiresAt > _time.GetUtcNow())
        {
            url = entry.Url;
            return true;
        }
        url = null;
        return false;
    }

    public void Set(string paperId, string? url)
    {
        var now = _time.GetUtcNow();
        if (_entries.Count >= MaxEntries)
        {
            foreach (var pair in _entries)
            {
                if (pair.Value.ExpiresAt <= now)
                    _entries.TryRemove(pair.Key, out _);
            }
            if (_entries.Count >= MaxEntries)
                _entries.Clear();
        }
        _entries[paperId] = (now + (url is null ? MissTtl : HitTtl), url);
    }
}

/// <summary>
/// Résout la première figure scientifique réelle d'un article arXiv depuis sa version HTML5 officielle
/// (https://arxiv.org/html/{id}). L'API Atom d'arXiv ne renvoie que du texte XML : ce résolveur rapide,
/// borné et mis en cache enrichit les cartes Explorer avec la vraie figure d'aperçu quand elle existe.
/// </summary>
public sealed class ArxivThumbnailResolver(HttpClient client, ArxivThumbnailCache cache)
{
    private static readonly Regex ImgSrcRegex = new(
        @"<img\b[^>]*?\bsrc\s*=\s*[""']([^""']+)[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private const int MaxHtmlBytes = 96 * 1024;

    public async Task<List<ArxivPaper>> EnrichAsync(
        IReadOnlyList<ArxivPaper> papers,
        int maxPapers,
        CancellationToken cancellationToken)
    {
        var result = papers.ToList();
        var count = Math.Min(result.Count, Math.Max(0, maxPapers));
        if (count == 0) return result;

        using var gate = new SemaphoreSlim(6);
        var tasks = Enumerable.Range(0, count).Select(async index =>
        {
            var paper = result[index];
            if (!string.IsNullOrWhiteSpace(paper.ThumbnailUrl))
                return;

            await gate.WaitAsync(cancellationToken);
            try
            {
                var thumb = await ResolveAsync(paper.Id, cancellationToken);
                if (!string.IsNullOrWhiteSpace(thumb))
                    result[index] = paper with { ThumbnailUrl = thumb };
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
        return result;
    }

    public async Task<string?> ResolveAsync(string paperId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(paperId))
            return null;

        if (cache.TryGet(paperId, out var cached))
            return cached;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(3));

            var relative = $"html/{Uri.EscapeDataString(paperId)}";
            using var response = await client.GetAsync(relative, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                cache.Set(paperId, null);
                return null;
            }

            var html = await ReadPrefixAsync(response.Content, MaxHtmlBytes, cts.Token);
            var baseUri = response.RequestMessage?.RequestUri ?? new Uri($"https://arxiv.org/html/{Uri.EscapeDataString(paperId)}/");
            var found = ExtractFirstFigureUrl(html, baseUri);
            cache.Set(paperId, found);
            return found;
        }
        catch
        {
            cache.Set(paperId, null);
            return null;
        }
    }

    /// <summary>Extrait la première image scientifique pertinente (hors logos, icônes SVG et URI data).</summary>
    public static string? ExtractFirstFigureUrl(string html, Uri baseUri)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;

        // S'assurer que la base se termine par '/' pour résoudre les chemins relatifs arXiv (ex. "2612.37754v1/img.png")
        var effectiveBase = baseUri.AbsoluteUri.EndsWith('/')
            ? baseUri
            : new Uri(baseUri.AbsoluteUri.Contains("/html/", StringComparison.OrdinalIgnoreCase)
                ? baseUri.AbsoluteUri[..(baseUri.AbsoluteUri.IndexOf("/html/", StringComparison.OrdinalIgnoreCase) + 6)]
                : baseUri.AbsoluteUri + "/");

        foreach (Match match in ImgSrcRegex.Matches(html))
        {
            var raw = match.Groups[1].Value.Trim();
            if (raw.Length == 0 || raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                continue;
            if (raw.Contains("static.arxiv.org", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("arxiv-logo", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("cornell", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("badge", StringComparison.OrdinalIgnoreCase)
                || raw.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
                continue;

            if (Uri.TryCreate(raw, UriKind.Absolute, out var absolute) && absolute.Scheme is "https" or "http")
                return absolute.AbsoluteUri;

            var resolvedBase = raw.Contains('/') ? effectiveBase : (baseUri.AbsoluteUri.EndsWith('/') ? baseUri : new Uri(baseUri.AbsoluteUri + "/"));
            if (Uri.TryCreate(resolvedBase, raw, out var resolved) && resolved.Scheme is "https" or "http")
                return resolved.AbsoluteUri;
        }

        return null;
    }

    private static async Task<string> ReadPrefixAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        var buffer = new byte[maxBytes];
        var total = 0;
        while (total < maxBytes)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, maxBytes - total), ct);
            if (read == 0) break;
            total += read;
        }
        return System.Text.Encoding.UTF8.GetString(buffer, 0, total);
    }
}
