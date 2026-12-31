using GPOE26.ActivityEvents;
using GPOE26.Models.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GPOE26.Models;

public sealed class ModelsGatewayOptions
{
    public const string SectionName = "Models:Gateway";

    public string DefaultProviderCode { get; set; } = "openrouter";
    public string DefaultModelCode { get; set; } = "openrouter/free";
    public string DefaultOpenAiBaseUrl { get; set; } = "https://openrouter.ai/api/v1";
    public string AnthropicBaseUrl { get; set; } = "https://api.anthropic.com";
    public string? PlatformOpenAiApiKey { get; set; }
    public string? PlatformAnthropicApiKey { get; set; }
    public int RequestTimeoutSeconds { get; set; } = 90;
    public long DefaultDailyPlatformRequestLimit { get; set; } = 200;
    public decimal DefaultMonthlyPlatformBudgetUsd { get; set; } = 25.00m;
    public bool EmergencyPlatformKillSwitch { get; set; } = false;
}

public sealed class EfCredentialStore<TDbContext>(
    TDbContext db,
    IKeyEnvelopeEncryptor encryptor,
    IOutboxWriter outbox,
    TimeProvider timeProvider) : ICredentialStore
    where TDbContext : IModelsDbContext
{
    public async Task<MaskedCredentialDto> StoreUserKeyAsync(
        Guid userId,
        string providerCode,
        string rawApiKey,
        string? label,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerCode))
            throw new ModelGatewayException("invalid_provider", "Le code fournisseur est requis.", 400);
        if (string.IsNullOrWhiteSpace(rawApiKey) || rawApiKey.Trim().Length < 8)
            throw new ModelGatewayException("invalid_api_key", "Clé API invalide (longueur insuffisante).", 400);

        var normalizedProvider = providerCode.Trim().ToLowerInvariant();
        var (envelope, keyVersion) = encryptor.Encrypt(rawApiKey.Trim());
        var now = timeProvider.GetUtcNow();

        // Révoque l'ancienne clé active pour ce fournisseur afin d'avoir une clé active claire par (user, provider)
        var activeExisting = await db.UserProviderCredentials
            .Where(c => c.UserId == userId && c.ProviderCode == normalizedProvider && c.RevokedAt == null)
            .ToListAsync(ct);
        foreach (var old in activeExisting)
            old.RevokedAt = now;

        var entity = new UserProviderCredential
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            ProviderCode = normalizedProvider,
            EncryptedEnvelope = envelope,
            KeyVersion = keyVersion,
            KeyLast4 = SecretMasking.MaskLast4(rawApiKey),
            Label = string.IsNullOrWhiteSpace(label) ? null : label.Trim(),
            CreatedAt = now
        };

        db.UserProviderCredentials.Add(entity);
        outbox.Stage(
            ActivityEventTypes.ModelCredentialCreatedV1,
            "UserProviderCredential",
            entity.Id.ToString(),
            new { provider = normalizedProvider, keyVersion = entity.KeyVersion },
            userId: userId);

        await db.SaveChangesAsync(ct);
        return ToMaskedDto(entity);
    }

    public async Task<IReadOnlyList<MaskedCredentialDto>> ListUserKeysAsync(Guid userId, CancellationToken ct = default)
    {
        var items = await db.UserProviderCredentials
            .AsNoTracking()
            .Where(c => c.UserId == userId)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync(ct);

        return items.Select(ToMaskedDto).ToArray();
    }

    public async Task<bool> RevokeUserKeyAsync(Guid userId, Guid credentialId, CancellationToken ct = default)
    {
        var entity = await db.UserProviderCredentials
            .FirstOrDefaultAsync(c => c.Id == credentialId && c.UserId == userId, ct);
        if (entity is null)
            return false;

        if (entity.RevokedAt is null)
        {
            entity.RevokedAt = timeProvider.GetUtcNow();
            outbox.Stage(
                ActivityEventTypes.ModelCredentialRevokedV1,
                "UserProviderCredential",
                entity.Id.ToString(),
                new { provider = entity.ProviderCode },
                userId: userId);
            await db.SaveChangesAsync(ct);
        }

        return true;
    }

    public async Task<(Guid CredentialId, string PlaintextKey)?> ResolveActiveUserKeyAsync(
        Guid userId,
        string providerCode,
        CancellationToken ct = default)
    {
        var normalized = providerCode.Trim().ToLowerInvariant();
        var record = await db.UserProviderCredentials
            .Where(c => c.UserId == userId && c.ProviderCode == normalized && c.RevokedAt == null)
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefaultAsync(ct);

        if (record is null)
            return null;

        var decrypted = encryptor.Decrypt(record.EncryptedEnvelope);
        record.LastUsedAt = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(ct);

        return (record.Id, decrypted);
    }

    private static MaskedCredentialDto ToMaskedDto(UserProviderCredential c) => new(
        c.Id,
        c.ProviderCode,
        c.KeyLast4,
        c.Label,
        c.KeyVersion,
        c.CreatedAt,
        c.RevokedAt,
        c.LastUsedAt);
}

