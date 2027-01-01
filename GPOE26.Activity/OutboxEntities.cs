namespace GPOE26.ActivityEvents;

/// <summary>
/// Entrée de la table transactionnelle Outbox écrite dans la même transaction que la mutation métier.
/// </summary>
public sealed class OutboxMessage
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string EventType { get; set; }
    public int SchemaVersion { get; set; } = 1;
    public required string Producer { get; set; }
    public required string AggregateType { get; set; }
    public required string AggregateId { get; set; }
    public Guid? UserId { get; set; }
    public Guid? WorkspaceId { get; set; }
    public Guid? AgentRunId { get; set; }
    public required string PayloadJson { get; set; }
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? PublishedAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public DateTimeOffset? DeadLetteredAt { get; set; }
    public string? LastError { get; set; }
    public string? TraceId { get; set; }

    public ActivityEventEnvelope ToEnvelope() => new(
        EventId: Id,
        EventType: EventType,
        SchemaVersion: SchemaVersion,
        OccurredAt: OccurredAt,
        Producer: Producer,
        AggregateType: AggregateType,
        AggregateId: AggregateId,
        UserId: UserId,
        WorkspaceId: WorkspaceId,
        AgentRunId: AgentRunId,
        TraceId: TraceId,
        PayloadJson: PayloadJson);
}

/// <summary>
/// Journal d'idempotence garantissant qu'un consommateur donné traite chaque EventId au plus une fois.
/// </summary>
public sealed class ProcessedActivityEvent
{
    public Guid EventId { get; set; }
    public required string ConsumerName { get; set; }
    public DateTimeOffset ProcessedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Projection append-only des événements métier publiés (socle Analytics Phase 5, rétention 90 j ADR-0012).
/// </summary>
public sealed class ActivityEventRecord
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid EventId { get; set; }
    public required string EventType { get; set; }
    public int SchemaVersion { get; set; } = 1;
    public required string Producer { get; set; }
    public string AggregateType { get; set; } = string.Empty;
    public string AggregateId { get; set; } = string.Empty;
    public Guid? UserId { get; set; }
    public Guid? WorkspaceId { get; set; }
    public Guid? AgentRunId { get; set; }
    public required string PayloadJson { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public DateTimeOffset ReceivedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? TraceId { get; set; }
}
