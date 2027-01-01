using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using GPOE26.ActivityEvents;
using GPOE26.Identity;
using GPOE26.ServiceDefaults.Features;
using GPOE26.Workspaces.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using User.Data;
using User.DTOs;
using User.Helper;
using User.Model;
using User.Service;

namespace User.Endpoints;

/// <summary>
/// Routes Identity V2 (/api/v1/auth/*) en coexistence avec les routes legacy (/auth/*) (ADR-0005, ADR-0013).
/// </summary>
public static class IdentityV2Endpoints
{
    public static void MapIdentityV2Endpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/auth").WithTags("Identity V2");

        group.MapGet("/providers", (IOptions<IdentityV2Options> opts, IOptions<V2FeatureFlags> flags) =>
        {
            var cfg = opts.Value;
            return Results.Ok(new
            {
                identityV2Enabled = flags.Value.IdentityV2,
                oauthEnabled = flags.Value.IdentityOAuth,
                providers = new object[]
                {
                    new { id = "local", enabled = true },
                    new { id = "google", enabled = flags.Value.IdentityOAuth && cfg.Google.Enabled },
                    new { id = "github", enabled = flags.Value.IdentityOAuth && cfg.GitHub.Enabled }
                }
            });
        })
        .WithSummary("Lister les fournisseurs d'authentification disponibles");

        group.MapPost("/login", async (
            V2LoginRequest req,
            HttpContext http,
            UserContext db,
            ProfileService profiles,
            WorkspaceService workspaces,
            IdentitySessionService<UserContext> sessions,
            IOutboxWriter outbox,
            CancellationToken ct) =>
        {
            var login = req.Identifier.Trim();
            var normalizedId = login.ToLowerInvariant();
            var ip = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var ipHash = IdentityCrypto.Sha256Hex(ip);

            if (await sessions.IsLockedOutAsync(normalizedId, ct))
            {
                return ProblemError(http, 429, "account_temporarily_locked",
                    "Trop de tentatives échouées. Réessayez plus tard.");
            }

            var user = login.Contains('@')
                ? await db.AppUsers.FirstOrDefaultAsync(u => u.Email == normalizedId, ct)
                : await db.AppUsers.FirstOrDefaultAsync(u => u.Username == login, ct)
                  ?? (await db.AppUsers.Where(u => u.Username.ToLower() == normalizedId).Take(2).ToListAsync(ct)) switch
                     {
                         [var only] => only,
                         _ => null
                     };

            if (user is null || string.IsNullOrEmpty(user.PasswordHash) || !BCrypt.Net.BCrypt.Verify(req.Password, user.PasswordHash))
            {
                await sessions.RecordLoginAttemptAsync(normalizedId, ip, "local", "failed", ct);
                outbox.Stage(
                    ActivityEventTypes.UserLoginFailedV1,
                    "User",
                    user?.Id.ToString() ?? "unknown",
                    new { method = "local", reason = "invalid_credentials" },
                    userId: user?.Id);
                await db.SaveChangesAsync(ct);
                return ProblemError(http, 401, "invalid_credentials", "Identifiants invalides.");
            }

            user.LastLoginAt = DateTime.UtcNow;
            await sessions.RecordLoginAttemptAsync(normalizedId, ip, "local", "succeeded", ct);
            var issued = await sessions.CreateSessionAsync(user.Id, req.ClientKind, req.DeviceLabel, ipHash, ct);
            var activeWorkspace = await workspaces.DefaultForAsync(user);
            var auth = await profiles.AuthAsync(user, activeWorkspace: activeWorkspace);

            outbox.Stage(
                ActivityEventTypes.UserLoggedInV1,
                "User",
                user.Id.ToString(),
                new { method = "local", clientKind = req.ClientKind.ToString() },
                userId: user.Id,
                workspaceId: activeWorkspace?.Id);
            await db.SaveChangesAsync(ct);

            return Results.Ok(new V2AuthTokenResponse(
                AccessToken: auth.Token,
                AccessTokenExpiresAt: auth.ExpiresAt,
                RefreshToken: issued.RefreshToken,
                RefreshTokenExpiresAt: issued.RefreshExpiresAt,
                SessionId: issued.SessionId,
                User: auth.Profile));
        })
        .WithSummary("Connexion locale V2 avec session serveur et refresh token tournant");

