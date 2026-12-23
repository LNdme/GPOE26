using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace GPOE26.ApiService.Explorer;

/// <summary>
/// Classeur local intégré pour Explorer arXiv (100 % hébergé dans GPOE26, zéro fuite externe).
/// Ne génère jamais d'articles fictifs : re-classe uniquement les articles réels renvoyés par arXiv
/// en combinant pertinence requête, signaux de contexte optionnels (matières, thèmes, types de documents, niveau),
/// fraîcheur de publication et interactions arXiv explicites (uniquement si opt-in activé).
/// </summary>
public sealed class LocalArxivRanker(TimeProvider? time = null) : IArxivRanker
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private static readonly Regex TokenSplit = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "from", "that", "this", "into", "over", "using", "based", "via",
        "les", "des", "une", "pour", "avec", "dans", "sur", "par", "aux", "est", "sont", "plus"
    };

    public Task<ArxivRankResult> RankAsync(ArxivRankRequest request, CancellationToken cancellationToken)
    {
        if (request.Papers.Count == 0)
            return Task.FromResult(new ArxivRankResult([], null));

        var now = _time.GetUtcNow();
        var queryTokens = Tokenize(request.Query);
        var profileTerms = (request.Subjects ?? [])
            .Concat(request.Interests ?? [])
            .Concat(request.DocumentTypes ?? [])
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Interactions explicites arXiv uniquement si UseHistory == true (jamais request.History texte libre)
        var positiveIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var negativeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var positiveTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (request.UseHistory && request.Interactions is { Count: > 0 } interactions)
        {
            var paperById = request.Papers.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var interaction in interactions)
            {
                if (!string.Equals(interaction.Catalog, "Arxiv", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (interaction.Action is "Saved"
                    || interaction.Feedback is "Relevant" or "MoreLikeThis")
                {
                    positiveIds.Add(interaction.ItemId);
                    if (paperById.TryGetValue(interaction.ItemId, out var matched))
                    {
                        foreach (var tok in Tokenize(matched.Title))
                            positiveTerms.Add(tok);
                    }
                }
                else if (interaction.Feedback is "NotRelevant" or "LessLikeThis")
                {
                    negativeIds.Add(interaction.ItemId);
                }
            }
        }

        var scored = request.Papers.Select(paper =>
        {
            var titleTokens = Tokenize(paper.Title);
            var abstractTokens = Tokenize(paper.Abstract);

            var queryTitleHits = queryTokens.Count(t => titleTokens.Contains(t));
            var queryAbsHits = queryTokens.Count(t => abstractTokens.Contains(t));
            var queryScore = queryTokens.Count == 0
                ? 0.0
                : (queryTitleHits * 2.5 + queryAbsHits) / (queryTokens.Count * 3.5);

            var matchedProfile = new List<string>();
            double profileScore = 0;
            foreach (var term in profileTerms)
            {
                var tokens = Tokenize(term);
                if (tokens.Count == 0) continue;
                var inTitle = tokens.All(t => titleTokens.Contains(t));
                var inAbs = tokens.All(t => abstractTokens.Contains(t));
                if (inTitle || inAbs)
                {
                    matchedProfile.Add(term);
                    profileScore += inTitle ? 0.35 : 0.2;
                }
            }
            profileScore = Math.Min(profileScore, 0.9);

            // Fraîcheur : décroissance douce sur 180 jours
            var ageDays = Math.Max(0, (now - paper.PublishedAt).TotalDays);
            var freshnessScore = 0.45 * Math.Exp(-ageDays / 45.0);

            // Signal comportemental opt-in (affinité ou rejet)
            double historyScore = 0;
            var usedPositiveHistory = false;
            var penalizedByHistory = false;
            if (negativeIds.Contains(paper.Id))
            {
                historyScore -= 2.0;
                penalizedByHistory = true;
            }
            else if (positiveIds.Contains(paper.Id))
            {
                historyScore += 0.25;
                usedPositiveHistory = true;
            }
            else if (positiveTerms.Count > 0)
            {
                var overlap = titleTokens.Count(t => positiveTerms.Contains(t));
                if (overlap > 0)
                {
                    historyScore += Math.Min(0.35, overlap * 0.12);
                    usedPositiveHistory = true;
                }
            }

            var totalScore = queryScore + profileScore + freshnessScore + historyScore;
            var reason = BuildReason(queryTitleHits + queryAbsHits > 0, matchedProfile, ageDays, usedPositiveHistory, penalizedByHistory, request.LevelBand ?? request.Level);
            return (Paper: paper, Score: totalScore, Reason: reason);
        })
        .OrderByDescending(x => x.Score)
        .ThenByDescending(x => x.Paper.PublishedAt)
        .Select(x => new ArxivRankedPaper(x.Paper.Id, x.Reason))
        .ToList();

        return Task.FromResult(new ArxivRankResult(scored, null));
    }

    private static string BuildReason(
        bool matchedQuery,
        List<string> matchedProfile,
        double ageDays,
        bool usedPositiveHistory,
        bool penalizedByHistory,
        string? level)
    {
        var parts = new List<string>();
        if (matchedProfile.Count > 0)
            parts.Add($"aligné sur vos thèmes ({string.Join(", ", matchedProfile.Take(2))})");
        else if (matchedQuery)
            parts.Add("pertinent pour votre recherche");

        if (ageDays <= 14)
            parts.Add("publication très récente");
        else if (ageDays <= 45)
            parts.Add("publication récente");

        if (usedPositiveHistory)
            parts.Add("proche de vos articles enregistrés");
        else if (penalizedByHistory)
            parts.Add("déclassé selon vos retours");

        if (parts.Count == 0)
            parts.Add(!string.IsNullOrWhiteSpace(level) ? $"sélectionné pour votre contexte ({level})" : "sélectionné par pertinence et fraîcheur");

        var text = string.Join(" · ", parts);
        return char.ToUpperInvariant(text[0]) + text[1..] + ".";
    }

    private static HashSet<string> Tokenize(string? text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return set;

        foreach (var raw in TokenSplit.Split(text))
        {
            if (raw.Length >= 3 && !StopWords.Contains(raw))
                set.Add(raw);
        }
        return set;
    }
}

/// <summary>
/// Routeur de classement Explorer : utilise le modèle externe auto-hébergé GPOE26 lorsqu'il est configuré
/// et vérifié, sinon le classeur local intégré (<see cref="LocalArxivRanker"/>) si <see cref="ArxivExplorerOptions.UseLocalRanker"/> est actif.
/// </summary>
public sealed class HybridArxivRanker(
    HostedArxivRanker hosted,
    LocalArxivRanker local,
    IOptions<ArxivExplorerOptions> options) : IArxivRanker
{
    public Task<ArxivRankResult> RankAsync(ArxivRankRequest request, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var hasExternalConfigured = settings.RankerHostedByGpoe
            && settings.RankerLicenseVerified
            && Uri.TryCreate(settings.RankerEndpoint, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https";

        if (hasExternalConfigured)
            return hosted.RankAsync(request, cancellationToken);

        if (settings.UseLocalRanker)
            return local.RankAsync(request, cancellationToken);

        return hosted.RankAsync(request, cancellationToken);
    }
}
