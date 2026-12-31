using System.Security.Claims;
using Chat.Data;
using GPOE26.ActivityEvents;

namespace Chat.Endpoints;

/// <summary>
/// Endpoints Analytics V2 (/api/v1/analytics/*) protégés par la permission dédiée analytics.read (ADR-0015).
/// Les coûts PlatformFunded et UserFunded sont toujours strictement séparés.
/// </summary>
public static class AnalyticsEndpoints
{
    public static void MapAnalyticsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/analytics")
            .WithTags("Analytics V2")
            .RequireAuthorization();

        group.MapGet("/overview", async (
            DateOnly? from,
            DateOnly? to,
            ClaimsPrincipal principal,
            AnalyticsAggregationService<TutorContext> analytics,
            CancellationToken ct) =>
        {
            if (!AnalyticsAccessPolicy.HasAnalyticsReadPermission(principal))
                return ForbiddenAnalytics();

            var (start, end) = ResolveRange(from, to);
            return Results.Ok(await analytics.GetOverviewAsync(start, end, ct));
        })
        .WithSummary("Vue d'ensemble des événements et coûts (PlatformFunded vs UserFunded)");

        group.MapGet("/costs", async (
            DateOnly? from,
            DateOnly? to,
            ClaimsPrincipal principal,
            AnalyticsAggregationService<TutorContext> analytics,
            CancellationToken ct) =>
        {
            if (!AnalyticsAccessPolicy.HasAnalyticsReadPermission(principal))
                return ForbiddenAnalytics();

            var (start, end) = ResolveRange(from, to);
            var rows = await analytics.GetLlmAggregatesAsync(start, end, ct);
            return Results.Ok(new
            {
                fromDate = start,
                toDate = end,
                platformFunded = rows.Where(r => r.FundingSource.Equals("PlatformFunded", StringComparison.OrdinalIgnoreCase)).ToArray(),
                userFunded = rows.Where(r => r.FundingSource.Equals("UserFunded", StringComparison.OrdinalIgnoreCase)).ToArray()
            });
        })
        .WithSummary("Rapprochement détaillé des coûts par fournisseur/modèle, séparant GPOE26 et BYOK");

        group.MapGet("/models", async (
            DateOnly? from,
            DateOnly? to,
            ClaimsPrincipal principal,
            AnalyticsAggregationService<TutorContext> analytics,
            CancellationToken ct) =>
        {
            if (!AnalyticsAccessPolicy.HasAnalyticsReadPermission(principal))
                return ForbiddenAnalytics();

            var (start, end) = ResolveRange(from, to);
            var rows = await analytics.GetLlmAggregatesAsync(start, end, ct);
            var byModel = rows
                .GroupBy(r => new { r.Provider, r.Model })
                .Select(g => new
                {
                    g.Key.Provider,
                    g.Key.Model,
                    requestCount = g.Sum(x => x.RequestCount),
                    inputTokens = g.Sum(x => x.InputTokens),
                    outputTokens = g.Sum(x => x.OutputTokens)
                })
                .OrderByDescending(x => x.requestCount)
                .ToArray();

            return Results.Ok(new { fromDate = start, toDate = end, models = byModel });
        })
        .WithSummary("Modèles les plus utilisés sur la période");

        group.MapGet("/agents", async (
            DateOnly? from,
            DateOnly? to,
            ClaimsPrincipal principal,
            AnalyticsAggregationService<TutorContext> analytics,
            CancellationToken ct) =>
        {
            if (!AnalyticsAccessPolicy.HasAnalyticsReadPermission(principal))
                return ForbiddenAnalytics();

            var (start, end) = ResolveRange(from, to);
            var overview = await analytics.GetOverviewAsync(start, end, ct);
            var agentEvents = overview.EventsByType
                .Where(kv => kv.Key.StartsWith("agent.run.", StringComparison.Ordinal))
                .ToDictionary(kv => kv.Key, kv => kv.Value);

            return Results.Ok(new { fromDate = start, toDate = end, agentEvents });
        })
        .WithSummary("Statistiques d'exécutions d'agents par statut");

        group.MapPost("/rebuild", async (
            DateOnly? from,
            DateOnly? to,
            ClaimsPrincipal principal,
            AnalyticsAggregationService<TutorContext> analytics,
            CancellationToken ct) =>
        {
            if (!AnalyticsAccessPolicy.HasAnalyticsReadPermission(principal))
                return ForbiddenAnalytics();

            var (start, end) = ResolveRange(from, to);
            var (dailyRows, llmRows) = await analytics.RebuildDailyAggregatesAsync(start, end, ct);
            return Results.Ok(new { fromDate = start, toDate = end, dailyRows, llmRows });
        })
        .WithSummary("Recalculer de manière idempotente les agrégats quotidiens depuis les événements bruts");

        group.MapPost("/retention/run", async (
            ClaimsPrincipal principal,
            ActivityRetentionService<TutorContext> retention,
            CancellationToken ct) =>
        {
            if (!AnalyticsAccessPolicy.HasAnalyticsReadPermission(principal))
                return ForbiddenAnalytics();

            var result = await retention.ApplyRetentionAsync(ct: ct);
            return Results.Ok(result);
        })
        .WithSummary("Exécuter la purge de rétention (ADR-0012 : bruts 90 j, outbox 30 j, agrégats 24 mois)");
    }

    private static (DateOnly From, DateOnly To) ResolveRange(DateOnly? from, DateOnly? to)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var end = to ?? today;
        var start = from ?? end.AddDays(-30);
        return start <= end ? (start, end) : (end, start);
    }

    private static IResult ForbiddenAnalytics() =>
        Results.Problem(
            title: "analytics_permission_required",
            detail: "La permission dédiée 'analytics.read' est requise pour consulter les analytics de plateforme.",
            statusCode: 403);
}