        group.MapPost("/refresh", async (
            V2RefreshRequest req,
            HttpContext http,
            UserContext db,
            ProfileService profiles,
            WorkspaceService workspaces,
            IdentitySessionService<UserContext> sessions,
            CancellationToken ct) =>
        {
            var ipHash = IdentityCrypto.Sha256Hex(http.Connection.RemoteIpAddress?.ToString() ?? "unknown");
            var result = await sessions.RotateRefreshTokenAsync(req.RefreshToken, ipHash, ct);

            if (result.Status == RefreshRotationStatus.ReuseDetectedSessionRevoked)
            {
                return ProblemError(http, 401, "refresh_token_reuse_detected",
                    "Réutilisation d'un jeton de rafraîchissement détectée : la session a été révoquée.");
            }

            if (result.Status != RefreshRotationStatus.Succeeded || result.UserId is not { } userId)
                return ProblemError(http, 401, "invalid_refresh_token", "Jeton de rafraîchissement invalide ou expiré.");

            var user = await db.AppUsers.FirstOrDefaultAsync(u => u.Id == userId, ct);
            if (user is null)
                return ProblemError(http, 401, "user_not_found", "Compte introuvable.");

            var activeWorkspace = await workspaces.CurrentOrDefaultAsync(user, req.WorkspaceId);
            var auth = await profiles.AuthAsync(user, activeWorkspace: activeWorkspace);

            return Results.Ok(new V2AuthTokenResponse(
                AccessToken: auth.Token,
                AccessTokenExpiresAt: auth.ExpiresAt,
                RefreshToken: result.NewRefreshToken!,
                RefreshTokenExpiresAt: result.RefreshExpiresAt!.Value,
                SessionId: result.SessionId!.Value,
                User: auth.Profile));
        })
        .WithSummary("Renouveler une session V2 par rotation du refresh token opaque");

        group.MapPost("/logout", async (
            V2LogoutRequest req,
            ClaimsPrincipal principal,
            HttpContext http,
            IdentitySessionService<UserContext> sessions,
            CancellationToken ct) =>
        {
            if (principal.GetUserId() is not { } userId)
                return Results.Unauthorized();

            var ipHash = IdentityCrypto.Sha256Hex(http.Connection.RemoteIpAddress?.ToString() ?? "unknown");
            if (req.AllSessions)
            {
                var count = await sessions.RevokeAllUserSessionsAsync(userId, "user_logout_all", ipHash, ct);
                return Results.Ok(new { revokedSessions = count });
            }

            if (req.SessionId is not { } sessionId)
                return ProblemError(http, 400, "session_id_required", "sessionId ou allSessions=true est requis.");

            await sessions.RevokeSessionAsync(sessionId, userId, "user_logout", ipHash, ct);
            return Results.Ok(new { revokedSessions = 1 });
        })
        .RequireAuthorization()
        .WithSummary("Révoquer une session ou toutes les sessions de l'utilisateur");

        group.MapGet("/sessions", async (ClaimsPrincipal principal, UserContext db, CancellationToken ct) =>
        {
            if (principal.GetUserId() is not { } userId)
                return Results.Unauthorized();

            var list = await db.UserSessions
                .AsNoTracking()
                .Where(s => s.UserId == userId)
                .OrderByDescending(s => s.CreatedAt)
                .Take(50)
                .Select(s => new
                {
                    s.Id,
                    clientKind = s.ClientKind.ToString(),
                    s.DeviceLabel,
                    s.CreatedAt,
                    s.LastSeenAt,
                    s.ExpiresAt,
                    s.RevokedAt,
                    s.RevocationReason
                })
                .ToListAsync(ct);

            return Results.Ok(list);
        })
        .RequireAuthorization()
        .WithSummary("Lister les sessions actives et récentes de l'utilisateur");

        group.MapDelete("/sessions/{sessionId:guid}", async (
            Guid sessionId,
            ClaimsPrincipal principal,
            HttpContext http,
            IdentitySessionService<UserContext> sessions,
            CancellationToken ct) =>
        {
            if (principal.GetUserId() is not { } userId)
                return Results.Unauthorized();

            var ipHash = IdentityCrypto.Sha256Hex(http.Connection.RemoteIpAddress?.ToString() ?? "unknown");
            var revoked = await sessions.RevokeSessionAsync(sessionId, userId, "user_revoked", ipHash, ct);
            return revoked ? Results.NoContent() : Results.NotFound();
        })
        .RequireAuthorization()
        .WithSummary("Révoquer une session spécifique");

