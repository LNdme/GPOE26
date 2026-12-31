using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace GPOE26.ActivityEvents;

public sealed record AnalyticsOverviewDto(
    DateOnly FromDate,
    DateOnly ToDate,
    long TotalEvents,
    Dictionary<string, long> EventsByType,
    decimal PlatformFundedCostUsd,
    decimal UserFundedCostUsd,
    long PlatformFundedTokens,
    long UserFundedTokens);

public sealed record AnalyticsRetentionResult(
    int PurgedRawEvents,
    int PurgedOutboxMessages,
    int PurgedProcessedMarkers,
    int PurgedExpiredAggregates);

/// <summary>
/// Contrôle d'accès Analytics (ADR-0015) : permission dédiée 'analytics.read' ou droit plateforme 'admin',
/// strictement séparé des rôles scolaires (Student / Teacher / Parent).
/// </summary>
public static class AnalyticsAccessPolicy
{
    public const string ReadPermission = "analytics.read";

    public static bool HasAnalyticsReadPermission(ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true)
            return false;

        if (string.Equals(principal.FindFirst("admin")?.Value, "true", StringComparison.OrdinalIgnoreCase))
            return true;

        return principal.Claims.Any(c =>
            (c.Type is "permission" or "permissions" or "scope") &&
            c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Contains(ReadPermission, StringComparer.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Calcul et reconstruction idempotente des agrégats quotidiens UTC depuis activity.ActivityEvents (Phase 5).
/// </summary>
public sealed class AnalyticsAggregationService<TDbContext>(
    TDbContext db,
    TimeProvider timeProvider)
    where TDbContext : IAnalyticsDbContext
{
    public async Task<(int DailyRows, int LlmRows)> RebuildDailyAggregatesAsync(
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct = default)
    {
        var fromUtc = new DateTimeOffset(fromDate.Year, fromDate.Month, fromDate.Day, 0, 0, 0, TimeSpan.Zero);
        var toExclusiveUtc = new DateTimeOffset(toDate.Year, toDate.Month, toDate.Day, 0, 0, 0, TimeSpan.Zero).AddDays(1);
        var now = timeProvider.GetUtcNow();

        var events = await db.ActivityEvents
            .AsNoTracking()
            .Where(e => e.OccurredAt >= fromUtc && e.OccurredAt < toExclusiveUtc)
            .ToListAsync(ct);

        // Supprime les agrégats de la plage avant recalcul complet pour garantir l'idempotence exacte
        var existingDaily = await db.AnalyticsDailyAggregates
            .Where(a => a.Date >= fromDate && a.Date <= toDate)
            .ToListAsync(ct);
        db.AnalyticsDailyAggregates.RemoveRange(existingDaily);

        var existingLlm = await db.LlmUsageDailyAggregates
            .Where(a => a.Date >= fromDate && a.Date <= toDate)
            .ToListAsync(ct);
        db.LlmUsageDailyAggregates.RemoveRange(existingLlm);

        // 1) Agrégats génériques par (Date, EventType, Producer)
        var dailyGroups = events
            .GroupBy(e => new { Date = DateOnly.FromDateTime(e.OccurredAt.UtcDateTime), e.EventType, e.Producer })
            .Select(g => new AnalyticsDailyAggregate
            {
                Date = g.Key.Date,
                Metric = g.Key.EventType,
                DimensionKey = "producer",
                DimensionValue = g.Key.Producer,
                Value = g.LongCount(),
                UpdatedAt = now
            })
            .ToList();

        // 2) Agrégats LLM strictement séparés par FundingSource (PlatformFunded vs UserFunded)
        var llmBuckets = new Dictionary<(DateOnly Date, string Provider, string Model, string Funding, string Currency), LlmUsageDailyAggregate>();

        foreach (var ev in events.Where(e => e.EventType == ActivityEventTypes.ModelUsageRecordedV1))
        {
            using var doc = JsonDocument.Parse(ev.PayloadJson);
            var root = doc.RootElement;
            var provider = TryString(root, "provider") ?? "unknown";
            var model = TryString(root, "model") ?? "unknown";
            var funding = TryString(root, "fundingSource") ?? "PlatformFunded";
            var currency = TryString(root, "currency") ?? "USD";
            var inputTokens = TryLong(root, "inputTokens") ?? 0L;
            var outputTokens = TryLong(root, "outputTokens") ?? 0L;
            var cost = TryDecimal(root, "estimatedCost") ?? 0m;

            var date = DateOnly.FromDateTime(ev.OccurredAt.UtcDateTime);
            var key = (date, provider, model, funding, currency);

            if (!llmBuckets.TryGetValue(key, out var bucket))
            {
                bucket = new LlmUsageDailyAggregate
                {
                    Date = date,
                    Provider = provider,
                    Model = model,
                    FundingSource = funding,
                    Currency = currency,
                    UpdatedAt = now
                };
                llmBuckets[key] = bucket;
            }

            bucket.RequestCount += 1;
            bucket.InputTokens += inputTokens;
            bucket.OutputTokens += outputTokens;
            bucket.EstimatedCost += cost;
        }

        db.AnalyticsDailyAggregates.AddRange(dailyGroups);
        db.LlmUsageDailyAggregates.AddRange(llmBuckets.Values);
        await db.SaveChangesAsync(ct);

        return (dailyGroups.Count, llmBuckets.Count);
    }

    public async Task<AnalyticsOverviewDto> GetOverviewAsync(
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct = default)
    {
        var daily = await db.AnalyticsDailyAggregates
            .AsNoTracking()
            .Where(a => a.Date >= fromDate && a.Date <= toDate)
            .ToListAsync(ct);

        var llm = await db.LlmUsageDailyAggregates
            .AsNoTracking()
            .Where(a => a.Date >= fromDate && a.Date <= toDate)
            .ToListAsync(ct);

        var byType = daily
            .GroupBy(d => d.Metric)
            .ToDictionary(g => g.Key, g => (long)g.Sum(x => x.Value));

        var platform = llm.Where(x => string.Equals(x.FundingSource, "PlatformFunded", StringComparison.OrdinalIgnoreCase)).ToList();
        var byok = llm.Where(x => string.Equals(x.FundingSource, "UserFunded", StringComparison.OrdinalIgnoreCase)).ToList();

        return new AnalyticsOverviewDto(
            FromDate: fromDate,
            ToDate: toDate,
            TotalEvents: byType.Values.Sum(),
            EventsByType: byType,
            PlatformFundedCostUsd: platform.Sum(x => x.EstimatedCost),
            UserFundedCostUsd: byok.Sum(x => x.EstimatedCost),
            PlatformFundedTokens: platform.Sum(x => x.InputTokens + x.OutputTokens),
            UserFundedTokens: byok.Sum(x => x.InputTokens + x.OutputTokens));
    }

    public Task<List<LlmUsageDailyAggregate>> GetLlmAggregatesAsync(
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct = default) =>
        db.LlmUsageDailyAggregates
            .AsNoTracking()
            .Where(a => a.Date >= fromDate && a.Date <= toDate)
            .OrderByDescending(a => a.Date)
            .ThenBy(a => a.Provider)
            .ToListAsync(ct);

    private static string? TryString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? TryLong(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    private static decimal? TryDecimal(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d : null;
}

/// <summary>
/// Application automatisée de la politique de rétention et de suppression RGPD (ADR-0012).
/// </summary>
public sealed class ActivityRetentionService<TDbContext>(
    TDbContext db,
    TimeProvider timeProvider)
    where TDbContext : IAnalyticsDbContext
{
    public const int DefaultRawEventsRetentionDays = 90;
    public const int DefaultOutboxRetentionDays = 30;
    public const int DefaultAggregatesRetentionDays = 730; // 24 mois

    public async Task<AnalyticsRetentionResult> ApplyRetentionAsync(
        int rawEventsRetentionDays = DefaultRawEventsRetentionDays,
        int outboxRetentionDays = DefaultOutboxRetentionDays,
        int aggregatesRetentionDays = DefaultAggregatesRetentionDays,
        CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();
        var rawCutoff = now.AddDays(-rawEventsRetentionDays);
        var outboxCutoff = now.AddDays(-outboxRetentionDays);
        var aggCutoffDate = DateOnly.FromDateTime(now.AddDays(-aggregatesRetentionDays).UtcDateTime);

        var oldEvents = await db.ActivityEvents.Where(e => e.OccurredAt < rawCutoff).ToListAsync(ct);
        db.ActivityEvents.RemoveRange(oldEvents);

        var oldOutbox = await db.OutboxMessages
            .Where(m => (m.PublishedAt != null && m.PublishedAt < outboxCutoff) || (m.DeadLetteredAt != null && m.DeadLetteredAt < outboxCutoff))
            .ToListAsync(ct);
        db.OutboxMessages.RemoveRange(oldOutbox);

        var oldProcessed = await db.ProcessedActivityEvents
            .Where(p => p.ProcessedAt < outboxCutoff)
            .ToListAsync(ct);
        db.ProcessedActivityEvents.RemoveRange(oldProcessed);

        var oldDaily = await db.AnalyticsDailyAggregates.Where(a => a.Date < aggCutoffDate).ToListAsync(ct);
        db.AnalyticsDailyAggregates.RemoveRange(oldDaily);

        var oldLlm = await db.LlmUsageDailyAggregates.Where(a => a.Date < aggCutoffDate).ToListAsync(ct);
        db.LlmUsageDailyAggregates.RemoveRange(oldLlm);

        await db.SaveChangesAsync(ct);
        return new AnalyticsRetentionResult(oldEvents.Count, oldOutbox.Count, oldProcessed.Count, oldDaily.Count + oldLlm.Count);
    }

    /// <summary>
    /// Propagation de suppression de compte (RGPD &lt; 30 j) : anonymise les références UserId sur les événements bruts
    /// tout en conservant les agrégats anonymes.
    /// </summary>
    public async Task<int> EraseUserDataAsync(Guid userId, CancellationToken ct = default)
    {
        var userEvents = await db.ActivityEvents.Where(e => e.UserId == userId).ToListAsync(ct);
        foreach (var ev in userEvents)
            ev.UserId = null;

        var userOutbox = await db.OutboxMessages.Where(m => m.UserId == userId).ToListAsync(ct);
        foreach (var msg in userOutbox)
            msg.UserId = null;

        await db.SaveChangesAsync(ct);
        return userEvents.Count + userOutbox.Count;
    }
}
