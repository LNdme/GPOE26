namespace GPOE26.Agent.Execution;

public enum AgentRuntimeKind
{
    Maf,
    Mcp,
    Pi
}

public enum AgentRunStatus
{
    Pending,
    Queued,
    Provisioning,
    Running,
    WaitingForApproval,
    Completed,
    Failed,
    Cancelled,
    TimedOut
}

public enum ApprovalDecision
{
    Pending,
    Approved,
    Denied,
    Expired
}

public sealed class AgentRunRecord
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid UserId { get; set; }
    public Guid? WorkspaceId { get; set; }
    public AgentRuntimeKind Runtime { get; set; } = AgentRuntimeKind.Maf;
    public required string ProfileId { get; set; }
    public AgentRunStatus Status { get; set; } = AgentRunStatus.Pending;
    public required string InputJson { get; set; }
    public string ConfigJson { get; set; } = "{}";
    public required string IdempotencyKey { get; set; }
    public int Attempt { get; set; }
    public int MaxAttempts { get; set; } = 3;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset QueuedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public DateTimeOffset? CancelRequestedAt { get; set; }
    public DateTimeOffset TimeoutAt { get; set; }
    public string? TraceId { get; set; }
    public string? LeaseOwner { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public long FencingToken { get; set; }
    public string? LastError { get; set; }
    public string? ResultSummary { get; set; }
}

public sealed class AgentRunEventRecord
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid RunId { get; set; }
    public long Seq { get; set; }
    public required string EventType { get; set; }
    public required string PayloadJson { get; set; }
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AgentRunApprovalRecord
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid RunId { get; set; }
    public required string ToolCallId { get; set; }
    public required string ToolName { get; set; }
    public required string ArgsHash { get; set; }
    public DateTimeOffset RequestedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public ApprovalDecision Decision { get; set; } = ApprovalDecision.Pending;
    public Guid? DecidedByUserId { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? Comment { get; set; }
}

public sealed class AgentRunArtifactRecord
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid RunId { get; set; }
    public required string Kind { get; set; }
    public required string StorageKey { get; set; }
    public required string ContentType { get; set; }
    public long SizeBytes { get; set; }
    public required string Sha256 { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AgentRuntimeProfileRecord
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public AgentRuntimeKind Runtime { get; set; }
    public required string ProfileId { get; set; }
    public required string Version { get; set; }
    public string CapabilitiesJson { get; set; } = "{}";
    public bool Enabled { get; set; } = true;
}
