using GPOE26.Models.Contracts;

namespace GPOE26.Models;

public sealed class ModelProviderRecord
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Code { get; set; }
    public required string DisplayName { get; set; }
    public ProviderKind Kind { get; set; }
    public required string BaseUrl { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed class ModelDefinitionRecord
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ProviderId { get; set; }
    public required string ProviderCode { get; set; }
    public required string ModelCode { get; set; }
    public required string DisplayName { get; set; }
    public int? ContextWindow { get; set; }
    public bool SupportsStreaming { get; set; } = true;
    public bool SupportsVision { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed class UserProviderCredential
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid UserId { get; set; }
    public required string ProviderCode { get; set; }
    public required string EncryptedEnvelope { get; set; }
    public required string KeyVersion { get; set; }
    public required string KeyLast4 { get; set; }
    public string? Label { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
}

public sealed class WorkspaceModelPolicy
{
    public Guid WorkspaceId { get; set; }
    public WorkspaceFundingMode DefaultFunding { get; set; } = WorkspaceFundingMode.PlatformFunded;
    public bool AllowPlatformFallback { get; set; } = false;
    public string AllowedModelsJson { get; set; } = "[]";
    public long DailyPlatformRequestLimit { get; set; } = 200;
    public decimal MonthlyPlatformBudgetUsd { get; set; } = 25.00m;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ModelRequestRecord
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid UserId { get; set; }
    public Guid? WorkspaceId { get; set; }
    public required string ProviderCode { get; set; }
    public required string ModelCode { get; set; }
    public FundingSource FundingSource { get; set; }
    public required string Status { get; set; }
    public string? ErrorCode { get; set; }
    public long LatencyMs { get; set; }
    public string? TraceId { get; set; }
    public Guid? AgentRunId { get; set; }
    public string? FeatureTag { get; set; }
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ModelUsageRecord
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid RequestId { get; set; }
    public Guid UserId { get; set; }
    public Guid? WorkspaceId { get; set; }
    public required string ProviderCode { get; set; }
    public required string ModelCode { get; set; }
    public FundingSource FundingSource { get; set; }
    public int? InputTokens { get; set; }
    public int? OutputTokens { get; set; }
    public int? CachedInputTokens { get; set; }
    public int? ReasoningTokens { get; set; }
    public decimal? EstimatedCost { get; set; }
    public string Currency { get; set; } = "USD";
    public string? PricingVersion { get; set; }
    public MeasurementSource MeasurementSource { get; set; }
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ProviderPricingRecord
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string ProviderCode { get; set; }
    public required string ModelCode { get; set; }
    public DateTimeOffset EffectiveFrom { get; set; }
    public DateTimeOffset? EffectiveTo { get; set; }
    public decimal InputPerMillion { get; set; }
    public decimal OutputPerMillion { get; set; }
    public decimal? CachedInputPerMillion { get; set; }
    public string Currency { get; set; } = "USD";
    public required string Version { get; set; }
}
