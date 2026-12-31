using Microsoft.EntityFrameworkCore;

namespace GPOE26.Models;

public interface IModelsDbContext
{
    DbSet<ModelProviderRecord> ModelProviders { get; }
    DbSet<ModelDefinitionRecord> ModelDefinitions { get; }
    DbSet<UserProviderCredential> UserProviderCredentials { get; }
    DbSet<WorkspaceModelPolicy> WorkspaceModelPolicies { get; }
    DbSet<ModelRequestRecord> ModelRequests { get; }
    DbSet<ModelUsageRecord> ModelUsageRecords { get; }
    DbSet<ProviderPricingRecord> ProviderPricings { get; }
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}

public static class ModelsModelBuilderExtensions
{
    public static ModelBuilder ConfigureModelsGateway(this ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ModelProviderRecord>(entity =>
        {
            entity.ToTable("ModelProviders", ModelsSchemaSql.SchemaName);
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Code).HasMaxLength(64).IsRequired();
            entity.Property(p => p.DisplayName).HasMaxLength(128).IsRequired();
            entity.Property(p => p.Kind).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(p => p.BaseUrl).HasMaxLength(512).IsRequired();
            entity.HasIndex(p => p.Code).IsUnique();
        });

        modelBuilder.Entity<ModelDefinitionRecord>(entity =>
        {
            entity.ToTable("ModelDefinitions", ModelsSchemaSql.SchemaName);
            entity.HasKey(m => m.Id);
            entity.Property(m => m.ProviderCode).HasMaxLength(64).IsRequired();
            entity.Property(m => m.ModelCode).HasMaxLength(160).IsRequired();
            entity.Property(m => m.DisplayName).HasMaxLength(160).IsRequired();
            entity.HasIndex(m => new { m.ProviderCode, m.ModelCode }).IsUnique();
        });

        modelBuilder.Entity<UserProviderCredential>(entity =>
        {
            entity.ToTable("UserProviderCredentials", ModelsSchemaSql.SchemaName);
            entity.HasKey(c => c.Id);
            entity.Property(c => c.ProviderCode).HasMaxLength(64).IsRequired();
            entity.Property(c => c.EncryptedEnvelope).IsRequired();
            entity.Property(c => c.KeyVersion).HasMaxLength(32).IsRequired();
            entity.Property(c => c.KeyLast4).HasMaxLength(8).IsRequired();
            entity.Property(c => c.Label).HasMaxLength(128);
            entity.HasIndex(c => new { c.UserId, c.ProviderCode, c.RevokedAt });
        });

        modelBuilder.Entity<WorkspaceModelPolicy>(entity =>
        {
            entity.ToTable("WorkspaceModelPolicies", ModelsSchemaSql.SchemaName);
            entity.HasKey(p => p.WorkspaceId);
            entity.Property(p => p.DefaultFunding).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(p => p.AllowedModelsJson).HasColumnType("jsonb").IsRequired();
            entity.Property(p => p.MonthlyPlatformBudgetUsd).HasPrecision(14, 4);
        });

        modelBuilder.Entity<ModelRequestRecord>(entity =>
        {
            entity.ToTable("ModelRequests", ModelsSchemaSql.SchemaName);
            entity.HasKey(r => r.Id);
            entity.Property(r => r.ProviderCode).HasMaxLength(64).IsRequired();
            entity.Property(r => r.ModelCode).HasMaxLength(160).IsRequired();
            entity.Property(r => r.FundingSource).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(r => r.Status).HasMaxLength(32).IsRequired();
            entity.Property(r => r.ErrorCode).HasMaxLength(64);
            entity.Property(r => r.TraceId).HasMaxLength(64);
            entity.Property(r => r.FeatureTag).HasMaxLength(64);
            entity.HasIndex(r => new { r.UserId, r.OccurredAt });
            entity.HasIndex(r => new { r.WorkspaceId, r.OccurredAt });
            entity.HasIndex(r => r.OccurredAt);
        });

