using User.Model;

namespace User.DTOs;

public sealed record RecommendationContextDto(
    string? Level,
    string? LevelBand,
    string? Goal,
    IReadOnlyList<string> Subjects,
    IReadOnlyList<string> DocumentTypes,
    IReadOnlyList<string> Interests,
    IReadOnlyList<RecommendationInteractionDto> Interactions);

public sealed record RecommendationInteractionDto(
    string Catalog,
    string ItemId,
    string Action,
    string? Feedback,
    DateTime CreatedAt);

public sealed record RecordRecommendationInteractionRequest(
    RecommendationCatalog Catalog,
    string ItemId,
    RecommendationAction Action,
    RecommendationFeedback? Feedback,
    bool UseHistory);

public static class RecommendationRules
{
    public const int MaxItemIdLength = 128;
    public const int MaxStoredInteractions = 500;

    public static string? Validate(RecordRecommendationInteractionRequest request)
    {
        if (!Enum.IsDefined(request.Catalog) || request.Catalog != RecommendationCatalog.Arxiv)
            return "Catalogue de recommandation non pris en charge.";
        if (!Enum.IsDefined(request.Action) ||
            (request.Feedback is { } feedback && !Enum.IsDefined(feedback)))
            return "Type d'interaction invalide.";
        if (string.IsNullOrWhiteSpace(request.ItemId) ||
            request.ItemId.Length > MaxItemIdLength ||
            request.ItemId.Any(char.IsControl) ||
            request.ItemId.Any(char.IsWhiteSpace))
            return "Identifiant d'article arXiv invalide.";
        if (!request.UseHistory)
            return "L'enregistrement des interactions nécessite l'activation explicite de l'historique.";
        if (request.Action == RecommendationAction.Feedback && request.Feedback is null)
            return "Un retour explicite est requis pour cette action.";
        if (request.Action != RecommendationAction.Feedback && request.Feedback is not null)
            return "Le retour explicite n'est accepté qu'avec l'action correspondante.";
        return null;
    }
}
