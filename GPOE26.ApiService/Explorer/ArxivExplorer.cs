using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Options;

namespace GPOE26.ApiService.Explorer;

public sealed record ArxivPaper(
    string Id,
    string Title,
    IReadOnlyList<string> Authors,
    string Abstract,
    DateTimeOffset PublishedAt,
    string Url,
    string? ThumbnailUrl = null);

public sealed record ArxivRankRequest(
    string Query,
    string? Level,
    string? Goal,
    IReadOnlyList<string> Subjects,
    bool UseHistory,
    IReadOnlyList<string> History,
    IReadOnlyList<ArxivPaper> Papers,
    string? LevelBand = null,
    IReadOnlyList<string>? DocumentTypes = null,
    IReadOnlyList<string>? Interests = null,
    IReadOnlyList<ArxivRecommendationInteraction>? Interactions = null);

public sealed record ArxivRecommendationInteraction(
    string Catalog,
    string ItemId,
    string Action,
    string? Feedback);

public sealed record ArxivRecommendationContext(
    string? Level,
    string? LevelBand,
    string? Goal,
    IReadOnlyList<string> Subjects,
    IReadOnlyList<string> DocumentTypes,
    IReadOnlyList<string> Interests,
    IReadOnlyList<ArxivRecommendationInteraction> Interactions);

public sealed record ArxivRecommendationContextResult(ArxivRecommendationContext? Context, string? Error);

public sealed record ArxivRankedPaper(string Id, string Reason);
public sealed record ArxivRankResult(IReadOnlyList<ArxivRankedPaper>? Papers, string? Error);
public sealed record ArxivSearchRequest(
    string Query,
    string Mode,
    string? Level,
    string? Goal,
    IReadOnlyList<string>? Subjects,
    bool UseHistory,
    IReadOnlyList<string>? History,
    int? Limit = null);

public sealed record ArxivSearchResult(
    IReadOnlyList<ArxivPaper> Papers,
    string Mode,
    string? Notice,
    IReadOnlyDictionary<string, string> Reasons);

public sealed class ArxivExplorerOptions
{
    public string? RankerEndpoint { get; set; }
    public bool RankerLicenseVerified { get; set; }
    public bool RankerHostedByGpoe { get; set; }
    public bool UseLocalRanker { get; set; } = true;
}

public interface IArxivRanker
{
    Task<ArxivRankResult> RankAsync(ArxivRankRequest request, CancellationToken cancellationToken);
}

