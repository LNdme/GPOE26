using GPOE26.ActivityEvents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GPOE26.Identity;

public sealed record OAuthStartResult(string State, string AuthorizationUrl, DateTimeOffset ExpiresAt);

public sealed class IdentityDomainException(string code, string message, int statusCode = 400) : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}

public sealed class IdentityOAuthService<TDbContext>(
    TDbContext db,
    IEnumerable<IOAuthProviderClient> providerClients,
    IdentitySessionService<TDbContext> sessions,
    IOutboxWriter outbox,
    IOptions<IdentityV2Options> options,
    TimeProvider timeProvider)
    where TDbContext : IIdentityDbContext
{
    private readonly Dictionary<ExternalIdentityProvider, IOAuthProviderClient> _clients =
        providerClients.ToDictionary(c => c.Provider);

    public async Task<OAuthStartResult> BeginOAuthAsync(
        ExternalIdentityProvider provider,
        OAuthFlowKind flowKind,
        string redirectUri,
        ClientKind clientKind,
        Guid? initiatingUserId = null,
        CancellationToken ct = default)
    {
        if (!IsRedirectUriAllowed(redirectUri))
        {
            throw new IdentityDomainException(
                "invalid_redirect_uri",
                "L'URI de redirection ne figure pas dans la liste blanche autorisée.",
                400);
        }

        if (!_clients.TryGetValue(provider, out var client))
            throw new IdentityDomainException("provider_unsupported", $"Fournisseur '{provider}' non supporté.", 400);

        var now = timeProvider.GetUtcNow();
        var state = IdentityCrypto.GenerateOpaqueToken(24);
        var codeVerifier = IdentityCrypto.GenerateOpaqueToken(32);
        var nonce = provider == ExternalIdentityProvider.Google ? IdentityCrypto.GenerateOpaqueToken(16) : null;
        var challenge = IdentityCrypto.ComputePkceChallengeS256(codeVerifier);

        var record = new OAuthStateRecord
        {
            State = state,
            Provider = provider,
            FlowKind = flowKind,
            CodeVerifier = codeVerifier,
            Nonce = nonce,
            RedirectUri = redirectUri,
            InitiatingUserId = initiatingUserId,
            ClientKind = clientKind,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(options.Value.OAuthStateMinutes)
        };

        var authUrl = client.BuildAuthorizationUrl(record, challenge);
        db.OAuthStates.Add(record);
        await db.SaveChangesAsync(ct);

        return new OAuthStartResult(state, authUrl, record.ExpiresAt);
    }

    public async Task<OAuthStateRecord> ConsumeStateAsync(
        string state,
        ExternalIdentityProvider expectedProvider,
        OAuthFlowKind expectedFlow,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(state))
            throw new IdentityDomainException("invalid_oauth_state", "Paramètre state OAuth manquant.", 400);

        var now = timeProvider.GetUtcNow();
        var record = await db.OAuthStates.FirstOrDefaultAsync(s => s.State == state, ct);
        if (record is null || record.Provider != expectedProvider || record.FlowKind != expectedFlow)
            throw new IdentityDomainException("invalid_oauth_state", "État OAuth invalide ou inconnu.", 400);

        if (record.ConsumedAt is not null)
            throw new IdentityDomainException("oauth_state_replayed", "Cet état OAuth a déjà été consommé (rejeu refusé).", 400);

        if (record.ExpiresAt <= now)
            throw new IdentityDomainException("oauth_state_expired", "Cet état OAuth a expiré.", 400);

        record.ConsumedAt = now;
        await db.SaveChangesAsync(ct);
        return record;
    }

    public Task<OAuthExternalProfile> ExchangeCodeAsync(
        OAuthStateRecord consumedState,
        string code,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(code))
            throw new IdentityDomainException("missing_oauth_code", "Code d'autorisation OAuth manquant.", 400);

        if (!_clients.TryGetValue(consumedState.Provider, out var client))
            throw new IdentityDomainException("provider_unsupported", "Fournisseur non supporté.", 400);

        return client.ExchangeCodeAsync(code, consumedState, ct);
    }

    public Task<ExternalIdentity?> FindExternalIdentityAsync(
        ExternalIdentityProvider provider,
        string providerUserId,
        CancellationToken ct = default) =>
        db.ExternalIdentities.FirstOrDefaultAsync(
            e => e.Provider == provider && e.ProviderUserId == providerUserId, ct);

    /// <summary>
    /// Lie une identité externe au compte authentifié : exige une authentification récente (&lt; 5 min),
    /// interdit toute fusion automatique par e-mail et bloque toute collision avec un autre compte.
    /// </summary>
    public async Task<ExternalIdentity> LinkIdentityAsync(
        Guid userId,
        DateTimeOffset recentAuthAt,
        OAuthExternalProfile profile,
        string? ipHash = null,
        CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();
        if (now - recentAuthAt > TimeSpan.FromMinutes(options.Value.RecentAuthMaxMinutes))
        {
            throw new IdentityDomainException(
                "recent_auth_required",
                "Une reconnexion récente (< 5 min) est obligatoire pour lier un fournisseur d'identité.",
                403);
        }

        var existing = await db.ExternalIdentities.FirstOrDefaultAsync(
            e => e.Provider == profile.Provider && e.ProviderUserId == profile.ProviderUserId, ct);

        if (existing is not null)
        {
            if (existing.UserId == userId)
                return existing;

            sessions.AddAudit(userId, "identity.link_conflict", profile.Provider.ToString(), ipHash);
            await db.SaveChangesAsync(ct);

            throw new IdentityDomainException(
                "identity_already_linked",
                "Ce compte externe est déjà lié à un autre compte GPOE26.",
                409);
        }

        var identity = new ExternalIdentity
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            Provider = profile.Provider,
            ProviderUserId = profile.ProviderUserId,
            ProviderUsername = profile.Username,
            EmailAtProvider = profile.Email,
            EmailVerifiedAtProvider = profile.EmailVerified,
            CreatedAt = now
        };

        db.ExternalIdentities.Add(identity);
        sessions.AddAudit(userId, "identity.linked", profile.Provider.ToString(), ipHash);
        outbox.Stage(
            eventType: ActivityEventTypes.UserIdentityLinkedV1,
            aggregateType: "User",
            aggregateId: userId.ToString(),
            payload: new { provider = profile.Provider.ToString().ToLowerInvariant() },
            userId: userId);

        await db.SaveChangesAsync(ct);
        return identity;
    }

    /// <summary>
    /// Dissocie un fournisseur externe en interdisant de supprimer le dernier moyen de connexion du compte.
    /// </summary>
    public async Task UnlinkIdentityAsync(
        Guid userId,
        ExternalIdentityProvider provider,
        bool hasLocalPassword,
        string? ipHash = null,
        CancellationToken ct = default)
    {
        var allForUser = await db.ExternalIdentities
            .Where(e => e.UserId == userId)
            .ToListAsync(ct);

        var target = allForUser.FirstOrDefault(e => e.Provider == provider);
        if (target is null)
            throw new IdentityDomainException("identity_not_found", "Ce fournisseur n'est pas lié à votre compte.", 404);

        var remainingExternalCount = allForUser.Count - 1;
        if (!hasLocalPassword && remainingExternalCount == 0)
        {
            throw new IdentityDomainException(
                "last_login_method",
                "Impossible de dissocier votre dernier moyen de connexion. Définissez d'abord un mot de passe ou liez un autre fournisseur.",
                409);
        }

        db.ExternalIdentities.Remove(target);
        sessions.AddAudit(userId, "identity.unlinked", provider.ToString(), ipHash);
        await db.SaveChangesAsync(ct);
    }

    public bool IsRedirectUriAllowed(string? redirectUri)
    {
        if (string.IsNullOrWhiteSpace(redirectUri))
            return false;

        return options.Value.AllowedRedirectUris.Any(allowed =>
            string.Equals(allowed, redirectUri.Trim(), StringComparison.Ordinal));
    }
}
