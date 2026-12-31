using Microsoft.EntityFrameworkCore;

namespace GPOE26.Identity;

public interface IIdentityDbContext
{
    DbSet<ExternalIdentity> ExternalIdentities { get; }
    DbSet<UserSession> UserSessions { get; }
    DbSet<RefreshTokenRecord> RefreshTokens { get; }
    DbSet<OAuthStateRecord> OAuthStates { get; }
    DbSet<LoginAttemptRecord> LoginAttempts { get; }
    DbSet<IdentityAuditEntry> IdentityAuditLog { get; }
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}

public static class IdentityModelBuilderExtensions
{
    public static ModelBuilder ConfigureIdentityV2(this ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ExternalIdentity>(entity =>
        {
            entity.ToTable("ExternalIdentities", IdentitySchemaSql.SchemaName);
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Provider).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(e => e.ProviderUserId).HasMaxLength(256).IsRequired();
            entity.Property(e => e.ProviderUsername).HasMaxLength(128);
            entity.Property(e => e.EmailAtProvider).HasMaxLength(256);
            entity.HasIndex(e => new { e.Provider, e.ProviderUserId }).IsUnique();
            entity.HasIndex(e => e.UserId);
        });

        modelBuilder.Entity<UserSession>(entity =>
        {
            entity.ToTable("UserSessions", IdentitySchemaSql.SchemaName);
            entity.HasKey(e => e.Id);
            entity.Property(e => e.ClientKind).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(e => e.DeviceLabel).HasMaxLength(160);
            entity.Property(e => e.RevocationReason).HasMaxLength(128);
            entity.HasIndex(e => new { e.UserId, e.RevokedAt });
            entity.HasIndex(e => e.ExpiresAt);
        });

        modelBuilder.Entity<RefreshTokenRecord>(entity =>
        {
            entity.ToTable("RefreshTokens", IdentitySchemaSql.SchemaName);
            entity.HasKey(e => e.Id);
            entity.Property(e => e.TokenHash).HasMaxLength(64).IsRequired();
            entity.HasIndex(e => e.TokenHash).IsUnique();
            entity.HasIndex(e => e.SessionId);
            entity.HasIndex(e => e.UserId);
        });

        modelBuilder.Entity<OAuthStateRecord>(entity =>
        {
            entity.ToTable("OAuthStates", IdentitySchemaSql.SchemaName);
            entity.HasKey(e => e.State);
            entity.Property(e => e.State).HasMaxLength(128).IsRequired();
            entity.Property(e => e.Provider).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(e => e.FlowKind).HasConversion<string>().HasMaxLength(16).IsRequired();
            entity.Property(e => e.ClientKind).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(e => e.CodeVerifier).HasMaxLength(256).IsRequired();
            entity.Property(e => e.Nonce).HasMaxLength(128);
            entity.Property(e => e.RedirectUri).HasMaxLength(512).IsRequired();
            entity.HasIndex(e => e.ExpiresAt);
        });

        modelBuilder.Entity<LoginAttemptRecord>(entity =>
        {
            entity.ToTable("LoginAttempts", IdentitySchemaSql.SchemaName);
            entity.HasKey(e => e.Id);
            entity.Property(e => e.IdentifierHash).HasMaxLength(64).IsRequired();
            entity.Property(e => e.IpHash).HasMaxLength(64).IsRequired();
            entity.Property(e => e.Provider).HasMaxLength(32).IsRequired();
            entity.Property(e => e.Outcome).HasMaxLength(32).IsRequired();
            entity.HasIndex(e => new { e.IdentifierHash, e.OccurredAt });
            entity.HasIndex(e => e.OccurredAt);
        });

        modelBuilder.Entity<IdentityAuditEntry>(entity =>
        {
            entity.ToTable("IdentityAuditLog", IdentitySchemaSql.SchemaName);
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Action).HasMaxLength(64).IsRequired();
            entity.Property(e => e.Provider).HasMaxLength(32);
            entity.Property(e => e.IpHash).HasMaxLength(64);
            entity.Property(e => e.TraceId).HasMaxLength(64);
            entity.Property(e => e.MetadataJson).HasColumnType("jsonb").IsRequired();
            entity.HasIndex(e => new { e.UserId, e.OccurredAt });
            entity.HasIndex(e => e.OccurredAt);
        });

        return modelBuilder;
    }
}

public static class IdentitySchemaSql
{
    public const string SchemaName = "identity";