public sealed class HostedArxivRanker(HttpClient client, IOptions<ArxivExplorerOptions> options) : IArxivRanker
{
    public async Task<ArxivRankResult> RankAsync(ArxivRankRequest request, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (!settings.RankerHostedByGpoe)
            return new ArxivRankResult(null, "Le service de classement GPOE26 n'est pas configuré.");
        if (!settings.RankerLicenseVerified)
            return new ArxivRankResult(null, "Le classement personnalisé est indisponible : la licence du modèle n'est pas vérifiée.");
        if (!Uri.TryCreate(settings.RankerEndpoint, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme is not ("http" or "https"))
            return new ArxivRankResult(null, "Le service de classement personnalisé n'est pas configuré.");

        var safeRequest = request with
        {
            // Legacy string history can contain arbitrary user text, including tutor conversation text.
            History = [],
            Subjects = SafeValues(request.Subjects, 20, 80),
            DocumentTypes = SafeValues(request.DocumentTypes ?? [], 12, 32),
            Interests = SafeValues(request.Interests ?? [], 12, 80),
            Interactions = request.UseHistory
                ? (request.Interactions ?? [])
                    .Where(interaction => interaction.Catalog == "Arxiv"
                        && interaction.ItemId.Length is > 0 and <= 128
                        && !interaction.ItemId.Any(char.IsControl)
                        && !interaction.ItemId.Any(char.IsWhiteSpace)
                        && interaction.Action is "Viewed" or "Saved" or "Unsaved" or "Feedback"
                        && (interaction.Feedback is null || interaction.Feedback is "Relevant" or "NotRelevant" or "MoreLikeThis" or "LessLikeThis"))
                    .Take(20)
                    .ToArray()
                : [],
            Papers = request.Papers.Take(50).ToArray()
        };

        try
        {
            using var response = await client.PostAsJsonAsync(endpoint, safeRequest, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return new ArxivRankResult(null, $"Le service de classement a répondu HTTP {(int)response.StatusCode}.");
            var papers = await response.Content.ReadFromJsonAsync<List<ArxivRankedPaper>>(cancellationToken);
            return papers is { Count: > 0 }
                ? new ArxivRankResult(papers, null)
                : new ArxivRankResult(null, "Le service de classement n'a retourné aucun classement exploitable.");
        }
        catch (HttpRequestException)
        {
            return new ArxivRankResult(null, "Le service de classement est injoignable.");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ArxivRankResult(null, "Le service de classement a dépassé le délai autorisé.");
        }
        catch (JsonException)
        {
            return new ArxivRankResult(null, "La réponse du service de classement est invalide.");
        }
    }

    private static IReadOnlyList<string> SafeValues(IEnumerable<string> values, int maxItems, int maxLength) =>
        values.Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Where(value => value.Length <= maxLength)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(maxItems)
            .ToArray();
}

public sealed class ArxivRecommendationContextClient(HttpClient client)
{
    public async Task<ArxivRecommendationContextResult> GetAsync(
        string? bearerToken,
        bool includeHistory,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(bearerToken) || client.BaseAddress is null)
            return new ArxivRecommendationContextResult(null, "Le profil de recommandation est indisponible; affichage chronologique.");

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"auth/me/recommendations/context?includeHistory={includeHistory.ToString().ToLowerInvariant()}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return new ArxivRecommendationContextResult(null, "Le profil de recommandation est indisponible; affichage chronologique.");

            var context = await response.Content.ReadFromJsonAsync<ArxivRecommendationContext>(cancellationToken);
            return context is null
                ? new ArxivRecommendationContextResult(null, "Le profil de recommandation est invalide; affichage chronologique.")
                : new ArxivRecommendationContextResult(context, null);
        }
        catch (HttpRequestException)
        {
            return new ArxivRecommendationContextResult(null, "Le profil de recommandation est indisponible; affichage chronologique.");
        }
        catch (JsonException)
        {
            return new ArxivRecommendationContextResult(null, "Le profil de recommandation est invalide; affichage chronologique.");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ArxivRecommendationContextResult(null, "Le profil de recommandation a dépassé le délai autorisé; affichage chronologique.");
        }
    }
}

public sealed class ArxivFeedCache(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset ExpiresAt, IReadOnlyList<ArxivPaper> Papers)> _entries = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxEntries = 200;
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);

    public bool TryGet(string key, out IReadOnlyList<ArxivPaper> papers)
    {
        if (_entries.TryGetValue(key, out var entry) && entry.ExpiresAt > _time.GetUtcNow())
        {
            papers = entry.Papers;
            return true;
        }
        papers = [];
        return false;
    }

    public void Set(string key, IReadOnlyList<ArxivPaper> papers, TimeSpan? ttl = null)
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
        _entries[key] = (now + (ttl ?? DefaultTtl), papers);
    }
}

