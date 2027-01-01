using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GPOE26.Identity;

public sealed record IssuedSessionTokens(
    Guid SessionId,
    string RefreshToken,
    DateTimeOffset SessionExpiresAt,
    DateTimeOffset RefreshExpiresAt);

public enum RefreshRotationStatus
{
    Succeeded,
    InvalidOrExpired,
    ReuseDetectedSessionRevoked
}

public sealed record RefreshRotationResult(
    RefreshRotationStatus Status,
    Guid? UserId = null,
    Guid? SessionId = null,
    string? NewRefreshToken = null,
    DateTimeOffset? RefreshExpiresAt = null);

public sealed class IdentitySessionService<TDbContext>(
    TDbContext db,
    IOptions<IdentityV2Options> options,
    TimeProvider timeProvider)
    where TDbContext : IIdentityDbContext
{
    public async Task<IssuedSessionTokens> CreateSessionAsync(
        Guid userId,
        ClientKind clientKind,
        string? deviceLabel = null,
        string? ipHash = null,
        CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();
        var ttl = TimeSpan.FromDays(options.Value.RefreshTokenDays);

        var session = new UserSession
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            ClientKind = clientKind,
            DeviceLabel = Truncate(deviceLabel, 160),
            CreatedAt = now,
            LastSeenAt = now,
            ExpiresAt = now.Add(ttl)
        };

        var rawRefreshToken = IdentityCrypto.GenerateOpaqueToken(32);
        var refreshRecord = new RefreshTokenRecord
        {
            Id = Guid.CreateVersion7(),
            SessionId = session.Id,
            UserId = userId,
            TokenHash = IdentityCrypto.Sha256Hex(rawRefreshToken),
            CreatedAt = now,
            ExpiresAt = now.Add(ttl)
        };

        db.UserSessions.Add(session);
        db.RefreshTokens.Add(refreshRecord);
        AddAudit(userId, "session.created", provider: null, ipHash: ipHash, metadata: new { clientKind = clientKind.ToString(), sessionId = session.Id });
        await db.SaveChangesAsync(ct);

        return new IssuedSessionTokens(session.Id, rawRefreshToken, session.ExpiresAt, refreshRecord.ExpiresAt);
    }

    public async Task<RefreshRotationResult> RotateRefreshTokenAsync(
        string rawRefreshToken,
        string? ipHash = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawRefreshToken))
            return new RefreshRotationResult(RefreshRotationStatus.InvalidOrExpired);

        var now = timeProvider.GetUtcNow();
        var hash = IdentityCrypto.Sha256Hex(rawRefreshToken.Trim());

        var existing = await db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == hash, ct);
        if (existing is null)
            return new RefreshRotationResult(RefreshRotationStatus.InvalidOrExpired);

        var session = await db.UserSessions.FirstOrDefaultAsync(s => s.Id == existing.SessionId, ct);
        if (session is null)
            return new RefreshRotationResult(RefreshRotationStatus.InvalidOrExpired);

        // Détection de réutilisation d'un refresh token déjà tourné ou révoqué : révocation immédiate de toute la session
        if (existing.RotatedAt is not null || existing.RevokedAt is not null)
        {
            await RevokeSessionInternalAsync(session, "refresh_token_reuse_detected", now, ipHash, ct);
            return new RefreshRotationResult(RefreshRotationStatus.ReuseDetectedSessionRevoked, existing.UserId, session.Id);
        }

        if (!session.IsActiveAt(now) || existing.ExpiresAt <= now)
            return new RefreshRotationResult(RefreshRotationStatus.InvalidOrExpired);

        var newRawToken = IdentityCrypto.GenerateOpaqueToken(32);
        var replacement = new RefreshTokenRecord
        {
            Id = Guid.CreateVersion7(),
            SessionId = session.Id,
            UserId = session.UserId,
            TokenHash = IdentityCrypto.Sha256Hex(newRawToken),
            CreatedAt = now,
            ExpiresAt = now.AddDays(options.Value.RefreshTokenDays)
        };

        existing.RotatedAt = now;
        existing.ReplacedByTokenId = replacement.Id;
        session.LastSeenAt = now;
        db.RefreshTokens.Add(replacement);
        AddAudit(session.UserId, "session.refreshed", provider: null, ipHash: ipHash, metadata: new { sessionId = session.Id });
        await db.SaveChangesAsync(ct);

        return new RefreshRotationResult(
            RefreshRotationStatus.Succeeded,
            session.UserId,
            session.Id,
            newRawToken,
            replacement.ExpiresAt);
    }

    public async Task<bool> RevokeSessionAsync(
        Guid sessionId,
        Guid userId,
        string reason,
        string? ipHash = null,
        CancellationToken ct = default)
    {
        var session = await db.UserSessions.FirstOrDefaultAsync(s => s.Id == sessionId && s.UserId == userId, ct);
        if (session is null)
            return false;

        await RevokeSessionInternalAsync(session, reason, timeProvider.GetUtcNow(), ipHash, ct);
        return true;
    }

    public async Task<int> RevokeAllUserSessionsAsync(
        Guid userId,
        string reason,
        string? ipHash = null,
        CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();
        var activeSessions = await db.UserSessions
            .Where(s => s.UserId == userId && s.RevokedAt == null)
            .ToListAsync(ct);

        if (activeSessions.Count == 0)
            return 0;

        var sessionIds = activeSessions.Select(s => s.Id).ToHashSet();
        var activeTokens = await db.RefreshTokens
            .Where(t => sessionIds.Contains(t.SessionId) && t.RevokedAt == null)
            .ToListAsync(ct);

        foreach (var s in activeSessions)
        {
            s.RevokedAt = now;
            s.RevocationReason = reason;
        }
        foreach (var t in activeTokens)
        {
            t.RevokedAt = now;
        }

        AddAudit(userId, "sessions.revoked_all", provider: null, ipHash: ipHash, metadata: new { count = activeSessions.Count, reason });
        await db.SaveChangesAsync(ct);
        return activeSessions.Count;
    }

    public async Task<bool> IsLockedOutAsync(string normalizedIdentifier, CancellationToken ct = default)
    {
        var identifierHash = IdentityCrypto.Sha256Hex(normalizedIdentifier);
        var windowStart = timeProvider.GetUtcNow().AddMinutes(-options.Value.LockoutMinutes);

        var recentFailures = await db.LoginAttempts
            .AsNoTracking()
            .CountAsync(a =>
                a.IdentifierHash == identifierHash &&
                a.Outcome == "failed" &&
                a.OccurredAt >= windowStart, ct);

        return recentFailures >= options.Value.MaxFailedAttempts;
    }

    public async Task RecordLoginAttemptAsync(
        string normalizedIdentifier,
        string remoteIp,
        string provider,
        string outcome,
        CancellationToken ct = default)
    {
        db.LoginAttempts.Add(new LoginAttemptRecord
        {
            Id = Guid.CreateVersion7(),
            IdentifierHash = IdentityCrypto.Sha256Hex(normalizedIdentifier),
            IpHash = IdentityCrypto.Sha256Hex(string.IsNullOrWhiteSpace(remoteIp) ? "unknown" : remoteIp),
            Provider = provider,
            Outcome = outcome,
            OccurredAt = timeProvider.GetUtcNow()
        });
        await db.SaveChangesAsync(ct);
    }

    public void AddAudit(Guid? userId, string action, string? provider, string? ipHash, object? metadata = null)
    {
        db.IdentityAuditLog.Add(new IdentityAuditEntry
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            Action = action,
            Provider = provider,
            IpHash = ipHash,
            TraceId = Activity.Current?.TraceId.ToString(),
            MetadataJson = metadata is null ? "{}" : JsonSerializer.Serialize(metadata),
            OccurredAt = timeProvider.GetUtcNow()
        });
    }

    private async Task RevokeSessionInternalAsync(
        UserSession session,
        string reason,
        DateTimeOffset now,
        string? ipHash,
        CancellationToken ct)
    {
        session.RevokedAt = now;
        session.RevocationReason = reason;

        var tokens = await db.RefreshTokens
            .Where(t => t.SessionId == session.Id && t.RevokedAt == null)
            .ToListAsync(ct);

        foreach (var token in tokens)
            token.RevokedAt = now;

        AddAudit(session.UserId, "session.revoked", provider: null, ipHash: ipHash, metadata: new { sessionId = session.Id, reason });
        await db.SaveChangesAsync(ct);
    }

    private static string? Truncate(string? value, int maxLen) =>
        string.IsNullOrWhiteSpace(value) ? null : (value.Length <= maxLen ? value.Trim() : value.Trim()[..maxLen]);
}
