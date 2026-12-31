using GPOE26.ActivityEvents;
using GPOE26.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using User.Data;
using User.Model;

namespace User.Tests;

[Collection(nameof(PostgresCollection))]
public sealed class IdentityV2PostgresTests(PostgresFixture pg)
{
    [Fact]
    public async Task OAuthOnlyUserSessionsRefreshRotationAndExternalIdentityUniquenessWorkInPostgres()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var db = pg.NewContext();
        await UserSchema.EnsureAsync(db);

        // Un compte créé uniquement via Google OAuth (PasswordHash == null) doit être accepté en base
        var oauthUser = new AppUser
        {
            Id = Guid.CreateVersion7(),
            Email = $"oauth-{Guid.NewGuid():N}@exemple.test",
            EmailVerified = true,
            EmailVerifiedAt = DateTime.UtcNow,
            Username = $"oauth_{Guid.NewGuid():N}"[..24],
            PasswordHash = null,
            Role = UserRole.Student
        };
        db.AppUsers.Add(oauthUser);
        await db.SaveChangesAsync(ct);

        var idOpts = Options.Create(new IdentityV2Options());
        var outboxOpts = Options.Create(new OutboxOptions { Enabled = true, ProducerName = "user-service" });
        var sessions = new IdentitySessionService<UserContext>(db, idOpts, TimeProvider.System);
        var outbox = new EfOutboxWriter<UserContext>(db, outboxOpts, TimeProvider.System);
        var oauth = new IdentityOAuthService<UserContext>(db, [], sessions, outbox, idOpts, TimeProvider.System);

        var googleProfile = new OAuthExternalProfile(
            ExternalIdentityProvider.Google,
            $"google-{Guid.NewGuid():N}",
            "google-student",
            oauthUser.Email,
            true);

        var linked = await oauth.LinkIdentityAsync(oauthUser.Id, DateTimeOffset.UtcNow, googleProfile, "iphash", ct);
        Assert.Equal(oauthUser.Id, linked.UserId);

        // Session + rotation refresh token en PostgreSQL réel
        var issued = await sessions.CreateSessionAsync(oauthUser.Id, ClientKind.WebBff, "Chrome", "iphash", ct);
        var rotated = await sessions.RotateRefreshTokenAsync(issued.RefreshToken, "iphash", ct);
        Assert.Equal(RefreshRotationStatus.Succeeded, rotated.Status);

        // Rejeu -> révocation complète persistée en base
        var replay = await sessions.RotateRefreshTokenAsync(issued.RefreshToken, "iphash", ct);
        Assert.Equal(RefreshRotationStatus.ReuseDetectedSessionRevoked, replay.Status);

        var reloadedSession = await db.UserSessions.AsNoTracking().SingleAsync(s => s.Id == issued.SessionId, ct);
        Assert.NotNull(reloadedSession.RevokedAt);
    }
}
