namespace GPOE26.Models.Contracts;

public enum FundingSource
{
    PlatformFunded,
    UserFunded
}

public enum WorkspaceFundingMode
{
    PlatformFunded,
    UserFunded,
    ByokOnly
}

public enum ProviderKind
{
    OpenAiCompatible,
    Anthropic,
    Google
}

public enum MeasurementSource
{
    ProviderResponse,
    Estimated,
    Unavailable
}

public sealed record ModelMessage(string Role, string Content);

public sealed record ModelChatRequest(
    Guid UserId,
    Guid? WorkspaceId,
    IReadOnlyList<ModelMessage> Messages,
    string? PreferredModel = null,
    string? PreferredProvider = null,
    FundingSource? RequestedFunding = null,
    int MaxTokens = 2048,
    double Temperature = 0.4,
    Guid? AgentRunId = null,
    string? FeatureTag = null);

public sealed record TokenUsage(
    int? InputTokens,
    int? OutputTokens,
    int? CachedInputTokens,
    int? ReasoningTokens,
    MeasurementSource Source);

public sealed record ModelChatResponse(
    Guid RequestId,
    string ProviderCode,
    string ModelCode,
    FundingSource FundingSource,
    string Content,
    TokenUsage Usage,
    decimal? EstimatedCost,
    string Currency,
    string? PricingVersion,
    long LatencyMs,
    bool QuotaWarning80Percent);

public sealed record ModelStreamChunk(
    string? TextDelta,
    bool IsCompleted,
    TokenUsage? FinalUsage = null);

public sealed record ModelCatalogEntry(
    string ProviderCode,
    ProviderKind ProviderKind,
    string ModelCode,
    string DisplayName,
    int? ContextWindow,
    bool SupportsStreaming,
    bool SupportsVision,
    bool Enabled);

public sealed record MaskedCredentialDto(
    Guid Id,
    string ProviderCode,
    string KeyLast4,
    string? Label,
    string KeyVersion,
    DateTimeOffset CreatedAt,
    DateTimeOffset? RevokedAt,
    DateTimeOffset? LastUsedAt);

public sealed record ModelRoutingDecision(
    string ProviderCode,
    ProviderKind ProviderKind,
    string BaseUrl,
    string ModelCode,
    FundingSource FundingSource,
    Guid? CredentialId);

public sealed record ModelQuotaStatus(
    bool Allowed,
    bool Warning80Percent,
    long UsedRequestsToday,
    long DailyRequestLimit,
    decimal UsedCostThisMonth,
    decimal MonthlyBudgetLimit);

public sealed record ProviderCallContext(
    string ProviderCode,
    ProviderKind ProviderKind,
    string BaseUrl,
    string ModelCode,
    string ApiKey,
    IReadOnlyList<ModelMessage> Messages,
    int MaxTokens,
    double Temperature);

public sealed record ProviderCallResult(
    string Content,
    TokenUsage Usage);

public sealed record UsageBreakdownDto(
    string ProviderCode,
    string ModelCode,
    FundingSource FundingSource,
    long RequestCount,
    long TotalInputTokens,
    long TotalOutputTokens,
    decimal TotalEstimatedCost,
    string Currency);

public sealed class ModelGatewayException(string code, string message, int statusCode = 400) : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}

public interface IModelGatewayClient
{
    Task<ModelChatResponse> CompleteAsync(ModelChatRequest request, CancellationToken ct = default);
    IAsyncEnumerable<ModelStreamChunk> StreamAsync(ModelChatRequest request, CancellationToken ct = default);
}

public interface IModelCatalog
{
    Task<IReadOnlyList<ModelCatalogEntry>> ListModelsAsync(CancellationToken ct = default);
    Task<ModelCatalogEntry?> FindModelAsync(string modelCode, string? providerCode = null, CancellationToken ct = default);
}

public interface ICredentialStore
{
    Task<MaskedCredentialDto> StoreUserKeyAsync(
        Guid userId,
        string providerCode,
        string rawApiKey,
        string? label,
        CancellationToken ct = default);

    Task<IReadOnlyList<MaskedCredentialDto>> ListUserKeysAsync(Guid userId, CancellationToken ct = default);
    Task<bool> RevokeUserKeyAsync(Guid userId, Guid credentialId, CancellationToken ct = default);
    Task<(Guid CredentialId, string PlaintextKey)?> ResolveActiveUserKeyAsync(Guid userId, string providerCode, CancellationToken ct = default);
}

public interface IProviderAdapter
{
    ProviderKind Kind { get; }
    Task<ProviderCallResult> CompleteAsync(ProviderCallContext context, CancellationToken ct = default);
    IAsyncEnumerable<ModelStreamChunk> StreamAsync(ProviderCallContext context, CancellationToken ct = default);
}

public interface IPricingCatalog
{
    Task<(decimal? Cost, string Currency, string? PricingVersion)> ComputeCostAsync(
        string providerCode,
        string modelCode,
        TokenUsage usage,
        DateTimeOffset at,
        CancellationToken ct = default);
}

public interface IPolicyResolver
{
    Task<ModelQuotaStatus> CheckQuotaAsync(Guid userId, Guid? workspaceId, FundingSource fundingSource, CancellationToken ct = default);
}