        group.MapGet("/identities", async (ClaimsPrincipal principal, UserContext db, CancellationToken ct) =>
        {
            var user = await db.CurrentUserAsync(principal);
            if (user is null)
                return Results.Unauthorized();

            var linked = await db.ExternalIdentities
                .AsNoTracking()
                .Where(e => e.UserId == user.Id)
                .OrderBy(e => e.CreatedAt)
                .Select(e => new
                {
                    e.Id,
                    provider = e.Provider.ToString(),
                    e.ProviderUsername,
                    e.EmailAtProvider,
                    e.EmailVerifiedAtProvider,
                    e.CreatedAt
                })
                .ToListAsync(ct);

            return Results.Ok(new
            {
                userId = user.Id,
                hasLocalPassword = !string.IsNullOrEmpty(user.PasswordHash),
                externalIdentities = linked
            });
        })
        .RequireAuthorization()
        .WithSummary("Lister les fournisseurs d'identité liés au compte GPOE26");

        group.MapGet("/{provider}/start", async (
            string provider,
            string redirectUri,
            ClientKind? clientKind,
            HttpContext http,
            IdentityOAuthService<UserContext> oauth,
            CancellationToken ct) =>
        {
            if (!TryParseProvider(provider, out var parsed))
                return ProblemError(http, 400, "provider_unsupported", $"Fournisseur '{provider}' non supporté.");

            try
            {
                var start = await oauth.BeginOAuthAsync(
                    parsed,
                    OAuthFlowKind.Login,
                    redirectUri,
                    clientKind ?? ClientKind.WebBff,
                    initiatingUserId: null,
                    ct);
                return Results.Ok(start);
            }
            catch (IdentityDomainException ex)
            {
                return ProblemError(http, ex.StatusCode, ex.Code, ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return ProblemError(http, 503, "oauth_provider_unconfigured", ex.Message);
            }
        })
        .WithSummary("Démarrer un flux Google OIDC ou GitHub OAuth avec PKCE et state serveur");

        group.MapPost("/{provider}/callback", async (
            string provider,
            V2OAuthCallbackRequest req,
            HttpContext http,
            UserContext db,
            ProfileService profiles,
            WorkspaceService workspaces,
            IdentityOAuthService<UserContext> oauth,
            IdentitySessionService<UserContext> sessions,
            IOutboxWriter outbox,
            CancellationToken ct) =>
        {
            if (!TryParseProvider(provider, out var parsed))
                return ProblemError(http, 400, "provider_unsupported", $"Fournisseur '{provider}' non supporté.");

            try
            {
                var stateRecord = await oauth.ConsumeStateAsync(req.State, parsed, OAuthFlowKind.Login, ct);
                var externalProfile = await oauth.ExchangeCodeAsync(stateRecord, req.Code, ct);
                var ipHash = IdentityCrypto.Sha256Hex(http.Connection.RemoteIpAddress?.ToString() ?? "unknown");

                var existingLink = await oauth.FindExternalIdentityAsync(parsed, externalProfile.ProviderUserId, ct);
                AppUser user;
                var isNewUser = false;

                if (existingLink is not null)
                {
                    user = await db.AppUsers.FirstOrDefaultAsync(u => u.Id == existingLink.UserId, ct)
                        ?? throw new IdentityDomainException("user_not_found", "Compte GPOE26 associé introuvable.", 404);
                    user.LastLoginAt = DateTime.UtcNow;
                }
                else
                {
                    // Jamais de fusion automatique par adresse e-mail : création d'un nouveau compte GPOE26
                    isNewUser = true;
                    var safeEmail = await ResolveNonCollidingEmailAsync(db, externalProfile.Email, ct);
                    var username = await GenerateUniqueUsernameAsync(db, externalProfile.Username ?? parsed.ToString().ToLowerInvariant(), ct);
                    user = new AppUser
                    {
                        Id = Guid.CreateVersion7(),
                        Email = safeEmail,
                        EmailVerified = safeEmail is not null && externalProfile.EmailVerified,
                        EmailVerifiedAt = safeEmail is not null && externalProfile.EmailVerified ? DateTime.UtcNow : null,
                        Username = username,
                        PasswordHash = null,
                        Role = UserRole.Student,
                        LinkCode = await ParentEndpoints.UniqueLinkCodeAsync(db),
                        LastLoginAt = DateTime.UtcNow
                    };
                    db.AppUsers.Add(user);
                    await db.SaveChangesAsync(ct);

                    db.ExternalIdentities.Add(new ExternalIdentity
                    {
                        Id = Guid.CreateVersion7(),
                        UserId = user.Id,
                        Provider = parsed,
                        ProviderUserId = externalProfile.ProviderUserId,
                        ProviderUsername = externalProfile.Username,
                        EmailAtProvider = externalProfile.Email,
                        EmailVerifiedAtProvider = externalProfile.EmailVerified,
                        CreatedAt = DateTimeOffset.UtcNow
                    });
                    sessions.AddAudit(user.Id, "user.registered_oauth", parsed.ToString(), ipHash);
                    await db.SaveChangesAsync(ct);
                }

                var activeWorkspace = await workspaces.EnsurePersonalWorkspaceAsync(user.Id);
                var issued = await sessions.CreateSessionAsync(user.Id, stateRecord.ClientKind, req.DeviceLabel, ipHash, ct);
                var auth = await profiles.AuthAsync(user, activeWorkspace: activeWorkspace);

                outbox.Stage(
                    isNewUser ? ActivityEventTypes.UserRegisteredV1 : ActivityEventTypes.UserLoggedInV1,
                    "User",
                    user.Id.ToString(),
                    new { method = parsed.ToString().ToLowerInvariant(), clientKind = stateRecord.ClientKind.ToString() },
                    userId: user.Id,
                    workspaceId: activeWorkspace.Id);
                await db.SaveChangesAsync(ct);

                return Results.Ok(new V2AuthTokenResponse(
                    AccessToken: auth.Token,
                    AccessTokenExpiresAt: auth.ExpiresAt,
                    RefreshToken: issued.RefreshToken,
                    RefreshTokenExpiresAt: issued.RefreshExpiresAt,
                    SessionId: issued.SessionId,
                    User: auth.Profile));
            }
            catch (IdentityDomainException ex)
            {
                return ProblemError(http, ex.StatusCode, ex.Code, ex.Message);
            }
        })
        .WithSummary("Finaliser la connexion OAuth Google/GitHub et émettre une session V2");

        group.MapPost("/{provider}/link/start", async (
            string provider,
            V2OAuthLinkStartRequest req,
            ClaimsPrincipal principal,
            HttpContext http,
            IdentityOAuthService<UserContext> oauth,
            CancellationToken ct) =>
        {
            if (principal.GetUserId() is not { } userId)
                return Results.Unauthorized();
            if (!TryParseProvider(provider, out var parsed))
                return ProblemError(http, 400, "provider_unsupported", $"Fournisseur '{provider}' non supporté.");

            try
            {
                var start = await oauth.BeginOAuthAsync(
                    parsed, OAuthFlowKind.Link, req.RedirectUri, req.ClientKind, userId, ct);
                return Results.Ok(start);
            }
            catch (IdentityDomainException ex)
            {
                return ProblemError(http, ex.StatusCode, ex.Code, ex.Message);
            }
        })
        .RequireAuthorization()
        .WithSummary("Démarrer la liaison d'un fournisseur externe au compte connecté");

        group.MapPost("/{provider}/link/callback", async (
            string provider,
            V2OAuthCallbackRequest req,
            ClaimsPrincipal principal,
            HttpContext http,
            IdentityOAuthService<UserContext> oauth,
            CancellationToken ct) =>
        {
            if (principal.GetUserId() is not { } userId)
                return Results.Unauthorized();
            if (!TryParseProvider(provider, out var parsed))
                return ProblemError(http, 400, "provider_unsupported", $"Fournisseur '{provider}' non supporté.");

            var signedInAt = Jwtservice.SignedInAt(principal);
            if (signedInAt is null)
                return ProblemError(http, 403, "recent_auth_required", "Claim auth_time absent : reconnexion requise.");

            try
            {
                var stateRecord = await oauth.ConsumeStateAsync(req.State, parsed, OAuthFlowKind.Link, ct);
                if (stateRecord.InitiatingUserId != userId)
                    return ProblemError(http, 403, "oauth_state_user_mismatch", "L'état OAuth n'appartient pas au compte courant.");

                var profile = await oauth.ExchangeCodeAsync(stateRecord, req.Code, ct);
                var ipHash = IdentityCrypto.Sha256Hex(http.Connection.RemoteIpAddress?.ToString() ?? "unknown");
                var linked = await oauth.LinkIdentityAsync(userId, new DateTimeOffset(signedInAt.Value, TimeSpan.Zero), profile, ipHash, ct);

                return Results.Ok(new
                {
                    linked.Id,
                    provider = linked.Provider.ToString(),
                    linked.ProviderUsername,
                    linked.CreatedAt
                });
            }
            catch (IdentityDomainException ex)
            {
                return ProblemError(http, ex.StatusCode, ex.Code, ex.Message);
            }
        })
        .RequireAuthorization()
        .WithSummary("Confirmer la liaison d'un fournisseur externe (session récente < 5 min obligatoire)");

        group.MapDelete("/identities/{provider}", async (
            string provider,
            ClaimsPrincipal principal,
            HttpContext http,
            UserContext db,
            IdentityOAuthService<UserContext> oauth,
            CancellationToken ct) =>
        {
            var user = await db.CurrentUserAsync(principal);
            if (user is null)
                return Results.Unauthorized();
            if (!TryParseProvider(provider, out var parsed))
                return ProblemError(http, 400, "provider_unsupported", $"Fournisseur '{provider}' non supporté.");

            try
            {
                var ipHash = IdentityCrypto.Sha256Hex(http.Connection.RemoteIpAddress?.ToString() ?? "unknown");
                await oauth.UnlinkIdentityAsync(user.Id, parsed, !string.IsNullOrEmpty(user.PasswordHash), ipHash, ct);
                return Results.NoContent();
            }
            catch (IdentityDomainException ex)
            {
                return ProblemError(http, ex.StatusCode, ex.Code, ex.Message);
            }
        })
        .RequireAuthorization()
        .WithSummary("Dissocier un fournisseur externe (refusé si dernier moyen de connexion)");

        group.MapGet("/me", async (ClaimsPrincipal principal, UserContext db, ProfileService profiles, CancellationToken ct) =>
        {
            var user = await db.CurrentUserAsync(principal);
            if (user is null)
                return Results.NotFound();

            var profile = await profiles.ProfileAsync(user);
            var providers = await db.ExternalIdentities
                .AsNoTracking()
                .Where(e => e.UserId == user.Id)
                .Select(e => e.Provider.ToString())
                .ToListAsync(ct);

            return Results.Ok(new
            {
                profile,
                hasLocalPassword = !string.IsNullOrEmpty(user.PasswordHash),
                linkedProviders = providers
            });
        })
        .RequireAuthorization()
        .WithSummary("Profil complet V2 et fournisseurs liés");
    }

