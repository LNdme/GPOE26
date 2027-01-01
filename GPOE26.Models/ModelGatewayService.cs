using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using GPOE26.ActivityEvents;
using GPOE26.Models.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GPOE26.Models;

/// <summary>
/// Passerelle centrale d'accès aux modèles LLM (Phase 3) :
/// 1) Résolution politique / modèle / fournisseur
/// 2) Résolution du financement (PlatformFunded vs UserFunded BYOK) — jamais de bascule silencieuse BYOK -> Plateforme
/// 3) Contrôle de quota (80% alerte, 100% blocage 429)
/// 4) Appel adaptateur avec timeout et redaction des secrets
/// 5) Comptage exact (tokens null si non fournis) + tarifs versionnés + événements Outbox sans prompt
/// </summary>
public sealed class ModelGatewayService<TDbContext>(
    TDbContext db,
    IEnumerable<IProviderAdapter> adapters,
    ICredentialStore credentialStore,
    IPricingCatalog pricingCatalog,
    EfPolicyAndQuotaResolver<TDbContext> policyResolver,
    IOutboxWriter outbox,
    IOptions<ModelsGatewayOptions> options,
    TimeProvider timeProvider) : IModelGatewayClient, IModelCatalog
    where TDbContext : IModelsDbContext
{
    private readonly Dictionary<ProviderKind, IProviderAdapter> _adapters =
        adapters.ToDictionary(a => a.Kind);

    public async Task<IReadOnlyList<ModelCatalogEntry>> ListModelsAsync(CancellationToken ct = default)
    {
        var providers = await db.ModelProviders.AsNoTracking().ToDictionaryAsync(p => p.Code, ct);
        var models = await db.ModelDefinitions.AsNoTracking().Where(m => m.Enabled).ToListAsync(ct);

        if (models.Count == 0)
        {
            return
            [
                new ModelCatalogEntry(
                    options.Value.DefaultProviderCode,
                    ProviderKind.OpenAiCompatible,
                    options.Value.DefaultModelCode,
                    options.Value.DefaultModelCode,
                    ContextWindow: null,
                    SupportsStreaming: true,
                    SupportsVision: false,
                    Enabled: true)
            ];
        }

        return models
            .Where(m => providers.TryGetValue(m.ProviderCode, out var p) && p.Enabled)
            .Select(m => new ModelCatalogEntry(
                m.ProviderCode,
                providers[m.ProviderCode].Kind,
                m.ModelCode,
                m.DisplayName,
                m.ContextWindow,
                m.SupportsStreaming,
                m.SupportsVision,
                m.Enabled))
            .ToArray();
    }

    public async Task<ModelCatalogEntry?> FindModelAsync(string modelCode, string? providerCode = null, CancellationToken ct = default)
    {
        var all = await ListModelsAsync(ct);
        return all.FirstOrDefault(m =>
            string.Equals(m.ModelCode, modelCode, StringComparison.OrdinalIgnoreCase) &&
            (providerCode is null || string.Equals(m.ProviderCode, providerCode, StringComparison.OrdinalIgnoreCase)));
    }

    public async Task<ModelChatResponse> CompleteAsync(ModelChatRequest request, CancellationToken ct = default)
    {
        var (routing, apiKey, quota) = await PrepareCallAsync(request, ct);
        if (!_adapters.TryGetValue(routing.ProviderKind, out var adapter))
            throw new ModelGatewayException("adapter_missing", $"Aucun adaptateur enregistré pour {routing.ProviderKind}.", 500);

        var sw = Stopwatch.StartNew();
        var requestId = Guid.CreateVersion7();
        var now = timeProvider.GetUtcNow();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(options.Value.RequestTimeoutSeconds));

        try
        {
            var callResult = await adapter.CompleteAsync(new ProviderCallContext(
                routing.ProviderCode,
                routing.ProviderKind,
                routing.BaseUrl,
                routing.ModelCode,
                apiKey,
                request.Messages,
                request.MaxTokens,
                request.Temperature), timeoutCts.Token);

            sw.Stop();
            var (cost, currency, pricingVersion) = await pricingCatalog.ComputeCostAsync(
                routing.ProviderCode, routing.ModelCode, callResult.Usage, now, ct);

            await PersistSuccessAsync(
                requestId, request, routing, callResult.Usage, cost, currency, pricingVersion, sw.ElapsedMilliseconds, now, ct);

            return new ModelChatResponse(
                RequestId: requestId,
                ProviderCode: routing.ProviderCode,
                ModelCode: routing.ModelCode,
                FundingSource: routing.FundingSource,
                Content: callResult.Content,
                Usage: callResult.Usage,
                EstimatedCost: cost,
                Currency: currency,
                PricingVersion: pricingVersion,
                LatencyMs: sw.ElapsedMilliseconds,
                QuotaWarning80Percent: quota.Warning80Percent);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            var errorCode = ex is ModelGatewayException mgx ? mgx.Code : "provider_error";
            await PersistFailureAsync(requestId, request, routing, errorCode, sw.ElapsedMilliseconds, now, ct);

            var redactedMessage = SecretMasking.Redact(ex.Message, apiKey);
            if (ex is ModelGatewayException original)
                throw new ModelGatewayException(original.Code, redactedMessage, original.StatusCode);

            throw new ModelGatewayException("provider_error", redactedMessage, 502);
        }
    }

    public async IAsyncEnumerable<ModelStreamChunk> StreamAsync(
        ModelChatRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var (routing, apiKey, _) = await PrepareCallAsync(request, ct);
        if (!_adapters.TryGetValue(routing.ProviderKind, out var adapter))
            throw new ModelGatewayException("adapter_missing", $"Aucun adaptateur enregistré pour {routing.ProviderKind}.", 500);

        var sw = Stopwatch.StartNew();
        var requestId = Guid.CreateVersion7();
        var now = timeProvider.GetUtcNow();
        TokenUsage? finalUsage = null;

        await foreach (var chunk in adapter.StreamAsync(new ProviderCallContext(
            routing.ProviderCode,
            routing.ProviderKind,
            routing.BaseUrl,
            routing.ModelCode,
            apiKey,
            request.Messages,
            request.MaxTokens,
            request.Temperature), ct))
        {
            if (chunk.IsCompleted)
                finalUsage = chunk.FinalUsage;
            yield return chunk;
        }

        sw.Stop();
        var usage = finalUsage ?? new TokenUsage(null, null, null, null, MeasurementSource.Unavailable);
        var (cost, currency, pricingVersion) = await pricingCatalog.ComputeCostAsync(
            routing.ProviderCode, routing.ModelCode, usage, now, ct);

        await PersistSuccessAsync(
            requestId, request, routing, usage, cost, currency, pricingVersion, sw.ElapsedMilliseconds, now, ct);
    }

    public async Task<IReadOnlyList<UsageBreakdownDto>> GetUserUsageAsync(
        Guid userId,
        DateTimeOffset fromUtc,
        CancellationToken ct = default)
    {
        var rows = await db.ModelUsageRecords
            .AsNoTracking()
            .Where(u => u.UserId == userId && u.OccurredAt >= fromUtc)
            .ToListAsync(ct);

        return rows
            .GroupBy(u => new { u.ProviderCode, u.ModelCode, u.FundingSource, u.Currency })
            .Select(g => new UsageBreakdownDto(
                g.Key.ProviderCode,
                g.Key.ModelCode,
                g.Key.FundingSource,
                g.LongCount(),
                g.Sum(x => (long)(x.InputTokens ?? 0)),
                g.Sum(x => (long)(x.OutputTokens ?? 0)),
                g.Sum(x => x.EstimatedCost ?? 0m),
                g.Key.Currency))
            .OrderByDescending(x => x.RequestCount)
            .ToArray();
    }

    private async Task<(ModelRoutingDecision Routing, string ApiKey, ModelQuotaStatus Quota)> PrepareCallAsync(
        ModelChatRequest request,
        CancellationToken ct)
    {
        if (request.Messages.Count == 0)
            throw new ModelGatewayException("empty_messages", "Au moins un message est requis.", 400);

        var policy = await policyResolver.GetWorkspacePolicyAsync(request.WorkspaceId, ct);
        var providerCode = (request.PreferredProvider ?? options.Value.DefaultProviderCode).Trim().ToLowerInvariant();
        var modelCode = string.IsNullOrWhiteSpace(request.PreferredModel)
            ? options.Value.DefaultModelCode
            : request.PreferredModel.Trim();

        // Vérification liste blanche des modèles de l'espace si configurée
        if (policy is not null && !string.IsNullOrWhiteSpace(policy.AllowedModelsJson) && policy.AllowedModelsJson != "[]")
        {
            var allowed = JsonSerializer.Deserialize<string[]>(policy.AllowedModelsJson) ?? [];
            if (allowed.Length > 0 && !allowed.Contains(modelCode, StringComparer.OrdinalIgnoreCase))
            {
                throw new ModelGatewayException(
                    "model_not_allowed",
                    $"Le modèle '{modelCode}' n'est pas autorisé par la politique de cet espace.",
                    403);
            }
        }

        // Résolution du fournisseur (table DB ou défaut config)
        var providerRecord = await db.ModelProviders
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Code == providerCode, ct);

        if (providerRecord is not null && !providerRecord.Enabled)
            throw new ModelGatewayException("provider_disabled", $"Le fournisseur '{providerCode}' est désactivé.", 503);

        var providerKind = providerRecord?.Kind ?? (providerCode == "anthropic" ? ProviderKind.Anthropic : ProviderKind.OpenAiCompatible);
        var baseUrl = providerRecord?.BaseUrl ?? (providerKind == ProviderKind.Anthropic
            ? options.Value.AnthropicBaseUrl
            : options.Value.DefaultOpenAiBaseUrl);

        // Résolution de la source de financement (ADR-0006)
        var fundingSource = ResolveFundingSource(request.RequestedFunding, policy);
        Guid? credentialId = null;
        string apiKey;

        if (fundingSource == FundingSource.UserFunded)
        {
            var userKey = await credentialStore.ResolveActiveUserKeyAsync(request.UserId, providerCode, ct);
            if (userKey is null)
            {
                // INVARIANT CRITIQUE : une clé BYOK absente/révoquée ne retombe JAMAIS silencieusement sur PlatformFunded !
                throw new ModelGatewayException(
                    "byok_credential_invalid",
                    $"Aucune clé BYOK active trouvée pour le fournisseur '{providerCode}'. Aucun basculement sur le budget plateforme n'est effectué.",
                    400);
            }

            credentialId = userKey.Value.CredentialId;
            apiKey = userKey.Value.PlaintextKey;
        }
        else
        {
            apiKey = providerKind == ProviderKind.Anthropic
                ? options.Value.PlatformAnthropicApiKey ?? string.Empty
                : options.Value.PlatformOpenAiApiKey ?? string.Empty;

            if (string.IsNullOrWhiteSpace(apiKey) && !baseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase))
            {
                throw new ModelGatewayException(
                    "platform_provider_unconfigured",
                    $"La clé plateforme pour '{providerCode}' n'est pas configurée.",
                    503);
            }
        }

        // Vérification quota plateforme (alerte 80 %, arrêt 100 % HTTP 429)
        var quota = await policyResolver.CheckQuotaAsync(request.UserId, request.WorkspaceId, fundingSource, ct);
        if (!quota.Allowed)
        {
            throw new ModelGatewayException(
                "quota_exceeded",
                "Quota ou budget mensuel plateforme atteint (100 %). Ajoutez une clé BYOK personnelle pour continuer.",
                429);
        }

        var decision = new ModelRoutingDecision(providerCode, providerKind, baseUrl, modelCode, fundingSource, credentialId);
        return (decision, apiKey, quota);
    }

    private static FundingSource ResolveFundingSource(FundingSource? requested, WorkspaceModelPolicy? policy)
    {
        if (policy?.DefaultFunding == WorkspaceFundingMode.ByokOnly)
            return FundingSource.UserFunded;

        if (requested is not null)
            return requested.Value;

        return policy?.DefaultFunding == WorkspaceFundingMode.UserFunded
            ? FundingSource.UserFunded
            : FundingSource.PlatformFunded;
    }

    private async Task PersistSuccessAsync(
        Guid requestId,
        ModelChatRequest request,
        ModelRoutingDecision routing,
        TokenUsage usage,
        decimal? cost,
        string currency,
        string? pricingVersion,
        long latencyMs,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var traceId = Activity.Current?.TraceId.ToString();

        db.ModelRequests.Add(new ModelRequestRecord
        {
            Id = requestId,
            UserId = request.UserId,
            WorkspaceId = request.WorkspaceId,
            ProviderCode = routing.ProviderCode,
            ModelCode = routing.ModelCode,
            FundingSource = routing.FundingSource,
            Status = "completed",
            LatencyMs = latencyMs,
            TraceId = traceId,
            AgentRunId = request.AgentRunId,
            FeatureTag = request.FeatureTag,
            OccurredAt = now
        });

        db.ModelUsageRecords.Add(new ModelUsageRecord
        {
            Id = Guid.CreateVersion7(),
            RequestId = requestId,
            UserId = request.UserId,
            WorkspaceId = request.WorkspaceId,
            ProviderCode = routing.ProviderCode,
            ModelCode = routing.ModelCode,
            FundingSource = routing.FundingSource,
            InputTokens = usage.InputTokens,
            OutputTokens = usage.OutputTokens,
            CachedInputTokens = usage.CachedInputTokens,
            ReasoningTokens = usage.ReasoningTokens,
            EstimatedCost = cost,
            Currency = currency,
            PricingVersion = pricingVersion,
            MeasurementSource = usage.Source,
            OccurredAt = now
        });

        outbox.Stage(
            ActivityEventTypes.ModelRequestCompletedV1,
            "ModelRequest",
            requestId.ToString(),
            new
            {
                provider = routing.ProviderCode,
                model = routing.ModelCode,
                fundingSource = routing.FundingSource.ToString(),
                latencyMs,
                featureTag = request.FeatureTag
            },
            userId: request.UserId,
            workspaceId: request.WorkspaceId,
            agentRunId: request.AgentRunId);

        outbox.Stage(
            ActivityEventTypes.ModelUsageRecordedV1,
            "ModelUsage",
            requestId.ToString(),
            new
            {
                provider = routing.ProviderCode,
                model = routing.ModelCode,
                fundingSource = routing.FundingSource.ToString(),
                inputTokens = usage.InputTokens,
                outputTokens = usage.OutputTokens,
                estimatedCost = cost,
                currency,
                pricingVersion,
                measurementSource = usage.Source.ToString()
            },
            userId: request.UserId,
            workspaceId: request.WorkspaceId,
            agentRunId: request.AgentRunId);

        await db.SaveChangesAsync(ct);
    }

    private async Task PersistFailureAsync(
        Guid requestId,
        ModelChatRequest request,
        ModelRoutingDecision routing,
        string errorCode,
        long latencyMs,
        DateTimeOffset now,
        CancellationToken ct)
    {
        db.ModelRequests.Add(new ModelRequestRecord
        {
            Id = requestId,
            UserId = request.UserId,
            WorkspaceId = request.WorkspaceId,
            ProviderCode = routing.ProviderCode,
            ModelCode = routing.ModelCode,
            FundingSource = routing.FundingSource,
            Status = "failed",
            ErrorCode = errorCode,
            LatencyMs = latencyMs,
            TraceId = Activity.Current?.TraceId.ToString(),
            AgentRunId = request.AgentRunId,
            FeatureTag = request.FeatureTag,
            OccurredAt = now
        });

        await db.SaveChangesAsync(ct);
    }
}