public sealed class ArxivExplorerService(
    HttpClient client,
    IArxivRanker ranker,
    ArxivFeedCache? cache = null,
    ArxivThumbnailResolver? thumbnails = null)
{
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly Regex VersionSuffix = new(@"v\d+$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public async Task<ArxivSearchResult> SearchAsync(
        ArxivSearchRequest request,
        ArxivRecommendationContext? context,
        string? contextError,
        CancellationToken cancellationToken)
    {
        var query = request.Query.Trim();
        if (query.Length is 0 or > 200)
            throw new ArgumentException("Saisissez une recherche de 1 à 200 caractères.", nameof(request));

        var limit = Math.Clamp(request.Limit ?? 20, 1, 50);
        var cacheKey = $"{limit}:{query}";
        List<ArxivPaper> papers;
        if (cache is not null && cache.TryGet(cacheKey, out var cached))
        {
            papers = [.. cached];
        }
        else
        {
            var uri = $"api/query?search_query=all:{Uri.EscapeDataString(query)}&start=0&max_results={limit}&sortBy=submittedDate&sortOrder=descending";
            using var response = await client.GetAsync(uri, cancellationToken);
            response.EnsureSuccessStatusCode();
            var xml = await response.Content.ReadAsStringAsync(cancellationToken);
            papers = ParseFeed(xml)
                .GroupBy(paper => paper.Id, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderByDescending(paper => paper.PublishedAt).First())
                .OrderByDescending(paper => paper.PublishedAt)
                .ToList();
            cache?.Set(cacheKey, papers);
        }

        if (string.Equals(request.Mode, "trending", StringComparison.OrdinalIgnoreCase))
        {
            var trending = papers
                .OrderByDescending(p => p.Authors.Count >= 3 ? 2 : 0)
                .ThenByDescending(p => p.Abstract.Length > 900 ? 1 : 0)
                .ThenByDescending(p => p.PublishedAt)
                .ToList();
            var enrichedTrending = thumbnails is null ? trending : await thumbnails.EnrichAsync(trending, 10, cancellationToken);
            return new ArxivSearchResult(enrichedTrending, "trending", null,
                enrichedTrending.ToDictionary(paper => paper.Id, _ => "Article remarqué dans les publications récentes."));
        }

        if (!string.Equals(request.Mode, "recommended", StringComparison.OrdinalIgnoreCase))
        {
            var enrichedLatest = thumbnails is null ? papers : await thumbnails.EnrichAsync(papers, 8, cancellationToken);
            return new ArxivSearchResult(enrichedLatest, "latest", null,
                enrichedLatest.ToDictionary(paper => paper.Id, _ => "Tri chronologique par date de publication."));
        }

        if (context is null)
        {
            var enrichedNoProfile = thumbnails is null ? papers : await thumbnails.EnrichAsync(papers, 8, cancellationToken);
            return new ArxivSearchResult(enrichedNoProfile, "latest",
                contextError ?? "Le profil de recommandation est indisponible; affichage chronologique.",
                enrichedNoProfile.ToDictionary(paper => paper.Id, _ => "Affiché par date de publication; profil indisponible."));
        }

        var rankResult = await ranker.RankAsync(new ArxivRankRequest(
            query,
            context.Level,
            context.Goal,
            context.Subjects,
            request.UseHistory,
            [],
            papers,
            context.LevelBand,
            context.DocumentTypes,
            context.Interests,
            request.UseHistory ? context.Interactions : []), cancellationToken);

        if (rankResult.Papers is not { Count: > 0 } ranked)
        {
            var enrichedFallback = thumbnails is null ? papers : await thumbnails.EnrichAsync(papers, 8, cancellationToken);
            return new ArxivSearchResult(enrichedFallback, "latest",
                rankResult.Error ?? "Le classement personnalisé est indisponible; affichage chronologique.",
                enrichedFallback.ToDictionary(paper => paper.Id, _ => "Affiché par date de publication; classement indisponible."));
        }

        var byId = papers.ToDictionary(paper => paper.Id, StringComparer.OrdinalIgnoreCase);
        var ordered = new List<ArxivPaper>(papers.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reasons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in ranked)
        {
            if (byId.TryGetValue(item.Id, out var paper) && seen.Add(paper.Id))
            {
                ordered.Add(paper);
                reasons[paper.Id] = string.IsNullOrWhiteSpace(item.Reason)
                    ? "Classé selon votre contexte et votre recherche."
                    : item.Reason;
            }
        }

        foreach (var paper in papers)
        {
            if (seen.Add(paper.Id))
            {
                ordered.Add(paper);
                reasons[paper.Id] = "Complément chronologique; le modèle ne l'a pas classé.";
            }
        }

        var enrichedOrdered = thumbnails is null ? ordered : await thumbnails.EnrichAsync(ordered, 8, cancellationToken);
        return new ArxivSearchResult(enrichedOrdered, "recommended", null, reasons);
    }

    public static IReadOnlyList<ArxivPaper> ParseFeed(string xml)
    {
        var feed = XDocument.Parse(xml);
        return feed.Root?.Elements(Atom + "entry")
            .Select(entry =>
            {
                var link = entry.Element(Atom + "id")?.Value.Trim() ?? "";
                var identifier = link.Split('/').LastOrDefault() ?? "";
                identifier = VersionSuffix.Replace(identifier, "");
                var published = entry.Element(Atom + "published")?.Value;
                return new ArxivPaper(
                    identifier,
                    Normalize(entry.Element(Atom + "title")?.Value),
                    entry.Elements(Atom + "author")
                        .Select(author => Normalize(author.Element(Atom + "name")?.Value))
                        .Where(name => name.Length > 0)
                        .ToArray(),
                    Normalize(entry.Element(Atom + "summary")?.Value),
                    DateTimeOffset.TryParse(published, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
                        ? date
                        : DateTimeOffset.MinValue,
                    link);
            })
            .Where(paper => paper.Id.Length > 0 && Uri.TryCreate(paper.Url, UriKind.Absolute, out _))
            .ToArray() ?? [];
    }

    private static string Normalize(string? value) =>
        string.Join(' ', (value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
