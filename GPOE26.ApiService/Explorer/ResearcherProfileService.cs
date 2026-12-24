using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace GPOE26.ApiService.Explorer;

public sealed record ResearcherSummaryDto(
    string Id,
    string Name,
    string? Affiliation,
    string? AvatarUrl,
    int HIndex,
    int CitationsCount,
    int WorksCount,
    bool Verified,
    string GoogleScholarUrl,
    string? OrcidUrl = null,
    bool IsFollowing = false);

public sealed record ResearcherWorkDto(
    string Title,
    int? Year,
    int CitationsCount,
    string? ArxivId,
    string? Url,
    string? Venue,
    IReadOnlyList<string> CoAuthors);

public sealed record ResearcherProfileDto(
    string Id,
    string Name,
    string? Affiliation,
    string? CountryCode,
    string? AvatarUrl,
    int HIndex,
    int CitationsCount,
    int WorksCount,
    bool Verified,
    string GoogleScholarUrl,
    string? OrcidUrl,
    string? OpenAlexUrl,
    IReadOnlyList<string> Topics,
    IReadOnlyList<ResearcherWorkDto> RecentWorks,
    bool IsFollowing = false);

public sealed class ResearcherCache(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresAt, ResearcherProfileDto? Profile)> _byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresAt, ResearcherSummaryDto? Summary)> _byName = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxEntries = 400;
    public static readonly TimeSpan Ttl = TimeSpan.FromHours(6);

    public bool TryGetById(string id, out ResearcherProfileDto? profile)
    {
        if (_byId.TryGetValue(id, out var entry) && entry.ExpiresAt > _time.GetUtcNow())
        {
            profile = entry.Profile;
            return true;
        }
        profile = null;
        return false;
    }

    public void SetById(string id, ResearcherProfileDto? profile)
    {
        if (_byId.Count >= MaxEntries) _byId.Clear();
        _byId[id] = (_time.GetUtcNow() + Ttl, profile);
    }

    public bool TryGetByName(string name, out ResearcherSummaryDto? summary)
    {
        if (_byName.TryGetValue(name.Trim(), out var entry) && entry.ExpiresAt > _time.GetUtcNow())
        {
            summary = entry.Summary;
            return true;
        }
        summary = null;
        return false;
    }

    public void SetByName(string name, ResearcherSummaryDto? summary)
    {
        if (_byName.Count >= MaxEntries) _byName.Clear();
        _byName[name.Trim()] = (_time.GetUtcNow() + Ttl, summary);
    }
}