public sealed class EfPricingCatalog<TDbContext>(TDbContext db) : IPricingCatalog
    where TDbContext : IModelsDbContext
{
    public async Task<(decimal? Cost, string Currency, string? PricingVersion)> ComputeCostAsync(
        string providerCode,
        string modelCode,
        TokenUsage usage,
        DateTimeOffset at,
        CancellationToken ct = default)
    {
        // Règle non négociable (ADR-0007) : si les tokens ne sont pas mesurés, jamais de coût inventé.
        if (usage.InputTokens is null && usage.OutputTokens is null)
            return (null, "USD", null);

        var normalizedProvider = providerCode.Trim().ToLowerInvariant();
        var pricing = await db.ProviderPricings
            .AsNoTracking()
            .Where(p =>
                p.ProviderCode == normalizedProvider &&
                p.ModelCode == modelCode &&
                p.EffectiveFrom <= at &&
                (p.EffectiveTo == null || p.EffectiveTo > at))
            .OrderByDescending(p => p.EffectiveFrom)
            .FirstOrDefaultAsync(ct);

        if (pricing is null)
            return (null, "USD", null);

        var cachedTokens = Math.Max(0, usage.CachedInputTokens ?? 0);
        var uncachedInput = Math.Max(0, (usage.InputTokens ?? 0) - cachedTokens);
        var outputTokens = Math.Max(0, usage.OutputTokens ?? 0);

        var inputCost = uncachedInput / 1_000_000m * pricing.InputPerMillion;
        var cachedRate = pricing.CachedInputPerMillion ?? pricing.InputPerMillion;
        var cachedCost = cachedTokens / 1_000_000m * cachedRate;
        var outputCost = outputTokens / 1_000_000m * pricing.OutputPerMillion;

        var total = Math.Round(inputCost + cachedCost + outputCost, 8, MidpointRounding.AwayFromZero);
        return (total, pricing.Currency, pricing.Version);
    }
}

public sealed class EfPolicyAndQuotaResolver<TDbContext>(
    TDbContext db,
    IOptions<ModelsGatewayOptions> options,
    TimeProvider timeProvider) : IPolicyResolver
    where TDbContext : IModelsDbContext
{
    public async Task<WorkspaceModelPolicy?> GetWorkspacePolicyAsync(Guid? workspaceId, CancellationToken ct = default)
    {
        if (workspaceId is null)
            return null;

        return await db.WorkspaceModelPolicies
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.WorkspaceId == workspaceId.Value, ct);
    }

    public async Task<ModelQuotaStatus> CheckQuotaAsync(
        Guid userId,
        Guid? workspaceId,
        FundingSource fundingSource,
        CancellationToken ct = default)
    {
        // Les appels BYOK (UserFunded) ne consomment pas le quota budgétaire plateforme GPOE26
        if (fundingSource == FundingSource.UserFunded)
            return new ModelQuotaStatus(true, false, 0, long.MaxValue, 0m, decimal.MaxValue);

        if (options.Value.EmergencyPlatformKillSwitch)
            return new ModelQuotaStatus(false, true, 0, 0, 0m, 0m);

        var policy = await GetWorkspacePolicyAsync(workspaceId, ct);
        var dailyLimit = policy?.DailyPlatformRequestLimit ?? options.Value.DefaultDailyPlatformRequestLimit;
        var monthlyBudget = policy?.MonthlyPlatformBudgetUsd ?? options.Value.DefaultMonthlyPlatformBudgetUsd;

        var now = timeProvider.GetUtcNow();
        var dayStart = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, TimeSpan.Zero);
        var monthStart = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);

        var usedToday = await db.ModelRequests
            .AsNoTracking()
            .LongCountAsync(r =>
                r.UserId == userId &&
                r.FundingSource == FundingSource.PlatformFunded &&
                r.Status == "completed" &&
                r.OccurredAt >= dayStart, ct);

        var monthlyCosts = await db.ModelUsageRecords
            .AsNoTracking()
            .Where(u =>
                u.UserId == userId &&
                u.FundingSource == FundingSource.PlatformFunded &&
                u.OccurredAt >= monthStart &&
                u.EstimatedCost != null)
            .Select(u => u.EstimatedCost!.Value)
            .ToListAsync(ct);

        var usedMonth = monthlyCosts.Sum();

        var allowed = usedToday < dailyLimit && usedMonth < monthlyBudget;
        var warning80 =
            (dailyLimit > 0 && (double)usedToday / dailyLimit >= 0.8) ||
            (monthlyBudget > 0 && usedMonth / monthlyBudget >= 0.8m);

        return new ModelQuotaStatus(allowed, warning80, usedToday, dailyLimit, usedMonth, monthlyBudget);
    }
}