    private static bool TryParseProvider(string raw, out ExternalIdentityProvider provider) =>
        Enum.TryParse(raw, ignoreCase: true, out provider);

    private static async Task<string?> ResolveNonCollidingEmailAsync(UserContext db, string? email, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(email))
            return null;

        var normalized = email.Trim().ToLowerInvariant();
        var exists = await db.AppUsers.AsNoTracking().AnyAsync(u => u.Email == normalized, ct);
        // Si un compte local porte déjà cet e-mail, on ne fusionne PAS et on laisse Email=null sur le nouveau compte OAuth
        return exists ? null : normalized;
    }

    private static async Task<string> GenerateUniqueUsernameAsync(UserContext db, string seed, CancellationToken ct)
    {
        var clean = new string(seed.Where(c => char.IsLetterOrDigit(c) || c is '_' or '-').ToArray());
        if (string.IsNullOrWhiteSpace(clean))
            clean = "user";
        if (clean.Length > 40)
            clean = clean[..40];

        var candidate = clean;
        for (var i = 0; i < 10; i++)
        {
            if (!await db.AppUsers.AsNoTracking().AnyAsync(u => u.Username == candidate, ct))
                return candidate;
            candidate = $"{clean}_{Random.Shared.Next(1000, 9999)}";
        }

        return $"{clean}_{Guid.CreateVersion7():N}"[..Math.Min(60, clean.Length + 10)];
    }

    private static IResult ProblemError(HttpContext http, int statusCode, string code, string detail) =>
        Results.Problem(
            title: code,
            detail: detail,
            statusCode: statusCode,
            extensions: new Dictionary<string, object?>
            {
                ["code"] = code,
                ["traceId"] = System.Diagnostics.Activity.Current?.TraceId.ToString() ?? http.TraceIdentifier
            });
}

public sealed record V2LoginRequest(
    [Required] string Identifier,
    [Required] string Password,
    ClientKind ClientKind = ClientKind.Api,
    string? DeviceLabel = null);

public sealed record V2RefreshRequest([Required] string RefreshToken, Guid? WorkspaceId = null);
public sealed record V2LogoutRequest(Guid? SessionId = null, bool AllSessions = false);
public sealed record V2OAuthCallbackRequest([Required] string State, [Required] string Code, string? DeviceLabel = null);
public sealed record V2OAuthLinkStartRequest([Required] string RedirectUri, ClientKind ClientKind = ClientKind.WebBff);

public sealed record V2AuthTokenResponse(
    string AccessToken,
    DateTime AccessTokenExpiresAt,
    string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAt,
    Guid SessionId,
    UserProfileDto User);