        modelBuilder.Entity<ModelUsageRecord>(entity =>
        {
            entity.ToTable("ModelUsage", ModelsSchemaSql.SchemaName);
            entity.HasKey(u => u.Id);
            entity.Property(u => u.ProviderCode).HasMaxLength(64).IsRequired();
            entity.Property(u => u.ModelCode).HasMaxLength(160).IsRequired();
            entity.Property(u => u.FundingSource).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(u => u.MeasurementSource).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(u => u.Currency).HasMaxLength(8).IsRequired();
            entity.Property(u => u.PricingVersion).HasMaxLength(32);
            entity.Property(u => u.EstimatedCost).HasPrecision(18, 8);
            entity.HasIndex(u => u.RequestId).IsUnique();
            entity.HasIndex(u => new { u.UserId, u.FundingSource, u.OccurredAt });
            entity.HasIndex(u => new { u.ProviderCode, u.ModelCode, u.OccurredAt });
        });

        modelBuilder.Entity<ProviderPricingRecord>(entity =>
        {
            entity.ToTable("ProviderPricing", ModelsSchemaSql.SchemaName);
            entity.HasKey(p => p.Id);
            entity.Property(p => p.ProviderCode).HasMaxLength(64).IsRequired();
            entity.Property(p => p.ModelCode).HasMaxLength(160).IsRequired();
            entity.Property(p => p.Currency).HasMaxLength(8).IsRequired();
            entity.Property(p => p.Version).HasMaxLength(32).IsRequired();
            entity.Property(p => p.InputPerMillion).HasPrecision(14, 6);
            entity.Property(p => p.OutputPerMillion).HasPrecision(14, 6);
            entity.Property(p => p.CachedInputPerMillion).HasPrecision(14, 6);
            entity.HasIndex(p => new { p.ProviderCode, p.ModelCode, p.EffectiveFrom });
        });

        return modelBuilder;
    }
}

public static class ModelsSchemaSql
{
    public const string SchemaName = "models";

