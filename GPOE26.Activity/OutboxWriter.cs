using System.Diagnostics;
using Microsoft.Extensions.Options;

namespace GPOE26.ActivityEvents;

/// <summary>
/// Enregistre un événement métier dans l'Outbox du DbContext courant (sans appeler SaveChangesAsync :
/// la persistance est atomique avec la transaction métier appelante).
/// </summary>
public interface IOutboxWriter
{
    OutboxMessage? Stage(
        string eventType,
        string aggregateType,
        string aggregateId,
        object? payload = null,
        Guid? userId = null,
        Guid? workspaceId = null,
        Guid? agentRunId = null,
        string? traceId = null);
}

public sealed class EfOutboxWriter<TDbContext>(
    TDbContext db,
    IOptions<OutboxOptions> options,
    TimeProvider timeProvider) : IOutboxWriter
    where TDbContext : IActivityOutboxDbContext
{
    public OutboxMessage? Stage(
        string eventType,
        string aggregateType,
        string aggregateId,
        object? payload = null,
        Guid? userId = null,
        Guid? workspaceId = null,
        Guid? agentRunId = null,
        string? traceId = null)
    {
        var opts = options.Value;
        if (!opts.Enabled)
            return null;

        var schemaVersion = ActivityEventTypes.RequireValidVersion(eventType);

        if (string.IsNullOrWhiteSpace(aggregateType))
            throw new ArgumentException("aggregateType requis.", nameof(aggregateType));
        if (string.IsNullOrWhiteSpace(aggregateId))
            throw new ArgumentException("aggregateId requis.", nameof(aggregateId));

        var payloadJson = ActivityPayloadGuard.SerializeAndValidate(payload);
        var resolvedTraceId = !string.IsNullOrWhiteSpace(traceId)
            ? traceId
            : System.Diagnostics.Activity.Current?.TraceId.ToString();

        var message = new OutboxMessage
        {
            Id = Guid.CreateVersion7(),
            EventType = eventType,
            SchemaVersion = schemaVersion,
            Producer = opts.ProducerName,
            AggregateType = aggregateType,
            AggregateId = aggregateId,
            UserId = userId,
            WorkspaceId = workspaceId,
            AgentRunId = agentRunId,
            PayloadJson = payloadJson,
            OccurredAt = timeProvider.GetUtcNow(),
            TraceId = resolvedTraceId
        };

        db.OutboxMessages.Add(message);
        ActivityTelemetry.EventsStaged.Add(1, new KeyValuePair<string, object?>("event.type", eventType));
        return message;
    }
}