    public static IReadOnlyList<string> EnsurePostgresStatements { get; } =
    [
        """CREATE SCHEMA IF NOT EXISTS "identity" """,
        """
        CREATE TABLE IF NOT EXISTS "identity"."ExternalIdentities" (
            "Id" uuid NOT NULL,
            "UserId" uuid NOT NULL,
            "Provider" character varying(32) NOT NULL,
            "ProviderUserId" character varying(256) NOT NULL,
            "ProviderUsername" character varying(128),
            "EmailAtProvider" character varying(256),
            "EmailVerifiedAtProvider" boolean NOT NULL DEFAULT false,
            "CreatedAt" timestamp with time zone NOT NULL,
            CONSTRAINT "PK_ExternalIdentities" PRIMARY KEY ("Id")
        )
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_ExternalIdentities_Provider_ProviderUserId"
            ON "identity"."ExternalIdentities" ("Provider", "ProviderUserId")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_ExternalIdentities_UserId"
            ON "identity"."ExternalIdentities" ("UserId")
        """,
        """
        CREATE TABLE IF NOT EXISTS "identity"."UserSessions" (
            "Id" uuid NOT NULL,
            "UserId" uuid NOT NULL,
            "ClientKind" character varying(32) NOT NULL,
            "DeviceLabel" character varying(160),
            "CreatedAt" timestamp with time zone NOT NULL,
            "LastSeenAt" timestamp with time zone NOT NULL,
            "ExpiresAt" timestamp with time zone NOT NULL,
            "RevokedAt" timestamp with time zone,
            "RevocationReason" character varying(128),
            CONSTRAINT "PK_UserSessions" PRIMARY KEY ("Id")
        )
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_UserSessions_UserId_RevokedAt"
            ON "identity"."UserSessions" ("UserId", "RevokedAt")
        """,
        """
        CREATE TABLE IF NOT EXISTS "identity"."RefreshTokens" (
            "Id" uuid NOT NULL,
            "SessionId" uuid NOT NULL,
            "UserId" uuid NOT NULL,
            "TokenHash" character varying(64) NOT NULL,
            "CreatedAt" timestamp with time zone NOT NULL,
            "ExpiresAt" timestamp with time zone NOT NULL,
            "RotatedAt" timestamp with time zone,
            "RevokedAt" timestamp with time zone,
            "ReplacedByTokenId" uuid,
            CONSTRAINT "PK_RefreshTokens" PRIMARY KEY ("Id")
        )
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_RefreshTokens_TokenHash"
            ON "identity"."RefreshTokens" ("TokenHash")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_RefreshTokens_SessionId"
            ON "identity"."RefreshTokens" ("SessionId")
        """,
        """
        CREATE TABLE IF NOT EXISTS "identity"."OAuthStates" (
            "State" character varying(128) NOT NULL,
            "Provider" character varying(32) NOT NULL,
            "FlowKind" character varying(16) NOT NULL,
            "CodeVerifier" character varying(256) NOT NULL,
            "Nonce" character varying(128),
            "RedirectUri" character varying(512) NOT NULL,
            "InitiatingUserId" uuid,
            "ClientKind" character varying(32) NOT NULL,
            "CreatedAt" timestamp with time zone NOT NULL,
            "ExpiresAt" timestamp with time zone NOT NULL,
            "ConsumedAt" timestamp with time zone,
            CONSTRAINT "PK_OAuthStates" PRIMARY KEY ("State")
        )
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_OAuthStates_ExpiresAt"
            ON "identity"."OAuthStates" ("ExpiresAt")
        """,
        """
        CREATE TABLE IF NOT EXISTS "identity"."LoginAttempts" (
            "Id" uuid NOT NULL,
            "IdentifierHash" character varying(64) NOT NULL,
            "IpHash" character varying(64) NOT NULL,
            "Provider" character varying(32) NOT NULL,
            "Outcome" character varying(32) NOT NULL,
            "OccurredAt" timestamp with time zone NOT NULL,
            CONSTRAINT "PK_LoginAttempts" PRIMARY KEY ("Id")
        )
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_LoginAttempts_IdentifierHash_OccurredAt"
            ON "identity"."LoginAttempts" ("IdentifierHash", "OccurredAt")
        """,
        """
        CREATE TABLE IF NOT EXISTS "identity"."IdentityAuditLog" (
            "Id" uuid NOT NULL,
            "UserId" uuid,
            "Action" character varying(64) NOT NULL,
            "Provider" character varying(32),
            "IpHash" character varying(64),
            "TraceId" character varying(64),
            "MetadataJson" jsonb NOT NULL DEFAULT '{{}}'::jsonb,
            "OccurredAt" timestamp with time zone NOT NULL,
            CONSTRAINT "PK_IdentityAuditLog" PRIMARY KEY ("Id")
        )
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_IdentityAuditLog_UserId_OccurredAt"
            ON "identity"."IdentityAuditLog" ("UserId", "OccurredAt")
        """
    ];

    public static async Task EnsureSchemaAsync(DbContext db, CancellationToken ct = default)
    {
        if (!db.Database.IsRelational())
            return;

        foreach (var statement in EnsurePostgresStatements)
        {
            await db.Database.ExecuteSqlRawAsync(statement, ct);
        }
    }
}