    public static IReadOnlyList<string> EnsurePostgresStatements { get; } =
    [
        """CREATE SCHEMA IF NOT EXISTS "models" """,
        """
        CREATE TABLE IF NOT EXISTS "models"."ModelProviders" (
            "Id" uuid NOT NULL,
            "Code" character varying(64) NOT NULL,
            "DisplayName" character varying(128) NOT NULL,
            "Kind" character varying(32) NOT NULL,
            "BaseUrl" character varying(512) NOT NULL,
            "Enabled" boolean NOT NULL DEFAULT true,
            CONSTRAINT "PK_ModelProviders" PRIMARY KEY ("Id")
        )
        """,
        """CREATE UNIQUE INDEX IF NOT EXISTS "IX_ModelProviders_Code" ON "models"."ModelProviders" ("Code")""",
        """
        CREATE TABLE IF NOT EXISTS "models"."ModelDefinitions" (
            "Id" uuid NOT NULL,
            "ProviderId" uuid NOT NULL,
            "ProviderCode" character varying(64) NOT NULL,
            "ModelCode" character varying(160) NOT NULL,
            "DisplayName" character varying(160) NOT NULL,
            "ContextWindow" integer,
            "SupportsStreaming" boolean NOT NULL DEFAULT true,
            "SupportsVision" boolean NOT NULL DEFAULT false,
            "Enabled" boolean NOT NULL DEFAULT true,
            CONSTRAINT "PK_ModelDefinitions" PRIMARY KEY ("Id")
        )
        """,
        """CREATE UNIQUE INDEX IF NOT EXISTS "IX_ModelDefinitions_Provider_Model" ON "models"."ModelDefinitions" ("ProviderCode", "ModelCode")""",
        """
        CREATE TABLE IF NOT EXISTS "models"."UserProviderCredentials" (
            "Id" uuid NOT NULL,
            "UserId" uuid NOT NULL,
            "ProviderCode" character varying(64) NOT NULL,
            "EncryptedEnvelope" text NOT NULL,
            "KeyVersion" character varying(32) NOT NULL,
            "KeyLast4" character varying(8) NOT NULL,
            "Label" character varying(128),
            "CreatedAt" timestamp with time zone NOT NULL,
            "RevokedAt" timestamp with time zone,
            "LastUsedAt" timestamp with time zone,
            CONSTRAINT "PK_UserProviderCredentials" PRIMARY KEY ("Id")
        )
        """,
        """CREATE INDEX IF NOT EXISTS "IX_UserProviderCredentials_User_Provider" ON "models"."UserProviderCredentials" ("UserId", "ProviderCode", "RevokedAt")""",
        """
        CREATE TABLE IF NOT EXISTS "models"."WorkspaceModelPolicies" (
            "WorkspaceId" uuid NOT NULL,
            "DefaultFunding" character varying(32) NOT NULL,
            "AllowPlatformFallback" boolean NOT NULL DEFAULT false,
            "AllowedModelsJson" jsonb NOT NULL DEFAULT '[]'::jsonb,
            "DailyPlatformRequestLimit" bigint NOT NULL DEFAULT 200,
            "MonthlyPlatformBudgetUsd" numeric(14,4) NOT NULL DEFAULT 25.0000,
            "UpdatedAt" timestamp with time zone NOT NULL,
            CONSTRAINT "PK_WorkspaceModelPolicies" PRIMARY KEY ("WorkspaceId")
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS "models"."ModelRequests" (
            "Id" uuid NOT NULL,
            "UserId" uuid NOT NULL,
            "WorkspaceId" uuid,
            "ProviderCode" character varying(64) NOT NULL,
            "ModelCode" character varying(160) NOT NULL,
            "FundingSource" character varying(32) NOT NULL,
            "Status" character varying(32) NOT NULL,
            "ErrorCode" character varying(64),
            "LatencyMs" bigint NOT NULL,
            "TraceId" character varying(64),
            "AgentRunId" uuid,
            "FeatureTag" character varying(64),
            "OccurredAt" timestamp with time zone NOT NULL,
            CONSTRAINT "PK_ModelRequests" PRIMARY KEY ("Id")
        )
        """,
        """CREATE INDEX IF NOT EXISTS "IX_ModelRequests_User_OccurredAt" ON "models"."ModelRequests" ("UserId", "OccurredAt")""",
        """
        CREATE TABLE IF NOT EXISTS "models"."ModelUsage" (
            "Id" uuid NOT NULL,
            "RequestId" uuid NOT NULL,
            "UserId" uuid NOT NULL,
            "WorkspaceId" uuid,
            "ProviderCode" character varying(64) NOT NULL,
            "ModelCode" character varying(160) NOT NULL,
            "FundingSource" character varying(32) NOT NULL,
            "InputTokens" integer,
            "OutputTokens" integer,
            "CachedInputTokens" integer,
            "ReasoningTokens" integer,
            "EstimatedCost" numeric(18,8),
            "Currency" character varying(8) NOT NULL DEFAULT 'USD',
            "PricingVersion" character varying(32),
            "MeasurementSource" character varying(32) NOT NULL,
            "OccurredAt" timestamp with time zone NOT NULL,
            CONSTRAINT "PK_ModelUsage" PRIMARY KEY ("Id")
        )
        """,
        """CREATE UNIQUE INDEX IF NOT EXISTS "IX_ModelUsage_RequestId" ON "models"."ModelUsage" ("RequestId")""",
        """CREATE INDEX IF NOT EXISTS "IX_ModelUsage_User_Funding_OccurredAt" ON "models"."ModelUsage" ("UserId", "FundingSource", "OccurredAt")""",
        """
        CREATE TABLE IF NOT EXISTS "models"."ProviderPricing" (
            "Id" uuid NOT NULL,
            "ProviderCode" character varying(64) NOT NULL,
            "ModelCode" character varying(160) NOT NULL,
            "EffectiveFrom" timestamp with time zone NOT NULL,
            "EffectiveTo" timestamp with time zone,
            "InputPerMillion" numeric(14,6) NOT NULL,
            "OutputPerMillion" numeric(14,6) NOT NULL,
            "CachedInputPerMillion" numeric(14,6),
            "Currency" character varying(8) NOT NULL DEFAULT 'USD',
            "Version" character varying(32) NOT NULL,
            CONSTRAINT "PK_ProviderPricing" PRIMARY KEY ("Id")
        )
        """,
        """CREATE INDEX IF NOT EXISTS "IX_ProviderPricing_Lookup" ON "models"."ProviderPricing" ("ProviderCode", "ModelCode", "EffectiveFrom")"""
    ];

    public static async Task EnsureSchemaAsync(DbContext db, CancellationToken ct = default)
    {
        if (!db.Database.IsRelational())
            return;

        foreach (var sql in EnsurePostgresStatements)
        {
            await db.Database.ExecuteSqlRawAsync(sql, ct);
        }
    }
}
