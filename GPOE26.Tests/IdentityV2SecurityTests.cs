using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using GPOE26.ActivityEvents;
using GPOE26.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GPOE26.Tests;

public sealed class IdentityV2SecurityTests
{
    private sealed class TestIdentityDbContext(DbContextOptions<TestIdentityDbContext> options)
        : DbContext(options), IIdentityDbContext, IActivityOutboxDbContext
    {
        public DbSet<ExternalIdentity> ExternalIdentities => Set<ExternalIdentity>();
        public DbSet<UserSession> UserSessions => Set<UserSession>();
        public DbSet<RefreshTokenRecord> RefreshTokens => Set<RefreshTokenRecord>();
        public DbSet<OAuthStateRecord> OAuthStates => Set<OAuthStateRecord>();
        public DbSet<LoginAttemptRecord> LoginAttempts => Set<LoginAttemptRecord>();
        public DbSet<IdentityAuditEntry> IdentityAuditLog => Set<IdentityAuditEntry>();
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
        public DbSet<ProcessedActivityEvent> ProcessedActivityEvents => Set<ProcessedActivityEvent>();
        public DbSet<ActivityEventRecord> ActivityEvents => Set<ActivityEventRecord>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureActivityOutbox();
            modelBuilder.ConfigureIdentityV2();
        }
    }

    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class FakeProviderClient(ExternalIdentityProvider provider, OAuthExternalProfile profile) : IOAuthProviderClient
    {
        public ExternalIdentityProvider Provider => provider;

        public string BuildAuthorizationUrl(OAuthStateRecord stateRecord, string codeChallenge) =>
            $"https://auth.example.test/{provider.ToString().ToLowerInvariant()}?state={stateRecord.State}&code_challenge={codeChallenge}&nonce={stateRecord.Nonce}";

        public Task<OAuthExternalProfile> ExchangeCodeAsync(string code, OAuthStateRecord stateRecord, CancellationToken ct) =>
            Task.FromResult(profile);
    }

    private static (TestIdentityDbContext Db, FakeClock Clock, IdentitySessionService<TestIdentityDbContext> Sessions, IdentityOAuthService<TestIdentityDbContext> OAuth)
        CreateHarness(OAuthExternalProfile? googleProfile = null, OAuthExternalProfile? githubProfile = null)
    {
        var dbOpts = new DbContextOptionsBuilder<TestIdentityDbContext>()
            .UseInMemoryDatabase($"identity-v2-{Guid.NewGuid():N}")
            .Options;
        var db = new TestIdentityDbContext(dbOpts);
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 31, 18, 0, 0, TimeSpan.Zero));
        var idOpts = Options.Create(new IdentityV2Options());
        var outboxOpts = Options.Create(new OutboxOptions { Enabled = true, ProducerName = "user-service" });

        var sessions = new IdentitySessionService<TestIdentityDbContext>(db, idOpts, clock);
        var outbox = new EfOutboxWriter<TestIdentityDbContext>(db, outboxOpts, clock);
        var clients = new IOAuthProviderClient[]
        {
            new FakeProviderClient(ExternalIdentityProvider.Google,
                googleProfile ?? new OAuthExternalProfile(ExternalIdentityProvider.Google, "g-sub-1", "alice", "alice@example.test", true)),
            new FakeProviderClient(ExternalIdentityProvider.GitHub,
                githubProfile ?? new OAuthExternalProfile(ExternalIdentityProvider.GitHub, "gh-42", "alice-gh", "alice@example.test", true))
        };
        var oauth = new IdentityOAuthService<TestIdentityDbContext>(db, clients, sessions, outbox, idOpts, clock);

        return (db, clock, sessions, oauth);
    }

    [Fact]
    public async Task RefreshTokenRotationDetectsReuseAndRevokesEntireSession()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, _, sessions, _) = CreateHarness();
        await using var _ = db;

        var userId = Guid.CreateVersion7();
        var issued = await sessions.CreateSessionAsync(userId, ClientKind.DesktopWinUi, "WinUI Laptop", "iphash", ct);

        // Première rotation valide
        var rotated = await sessions.RotateRefreshTokenAsync(issued.RefreshToken, "iphash", ct);
        Assert.Equal(RefreshRotationStatus.Succeeded, rotated.Status);
        Assert.NotNull(rotated.NewRefreshToken);
        Assert.NotEqual(issued.RefreshToken, rotated.NewRefreshToken);

        // Rejeu de l'ancien token -> détection de réutilisation et révocation de toute la session
        var replay = await sessions.RotateRefreshTokenAsync(issued.RefreshToken, "iphash", ct);
        Assert.Equal(RefreshRotationStatus.ReuseDetectedSessionRevoked, replay.Status);

        // Même le token de remplacement est maintenant révoqué
        var afterRevoke = await sessions.RotateRefreshTokenAsync(rotated.NewRefreshToken!, "iphash", ct);
        Assert.Equal(RefreshRotationStatus.ReuseDetectedSessionRevoked, afterRevoke.Status);

        var session = await db.UserSessions.SingleAsync(s => s.Id == issued.SessionId, ct);
        Assert.NotNull(session.RevokedAt);
        Assert.Equal("refresh_token_reuse_detected", session.RevocationReason);
    }

    [Fact]
    public async Task OAuthStateIsSingleUseAndRejectsReplayAndExpiration()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, clock, _, oauth) = CreateHarness();
        await using var _ = db;

        var start = await oauth.BeginOAuthAsync(
            ExternalIdentityProvider.Google,
            OAuthFlowKind.Login,
            "https://localhost/bff/callback",
            ClientKind.WebBff,
            ct: ct);

        Assert.Contains("code_challenge=", start.AuthorizationUrl);
        Assert.Contains("nonce=", start.AuthorizationUrl);

        // Première consommation : succès
        var consumed = await oauth.ConsumeStateAsync(start.State, ExternalIdentityProvider.Google, OAuthFlowKind.Login, ct);
        Assert.NotNull(consumed.ConsumedAt);

        // Rejeu du même state : refusé
        var replayEx = await Assert.ThrowsAsync<IdentityDomainException>(() =>
            oauth.ConsumeStateAsync(start.State, ExternalIdentityProvider.Google, OAuthFlowKind.Login, ct));
        Assert.Equal("oauth_state_replayed", replayEx.Code);

        // State expiré : refusé
        var expiring = await oauth.BeginOAuthAsync(
            ExternalIdentityProvider.GitHub,
            OAuthFlowKind.Login,
            "gpoe26://auth/callback",
            ClientKind.DesktopWinUi,
            ct: ct);
        clock.Advance(TimeSpan.FromMinutes(11));

        var expiredEx = await Assert.ThrowsAsync<IdentityDomainException>(() =>
            oauth.ConsumeStateAsync(expiring.State, ExternalIdentityProvider.GitHub, OAuthFlowKind.Login, ct));
        Assert.Equal("oauth_state_expired", expiredEx.Code);
    }

    [Fact]
    public async Task UnlistedRedirectUriIsRejected()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, _, _, oauth) = CreateHarness();
        await using var _ = db;

        var ex = await Assert.ThrowsAsync<IdentityDomainException>(() =>
            oauth.BeginOAuthAsync(
                ExternalIdentityProvider.Google,
                OAuthFlowKind.Login,
                "https://evil.attacker.example/steal",
                ClientKind.WebBff,
                ct: ct));

        Assert.Equal("invalid_redirect_uri", ex.Code);
    }

    [Fact]
    public async Task LinkingRequiresRecentAuthAndBlocksCrossAccountHijacking()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, clock, _, oauth) = CreateHarness();
        await using var _ = db;

        var userA = Guid.CreateVersion7();
        var userB = Guid.CreateVersion7();
        var profile = new OAuthExternalProfile(ExternalIdentityProvider.GitHub, "gh-999", "dev", "dev@example.test", true);

        // Authentification trop ancienne (> 5 min) -> refusée
        var staleAuthEx = await Assert.ThrowsAsync<IdentityDomainException>(() =>
            oauth.LinkIdentityAsync(userA, clock.GetUtcNow().AddMinutes(-6), profile, "ip", ct));
        Assert.Equal("recent_auth_required", staleAuthEx.Code);

        // Liaison légitime pour userA -> succès + Outbox user.identity_linked.v1
        var linked = await oauth.LinkIdentityAsync(userA, clock.GetUtcNow().AddMinutes(-1), profile, "ip", ct);
        Assert.Equal(userA, linked.UserId);
        Assert.Contains(await db.OutboxMessages.ToListAsync(ct), m => m.EventType == ActivityEventTypes.UserIdentityLinkedV1);

        // Tentative de liaison de la même identité sur userB -> conflit 409 + audit
        var conflictEx = await Assert.ThrowsAsync<IdentityDomainException>(() =>
            oauth.LinkIdentityAsync(userB, clock.GetUtcNow(), profile, "ip", ct));
        Assert.Equal("identity_already_linked", conflictEx.Code);
        Assert.Equal(409, conflictEx.StatusCode);
    }

    [Fact]
    public async Task CannotUnlinkLastSignInMethod()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, clock, _, oauth) = CreateHarness();
        await using var _ = db;

        var userId = Guid.CreateVersion7();
        var google = new OAuthExternalProfile(ExternalIdentityProvider.Google, "g-only", "solo", "solo@example.test", true);
        var github = new OAuthExternalProfile(ExternalIdentityProvider.GitHub, "gh-second", "solo-gh", null, false);

        await oauth.LinkIdentityAsync(userId, clock.GetUtcNow(), google, "ip", ct);

        // Sans mot de passe local et avec un seul fournisseur -> refusé
        var ex = await Assert.ThrowsAsync<IdentityDomainException>(() =>
            oauth.UnlinkIdentityAsync(userId, ExternalIdentityProvider.Google, hasLocalPassword: false, "ip", ct));
        Assert.Equal("last_login_method", ex.Code);

        // Une fois GitHub lié, dissocier Google devient autorisé
        await oauth.LinkIdentityAsync(userId, clock.GetUtcNow(), github, "ip", ct);
        await oauth.UnlinkIdentityAsync(userId, ExternalIdentityProvider.Google, hasLocalPassword: false, "ip", ct);

        var remaining = await db.ExternalIdentities.Where(e => e.UserId == userId).ToListAsync(ct);
        Assert.Single(remaining);
        Assert.Equal(ExternalIdentityProvider.GitHub, remaining[0].Provider);
    }

    [Fact]
    public async Task ProgressiveLockoutTriggersAfterMaxFailedAttempts()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, clock, sessions, _) = CreateHarness();
        await using var _ = db;

        for (var i = 0; i < 4; i++)
        {
            await sessions.RecordLoginAttemptAsync("alice@example.test", "192.0.2.1", "local", "failed", ct);
            Assert.False(await sessions.IsLockedOutAsync("alice@example.test", ct));
        }

        await sessions.RecordLoginAttemptAsync("alice@example.test", "192.0.2.1", "local", "failed", ct);
        Assert.True(await sessions.IsLockedOutAsync("alice@example.test", ct));

        // Après la fenêtre de verrouillage (15 min) : déverrouillé
        clock.Advance(TimeSpan.FromMinutes(16));
        Assert.False(await sessions.IsLockedOutAsync("alice@example.test", ct));
    }

    [Fact]
    public void GoogleIdTokenValidationEnforcesIssuerAudienceExpirationAndNonce()
    {
        var cfg = new OAuthProviderOptions
        {
            Enabled = true,
            ClientId = "gpoe26-client-id",
            Issuer = "https://accounts.google.com"
        };
        var now = new DateTimeOffset(2026, 12, 31, 18, 0, 0, TimeSpan.Zero);

        string MakeToken(string iss, string aud, string nonce, DateTime exp)
        {
            var token = new JwtSecurityToken(
                issuer: iss,
                audience: aud,
                claims:
                [
                    new Claim("sub", "google-user-123"),
                    new Claim("email", "user@example.test"),
                    new Claim("email_verified", "true"),
                    new Claim("nonce", nonce)
                ],
                expires: exp);
            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        var valid = GoogleOidcProviderClient.ParseAndValidateIdToken(
            MakeToken("https://accounts.google.com", "gpoe26-client-id", "nonce-ok", now.UtcDateTime.AddMinutes(10)),
            cfg, "nonce-ok", now);
        Assert.Equal("google-user-123", valid.ProviderUserId);
        Assert.True(valid.EmailVerified);

        Assert.Throws<InvalidOperationException>(() =>
            GoogleOidcProviderClient.ParseAndValidateIdToken(
                MakeToken("https://accounts.google.com", "gpoe26-client-id", "wrong-nonce", now.UtcDateTime.AddMinutes(10)),
                cfg, "nonce-ok", now));

        Assert.Throws<InvalidOperationException>(() =>
            GoogleOidcProviderClient.ParseAndValidateIdToken(
                MakeToken("https://evil.example", "gpoe26-client-id", "nonce-ok", now.UtcDateTime.AddMinutes(10)),
                cfg, "nonce-ok", now));

        Assert.Throws<InvalidOperationException>(() =>
            GoogleOidcProviderClient.ParseAndValidateIdToken(
                MakeToken("https://accounts.google.com", "other-client", "nonce-ok", now.UtcDateTime.AddMinutes(10)),
                cfg, "nonce-ok", now));
    }
}
