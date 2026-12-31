namespace GPOE26.Identity;

public enum ExternalIdentityProvider
{
    Google,
    GitHub
}

public enum ClientKind
{
    WebBff,
    DesktopWinUi,
    Mobile,
    Api
}

public enum OAuthFlowKind
{
    Login,
    Link
}

public sealed class ExternalIdentity
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid UserId { get; set; }
    public ExternalIdentityProvider Provider { get; set; }
    public required string ProviderUserId { get; set; }
    public string? ProviderUsername { get; set; }
    public string? EmailAtProvider { get; set; }
    public bool EmailVerifiedAtProvider { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class UserSession
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid UserId { get; set; }
    public ClientKind ClientKind { get; set; } = ClientKind.Api;
    public string? DeviceLabel { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevocationReason { get; set; }

    public bool IsActiveAt(DateTimeOffset now) => RevokedAt is null && ExpiresAt > now;
}

public sealed class RefreshTokenRecord
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid SessionId { get; set; }
    public Guid UserId { get; set; }
    public required string TokenHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RotatedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? ReplacedByTokenId { get; set; }
}

public sealed class OAuthStateRecord
{
    public required string State { get; set; }
    public ExternalIdentityProvider Provider { get; set; }
    public OAuthFlowKind FlowKind { get; set; }
    public required string CodeVerifier { get; set; }
    public string? Nonce { get; set; }
    public required string RedirectUri { get; set; }
    public Guid? InitiatingUserId { get; set; }
    public ClientKind ClientKind { get; set; } = ClientKind.WebBff;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
}

public sealed class LoginAttemptRecord
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string IdentifierHash { get; set; }
    public required string IpHash { get; set; }
    public required string Provider { get; set; }
    public required string Outcome { get; set; }
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class IdentityAuditEntry
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid? UserId { get; set; }
    public required string Action { get; set; }
    public string? Provider { get; set; }
    public string? IpHash { get; set; }
    public string? TraceId { get; set; }
    public string MetadataJson { get; set; } = "{}";
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;
}