/// <summary>
/// Résout les profils chercheurs (affiliation, h-index, citations, ORCID, domaines, publications)
/// via OpenAlex (API ouverte et gratuite), enrichis d'un lien direct vers Google Scholar.
/// </summary>
public sealed class ResearcherProfileService(
    IHttpClientFactory httpFactory,
    ResearcherCache cache,
    ILogger<ResearcherProfileService>? logger = null)
{
    private static readonly Regex ArxivIdInUrl = new(
        @"arxiv\.org/(?:abs|pdf)/([a-z\-]+/\d{7}|\d{4}\.\d{4,5})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Chercheurs suggérés par défaut (inspirés de la colonne « Chercheurs à suivre »).</summary>
    private static readonly (string OpenAlexId, string Name, string Affiliation, int HIndex, int Citations)[] DefaultSuggested =
    [
        ("A5086198262", "Yoshua Bengio", "Mila – Quebec AI Institute", 215, 780000),
        ("A5054192883", "Ion Stoica", "UC Berkeley · Databricks", 130, 125000),
        ("A5001226970", "Demis Hassabis", "Google DeepMind", 95, 165000),
        ("A5040886646", "Silvio Savarese", "Salesforce AI Research · Stanford", 108, 92000),
        ("A5026120266", "Yann LeCun", "NYU · FAIR", 160, 410000),
        ("A5045569820", "Fei-Fei Li", "Stanford HAI", 155, 290000)
    ];

    public static string BuildGoogleScholarUrl(string name) =>
        $"https://scholar.google.com/scholar?q=author%3A%22{Uri.EscapeDataString((name ?? "").Trim())}%22";

    public static string NormalizeOpenAlexId(string raw)
    {
        var trimmed = (raw ?? "").Trim();
        var slash = trimmed.LastIndexOf('/');
        return slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
    }

    public async Task<IReadOnlyList<PaperAuthorDto>> EnrichAuthorsAsync(
        IReadOnlyList<string> authorNames,
        int maxResolve,
        CancellationToken ct)
    {
        if (authorNames.Count == 0) return [];
        var result = authorNames
            .Select(n => new PaperAuthorDto(n, GoogleScholarUrl: BuildGoogleScholarUrl(n)))
            .ToArray();

        var count = Math.Min(result.Length, Math.Max(0, maxResolve));
        using var gate = new SemaphoreSlim(3);
        var tasks = Enumerable.Range(0, count).Select(async idx =>
        {
            var name = authorNames[idx];
            await gate.WaitAsync(ct);
            try
            {
                var summary = await ResolveSummaryByNameAsync(name, ct);
                if (summary is not null)
                {
                    result[idx] = new PaperAuthorDto(
                        Name: name,
                        ResearcherId: summary.Id,
                        Affiliation: summary.Affiliation,
                        AvatarUrl: summary.AvatarUrl,
                        GoogleScholarUrl: summary.GoogleScholarUrl,
                        Verified: summary.Verified);
                }
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
        return result;
    }

    public async Task<ResearcherSummaryDto?> ResolveSummaryByNameAsync(string name, CancellationToken ct)
    {
        var clean = (name ?? "").Trim();
        if (clean.Length < 2) return null;

        if (cache.TryGetByName(clean, out var cached))
            return cached;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(4));
            var client = httpFactory.CreateClient("openalex");
            using var response = await client.GetAsync($"authors?search={Uri.EscapeDataString(clean)}&per-page=3", cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                cache.SetByName(clean, null);
                return null;
            }

            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cts.Token), cancellationToken: cts.Token);
            var candidates = ParseAuthorSearchResults(doc.RootElement);
            var best = candidates.FirstOrDefault(c => c.Name.Equals(clean, StringComparison.OrdinalIgnoreCase))
                ?? candidates.OrderByDescending(c => c.CitationsCount).FirstOrDefault();

            cache.SetByName(clean, best);
            return best;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger?.LogDebug(ex, "Résolution OpenAlex indisponible pour {Name}", clean);
            cache.SetByName(clean, null);
            return null;
        }
    }

    public async Task<IReadOnlyList<ResearcherSummaryDto>> SearchAsync(
        string query,
        IReadOnlySet<string>? followedIds,
        CancellationToken ct)
    {
        var clean = (query ?? "").Trim();
        if (clean.Length < 2)
            return await GetSuggestedAsync(followedIds, ct);

        try
        {
            var client = httpFactory.CreateClient("openalex");
            using var response = await client.GetAsync($"authors?search={Uri.EscapeDataString(clean)}&per-page=12&sort=cited_by_count:desc", ct);
            if (!response.IsSuccessStatusCode)
                return FallbackSearch(clean, followedIds);

            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var list = ParseAuthorSearchResults(doc.RootElement)
                .Select(r => followedIds is not null && followedIds.Contains(r.Id) ? r with { IsFollowing = true } : r)
                .ToList();

            foreach (var r in list)
                cache.SetByName(r.Name, r);

            return list;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger?.LogWarning(ex, "Recherche OpenAlex échouée pour {Query}", clean);
            return FallbackSearch(clean, followedIds);
        }
    }

    public async Task<ResearcherProfileDto?> GetProfileAsync(
        string idOrName,
        IReadOnlySet<string>? followedIds,
        CancellationToken ct)
    {
        var raw = (idOrName ?? "").Trim();
        if (raw.Length == 0) return null;

        // Si l'entrée n'est pas un identifiant OpenAlex (ex. "A5086198262"), on résout par nom
        var id = raw;
        if (!Regex.IsMatch(raw, @"^A\d{5,}$", RegexOptions.IgnoreCase))
        {
            var summary = await ResolveSummaryByNameAsync(raw, ct);
            if (summary is null)
            {
                return new ResearcherProfileDto(
                    Id: SlugId(raw),
                    Name: raw,
                    Affiliation: null,
                    CountryCode: null,
                    AvatarUrl: null,
                    HIndex: 0,
                    CitationsCount: 0,
                    WorksCount: 0,
                    Verified: false,
                    GoogleScholarUrl: BuildGoogleScholarUrl(raw),
                    OrcidUrl: null,
                    OpenAlexUrl: null,
                    Topics: [],
                    RecentWorks: [],
                    IsFollowing: followedIds?.Contains(SlugId(raw)) == true);
            }
            id = summary.Id;
        }

        id = NormalizeOpenAlexId(id);
        if (cache.TryGetById(id, out var cached) && cached is not null)
            return cached with { IsFollowing = followedIds?.Contains(cached.Id) == true };

        try
        {
            var client = httpFactory.CreateClient("openalex");
            var authorTask = client.GetAsync($"authors/{Uri.EscapeDataString(id)}", ct);
            var worksTask = client.GetAsync($"works?filter=author.id:{Uri.EscapeDataString(id)}&sort=publication_date:desc&per-page=15", ct);
            await Task.WhenAll(authorTask, worksTask);

            using var authorRes = authorTask.Result;
            using var worksRes = worksTask.Result;
            if (!authorRes.IsSuccessStatusCode)
                return FallbackProfileById(id, followedIds);

            using var authorDoc = await JsonDocument.ParseAsync(await authorRes.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var works = new List<ResearcherWorkDto>();
            if (worksRes.IsSuccessStatusCode)
            {
                using var worksDoc = await JsonDocument.ParseAsync(await worksRes.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                works = ParseAuthorWorks(worksDoc.RootElement);
            }

            var profile = ParseAuthorProfile(authorDoc.RootElement, works);
            if (profile is null)
                return FallbackProfileById(id, followedIds);

            cache.SetById(id, profile);
            return profile with { IsFollowing = followedIds?.Contains(profile.Id) == true };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger?.LogWarning(ex, "Profil OpenAlex indisponible pour {Id}", id);
            return FallbackProfileById(id, followedIds);
        }
    }

    public Task<IReadOnlyList<ResearcherSummaryDto>> GetSuggestedAsync(
        IReadOnlySet<string>? followedIds,
        CancellationToken ct)
    {
        IReadOnlyList<ResearcherSummaryDto> list = DefaultSuggested
            .Select(s => new ResearcherSummaryDto(
                Id: s.OpenAlexId,
                Name: s.Name,
                Affiliation: s.Affiliation,
                AvatarUrl: null,
                HIndex: s.HIndex,
                CitationsCount: s.Citations,
                WorksCount: 0,
                Verified: true,
                GoogleScholarUrl: BuildGoogleScholarUrl(s.Name),
                IsFollowing: followedIds?.Contains(s.OpenAlexId) == true))
            .ToList();
        return Task.FromResult(list);
    }

    public static IReadOnlyList<ResearcherSummaryDto> ParseAuthorSearchResults(JsonElement root)
    {
        if (!root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<ResearcherSummaryDto>();
        foreach (var item in results.EnumerateArray())
        {
            var id = NormalizeOpenAlexId(GetString(item, "id") ?? "");
            var name = GetString(item, "display_name") ?? "";
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
                continue;

            var affiliation = ExtractAffiliation(item);
            var hIndex = item.TryGetProperty("summary_stats", out var stats) ? GetInt(stats, "h_index") : 0;
            var citations = GetInt(item, "cited_by_count");
            var works = GetInt(item, "works_count");
            var orcid = GetString(item, "orcid");

            list.Add(new ResearcherSummaryDto(
                Id: id,
                Name: name,
                Affiliation: affiliation,
                AvatarUrl: null,
                HIndex: hIndex,
                CitationsCount: citations,
                WorksCount: works,
                Verified: !string.IsNullOrWhiteSpace(orcid) || hIndex >= 20,
                GoogleScholarUrl: BuildGoogleScholarUrl(name),
                OrcidUrl: orcid));
        }
        return list;
    }

    public static ResearcherProfileDto? ParseAuthorProfile(JsonElement item, IReadOnlyList<ResearcherWorkDto> works)
    {
        var id = NormalizeOpenAlexId(GetString(item, "id") ?? "");
        var name = GetString(item, "display_name") ?? "";
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
            return null;

        var affiliation = ExtractAffiliation(item);
        string? country = null;
        if (item.TryGetProperty("last_known_institutions", out var insts) && insts.ValueKind == JsonValueKind.Array)
        {
            foreach (var inst in insts.EnumerateArray())
            {
                country = GetString(inst, "country_code");
                if (!string.IsNullOrWhiteSpace(country)) break;
            }
        }

        var hIndex = item.TryGetProperty("summary_stats", out var stats) ? GetInt(stats, "h_index") : 0;
        var citations = GetInt(item, "cited_by_count");
        var worksCount = GetInt(item, "works_count");
        var orcid = GetString(item, "orcid");

        var topics = new List<string>();
        if (item.TryGetProperty("topics", out var topicsEl) && topicsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in topicsEl.EnumerateArray())
            {
                var topicName = GetString(t, "display_name");
                if (!string.IsNullOrWhiteSpace(topicName) && !topics.Contains(topicName, StringComparer.OrdinalIgnoreCase))
                    topics.Add(topicName);
                if (topics.Count >= 8) break;
            }
        }

        return new ResearcherProfileDto(
            Id: id,
            Name: name,
            Affiliation: affiliation,
            CountryCode: country,
            AvatarUrl: null,
            HIndex: hIndex,
            CitationsCount: citations,
            WorksCount: worksCount,
            Verified: !string.IsNullOrWhiteSpace(orcid) || hIndex >= 20,
            GoogleScholarUrl: BuildGoogleScholarUrl(name),
            OrcidUrl: orcid,
            OpenAlexUrl: $"https://openalex.org/{id}",
            Topics: topics,
            RecentWorks: works);
    }

    public static List<ResearcherWorkDto> ParseAuthorWorks(JsonElement root)
    {
        if (!root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<ResearcherWorkDto>();
        foreach (var item in results.EnumerateArray())
        {
            var title = GetString(item, "display_name") ?? GetString(item, "title");
            if (string.IsNullOrWhiteSpace(title)) continue;

            var year = item.TryGetProperty("publication_year", out var y) && y.ValueKind == JsonValueKind.Number
                ? y.GetInt32()
                : (int?)null;
            var citations = GetInt(item, "cited_by_count");

            string? url = null;
            string? arxivId = null;
            string? venue = null;

            if (item.TryGetProperty("primary_location", out var loc) && loc.ValueKind == JsonValueKind.Object)
            {
                url = GetString(loc, "landing_page_url") ?? GetString(loc, "pdf_url");
                if (loc.TryGetProperty("source", out var src) && src.ValueKind == JsonValueKind.Object)
                    venue = GetString(src, "display_name");
            }

            if (item.TryGetProperty("locations", out var locs) && locs.ValueKind == JsonValueKind.Array)
            {
                foreach (var l in locs.EnumerateArray())
                {
                    var candidate = GetString(l, "landing_page_url") ?? GetString(l, "pdf_url") ?? "";
                    var match = ArxivIdInUrl.Match(candidate);
                    if (match.Success)
                    {
                        arxivId = match.Groups[1].Value;
                        url ??= candidate;
                        break;
                    }
                }
            }

            if (arxivId is null && url is not null)
            {
                var match = ArxivIdInUrl.Match(url);
                if (match.Success) arxivId = match.Groups[1].Value;
            }

            url ??= GetString(item, "doi") ?? GetString(item, "id");

            var coAuthors = new List<string>();
            if (item.TryGetProperty("authorships", out var authorships) && authorships.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in authorships.EnumerateArray())
                {
                    if (a.TryGetProperty("author", out var auth) && auth.ValueKind == JsonValueKind.Object)
                    {
                        var n = GetString(auth, "display_name");
                        if (!string.IsNullOrWhiteSpace(n)) coAuthors.Add(n);
                    }
                    if (coAuthors.Count >= 5) break;
                }
            }

            list.Add(new ResearcherWorkDto(title, year, citations, arxivId, url, venue, coAuthors));
        }

        return list;
    }

    private static IReadOnlyList<ResearcherSummaryDto> FallbackSearch(string query, IReadOnlySet<string>? followedIds) =>
        DefaultSuggested
            .Where(s => s.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || s.Affiliation.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(s => new ResearcherSummaryDto(
                s.OpenAlexId, s.Name, s.Affiliation, null, s.HIndex, s.Citations, 0, true,
                BuildGoogleScholarUrl(s.Name), IsFollowing: followedIds?.Contains(s.OpenAlexId) == true))
            .ToList();

    private static ResearcherProfileDto? FallbackProfileById(string id, IReadOnlySet<string>? followedIds)
    {
        var match = DefaultSuggested.FirstOrDefault(s => s.OpenAlexId.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (match.OpenAlexId is null) return null;
        return new ResearcherProfileDto(
            match.OpenAlexId, match.Name, match.Affiliation, null, null,
            match.HIndex, match.Citations, 0, true,
            BuildGoogleScholarUrl(match.Name), null, $"https://openalex.org/{match.OpenAlexId}",
            [], [], followedIds?.Contains(match.OpenAlexId) == true);
    }

    private static string? ExtractAffiliation(JsonElement item)
    {
        if (item.TryGetProperty("last_known_institutions", out var insts) && insts.ValueKind == JsonValueKind.Array)
        {
            foreach (var inst in insts.EnumerateArray())
            {
                var name = GetString(inst, "display_name");
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
        }
        if (item.TryGetProperty("affiliations", out var affs) && affs.ValueKind == JsonValueKind.Array)
        {
            foreach (var aff in affs.EnumerateArray())
            {
                if (aff.TryGetProperty("institution", out var inst) && inst.ValueKind == JsonValueKind.Object)
                {
                    var name = GetString(inst, "display_name");
                    if (!string.IsNullOrWhiteSpace(name)) return name;
                }
            }
        }
        return null;
    }

    private static string? GetString(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int GetInt(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetInt32()
            : 0;

    private static string SlugId(string name) =>
        "name:" + Regex.Replace(name.Trim().ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
}
