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

public sealed record PaperAuthor(
    string Name,
    string? ResearcherId = null,
    string? Affiliation = null,
    string? AvatarUrl = null,
    string? GoogleScholarUrl = null,
    bool Verified = false);

public sealed record PaperSection(
    string Id,
    string? Number,
    string Title,
    int Level,
    int StartPage,
    int CharStart = 0,
    int CharEnd = 0);

public sealed record PaperFigure(
    string Url,
    string? Caption,
    int? PageNumber = null);

public sealed record PaperDetail(
    string Id,
    string Version,
    IReadOnlyList<string> Versions,
    string Title,
    IReadOnlyList<string> Authors,
    IReadOnlyList<PaperAuthor> EnrichedAuthors,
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
    IReadOnlyList<PaperSection> Sections,
    IReadOnlyList<PaperFigure> Figures);

public sealed record PaperOverview(
    string PaperId,
    string Language,
    string Markdown,
    bool IsAiGenerated,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<PaperFigure> Figures,
    string? Notice = null);

public sealed record PaperFullText(
    string Id,
    string Title,
    IReadOnlyList<string> Authors,
    string Abstract,
    int PageCount,
    IReadOnlyList<PaperSection> Sections,
    IReadOnlyList<PaperFigure> Figures,
    string FullText);

public sealed record ResearcherSummary(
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

public sealed record ResearcherWork(
    string Title,
    int? Year,
    int CitationsCount,
    string? ArxivId,
    string? Url,
    string? Venue,
    IReadOnlyList<string> CoAuthors);

public sealed record ResearcherProfile(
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
    IReadOnlyList<ResearcherWork> RecentWorks,
    bool IsFollowing = false);

public sealed record FollowResearcherResult(bool Following, string ResearcherId);

public sealed record PaperChatTurn(string Role, string Content);

public sealed record PaperChatDone(
    string Answer,
    string? Model,
    IReadOnlyList<int> CitedPages,
    bool UsedFullText,
    int PageCount);

public enum RecommendationCatalog { Arxiv }
public enum RecommendationAction { Viewed, Saved, Unsaved, Feedback }
public enum RecommendationFeedback { Relevant, NotRelevant, MoreLikeThis, LessLikeThis }

public sealed record RecordRecommendationInteractionRequest(
    RecommendationCatalog Catalog,
    string ItemId,
    RecommendationAction Action,
    RecommendationFeedback? Feedback,
    bool UseHistory);
