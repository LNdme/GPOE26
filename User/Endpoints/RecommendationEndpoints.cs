using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using User.Data;
using User.DTOs;
using User.Model;

namespace User.Endpoints;

public static class RecommendationEndpoints
{
    public static void MapRecommendationEndpoints(this IEndpointRouteBuilder app)
    {
        var recommendations = app.MapGroup("/auth/me/recommendations").WithTags("Recommandations").RequireAuthorization();

        recommendations.MapGet("/context", async (
            bool includeHistory,
            ClaimsPrincipal principal,
            UserContext db) =>
        {
            var user = await db.CurrentUserAsync(principal);
            if (user is null) return Results.Unauthorized();

            var learningContext = LearningContextRules.Resolve(user);
            var interactions = includeHistory && user.RecommendationHistoryEnabled
                ? await db.RecommendationInteractions
                    .Where(interaction => interaction.UserId == user.Id && interaction.Catalog == RecommendationCatalog.Arxiv)
                    .OrderByDescending(interaction => interaction.CreatedAt)
                    .Take(20)
                    .Select(interaction => new RecommendationInteractionDto(
                        interaction.Catalog.ToString(),
                        interaction.ItemId,
                        interaction.Action.ToString(),
                        interaction.Feedback.HasValue ? interaction.Feedback.Value.ToString() : null,
                        interaction.CreatedAt))
                    .ToListAsync()
                : [];

            return Results.Ok(new RecommendationContextDto(
                learningContext.Level,
                learningContext.LevelBand?.ToString(),
                learningContext.Goal?.ToString(),
                user.FocusSubjects,
                user.RecommendationDocumentTypes,
                user.RecommendationInterests,
                interactions));
        })
        .WithSummary("Contexte explicite de recommandation; les interactions ne sont incluses qu'avec l'opt-in courant.")
        .Produces<RecommendationContextDto>();

        recommendations.MapPost("/interactions", async (
            RecordRecommendationInteractionRequest request,
            ClaimsPrincipal principal,
            UserContext db) =>
        {
            var user = await db.CurrentUserAsync(principal);
            if (user is null) return Results.Unauthorized();
            if (RecommendationRules.Validate(request) is { } error)
                return Results.BadRequest(new { message = error });
            if (!user.RecommendationHistoryEnabled)
                return Results.BadRequest(new { message = "L'historique des recommandations n'est pas autorisé." });

            var oldest = await db.RecommendationInteractions
                .Where(interaction => interaction.UserId == user.Id)
                .OrderByDescending(interaction => interaction.CreatedAt)
                .Skip(RecommendationRules.MaxStoredInteractions - 1)
                .ToListAsync();
            db.RecommendationInteractions.RemoveRange(oldest);
            db.RecommendationInteractions.Add(new RecommendationInteraction
            {
                UserId = user.Id,
                Catalog = request.Catalog,
                ItemId = request.ItemId,
                Action = request.Action,
                Feedback = request.Feedback
            });
            await db.SaveChangesAsync();
            return Results.Ok(true);
        })
        .WithSummary("Enregistrer une interaction explicite, seulement après opt-in.")
        .Produces<bool>(200)
        .Produces(400);

        recommendations.MapDelete("/interactions", async (ClaimsPrincipal principal, UserContext db) =>
        {
            var user = await db.CurrentUserAsync(principal);
            if (user is null) return Results.Unauthorized();

            await db.RecommendationInteractions
                .Where(interaction => interaction.UserId == user.Id)
                .ExecuteDeleteAsync();
            return Results.NoContent();
        })
        .WithSummary("Effacer les interactions de recommandation de la personne connectée.")
        .Produces(204);
    }
}
