namespace User.Model;

public enum RecommendationCatalog
{
    Arxiv
}

public enum RecommendationAction
{
    Viewed,
    Saved,
    Unsaved,
    Feedback
}

public enum RecommendationFeedback
{
    Relevant,
    NotRelevant,
    MoreLikeThis,
    LessLikeThis
}

public sealed class RecommendationInteraction
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public RecommendationCatalog Catalog { get; set; }
    public required string ItemId { get; set; }
    public RecommendationAction Action { get; set; }
    public RecommendationFeedback? Feedback { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
