namespace GPOE26.UI.Models;

public sealed record ExplorerPaper(
    string Id,
    string Title,
    IReadOnlyList<string> Authors,
    string Abstract,
    DateTimeOffset PublishedAt,
    string Url,
    string? ThumbnailUrl = null);

public sealed record ExplorerSearchRequest(
    string Query,
    string Mode,
    string? Level,
    string? Goal,
    IReadOnlyList<string>? Subjects,
    bool UseHistory,
    IReadOnlyList<string>? History,
    int? Limit = null);

public sealed record ExplorerSearchResult(
    IReadOnlyList<ExplorerPaper> Papers,
    string Mode,
    string? Notice,
    IReadOnlyDictionary<string, string> Reasons);

public enum RecommendationCatalog { Arxiv }
public enum RecommendationAction { Viewed, Saved, Unsaved, Feedback }
public enum RecommendationFeedback { Relevant, NotRelevant, MoreLikeThis, LessLikeThis }

public sealed record RecordRecommendationInteractionRequest(
    RecommendationCatalog Catalog,
    string ItemId,
    RecommendationAction Action,
    RecommendationFeedback? Feedback,
    bool UseHistory);
