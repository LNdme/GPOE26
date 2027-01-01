using Microsoft.EntityFrameworkCore;

namespace GPOE26.Agent.Execution;

public interface IAgentExecutionDbContext
{
    DbSet<AgentRunRecord> AgentRuns { get; }
    DbSet<AgentRunEventRecord> AgentRunEvents { get; }
    DbSet<AgentRunApprovalRecord> AgentRunApprovals { get; }
    DbSet<AgentRunArtifactRecord> AgentRunArtifacts { get; }
    DbSet<AgentRuntimeProfileRecord> AgentRuntimeProfiles { get; }
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}

public static class AgentExecutionModelBuilderExtensions
{
    public static ModelBuilder ConfigureAgentExecution(this ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AgentRunRecord>(entity =>
        {
            entity.ToTable("AgentRuns", AgentExecutionSchemaSql.SchemaName);
            entity.HasKey(r => r.Id);
            entity.Property(r => r.Runtime).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(r => r.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(r => r.ProfileId).HasMaxLength(128).IsRequired();
            entity.Property(r => r.IdempotencyKey).HasMaxLength(128).IsRequired();
            entity.Property(r => r.InputJson).HasColumnType("jsonb").IsRequired();
            entity.Property(r => r.ConfigJson).HasColumnType("jsonb").IsRequired();
            entity.Property(r => r.TraceId).HasMaxLength(64);
            entity.Property(r => r.LeaseOwner).HasMaxLength(128);
            entity.Property(r => r.LastError).HasMaxLength(1024);
            entity.Property(r => r.ResultSummary).HasMaxLength(4000);

            entity.HasIndex(r => new { r.UserId, r.IdempotencyKey }).IsUnique();
            entity.HasIndex(r => new { r.Status, r.QueuedAt });
            entity.HasIndex(r => new { r.UserId, r.CreatedAt });
            entity.HasIndex(r => r.LeaseExpiresAt);
        });

        modelBuilder.Entity<AgentRunEventRecord>(entity =>
        {
            entity.ToTable("AgentRunEvents", AgentExecutionSchemaSql.SchemaName);
            entity.HasKey(e => e.Id);
            entity.Property(e => e.EventType).HasMaxLength(64).IsRequired();
            entity.Property(e => e.PayloadJson).HasColumnType("jsonb").IsRequired();
            entity.HasIndex(e => new { e.RunId, e.Seq }).IsUnique();
        });

        modelBuilder.Entity<AgentRunApprovalRecord>(entity =>
        {
            entity.ToTable("AgentRunApprovals", AgentExecutionSchemaSql.SchemaName);
            entity.HasKey(a => a.Id);
            entity.Property(a => a.ToolCallId).HasMaxLength(128).IsRequired();
            entity.Property(a => a.ToolName).HasMaxLength(128).IsRequired();
            entity.Property(a => a.ArgsHash).HasMaxLength(64).IsRequired();
            entity.Property(a => a.Decision).HasConversion<string>().HasMaxLength(24).IsRequired();
            entity.Property(a => a.Comment).HasMaxLength(512);
            entity.HasIndex(a => new { a.RunId, a.Decision });
        });

        modelBuilder.Entity<AgentRunArtifactRecord>(entity =>
        {
            entity.ToTable("AgentRunArtifacts", AgentExecutionSchemaSql.SchemaName);
            entity.HasKey(a => a.Id);
            entity.Property(a => a.Kind).HasMaxLength(64).IsRequired();
            entity.Property(a => a.StorageKey).HasMaxLength(512).IsRequired();
            entity.Property(a => a.ContentType).HasMaxLength(128).IsRequired();
            entity.Property(a => a.Sha256).HasMaxLength(64).IsRequired();
            entity.HasIndex(a => a.RunId);
        });

        modelBuilder.Entity<AgentRuntimeProfileRecord>(entity =>
        {
            entity.ToTable("AgentRuntimeProfiles", AgentExecutionSchemaSql.SchemaName);
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Runtime).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(p => p.ProfileId).HasMaxLength(128).IsRequired();
            entity.Property(p => p.Version).HasMaxLength(32).IsRequired();
            entity.Property(p => p.CapabilitiesJson).HasColumnType("jsonb").IsRequired();
            entity.HasIndex(p => new { p.Runtime, p.ProfileId, p.Version }).IsUnique();
        });

        return modelBuilder;
    }
}

public static class AgentExecutionSchemaSql
{
    public const string SchemaName = "agents";

    public static IReadOnlyList<string> EnsurePostgresStatements { get; } =
    [
        """CREATE SCHEMA IF NOT EXISTS "agents" """,
        """
        CREATE TABLE IF NOT EXISTS "agents"."AgentRuns" (
            "Id" uuid NOT NULL,
            "UserId" uuid NOT NULL,
            "WorkspaceId" uuid,
            "Runtime" character varying(32) NOT NULL,
            "ProfileId" character varying(128) NOT NULL,
            "Status" character varying(32) NOT NULL,
            "InputJson" jsonb NOT NULL,
            "ConfigJson" jsonb NOT NULL DEFAULT '{{}}'::jsonb,
            "IdempotencyKey" character varying(128) NOT NULL,
            "Attempt" integer NOT NULL DEFAULT 0,
            "MaxAttempts" integer NOT NULL DEFAULT 3,
            "CreatedAt" timestamp with time zone NOT NULL,
            "QueuedAt" timestamp with time zone NOT NULL,
            "StartedAt" timestamp with time zone,
            "EndedAt" timestamp with time zone,
            "CancelRequestedAt" timestamp with time zone,
            "TimeoutAt" timestamp with time zone NOT NULL,
            "TraceId" character varying(64),
            "LeaseOwner" character varying(128),
            "LeaseExpiresAt" timestamp with time zone,
            "FencingToken" bigint NOT NULL DEFAULT 0,
            "LastError" character varying(1024),
            "ResultSummary" character varying(4000),
            CONSTRAINT "PK_AgentRuns" PRIMARY KEY ("Id")
        )
        """,
        """CREATE UNIQUE INDEX IF NOT EXISTS "IX_AgentRuns_User_Idempotency" ON "agents"."AgentRuns" ("UserId", "IdempotencyKey")""",
        """CREATE INDEX IF NOT EXISTS "IX_AgentRuns_Status_QueuedAt" ON "agents"."AgentRuns" ("Status", "QueuedAt")""",
        """CREATE INDEX IF NOT EXISTS "IX_AgentRuns_User_CreatedAt" ON "agents"."AgentRuns" ("UserId", "CreatedAt")""",
        """CREATE INDEX IF NOT EXISTS "IX_AgentRuns_LeaseExpiresAt" ON "agents"."AgentRuns" ("LeaseExpiresAt")""",
        """
        CREATE TABLE IF NOT EXISTS "agents"."AgentRunEvents" (
            "Id" uuid NOT NULL,
            "RunId" uuid NOT NULL,
            "Seq" bigint NOT NULL,
            "EventType" character varying(64) NOT NULL,
            "PayloadJson" jsonb NOT NULL,
            "OccurredAt" timestamp with time zone NOT NULL,
            CONSTRAINT "PK_AgentRunEvents" PRIMARY KEY ("Id")
        )
        """,
        """CREATE UNIQUE INDEX IF NOT EXISTS "IX_AgentRunEvents_RunId_Seq" ON "agents"."AgentRunEvents" ("RunId", "Seq")""",
        """
        CREATE TABLE IF NOT EXISTS "agents"."AgentRunApprovals" (
            "Id" uuid NOT NULL,
            "RunId" uuid NOT NULL,
            "ToolCallId" character varying(128) NOT NULL,
            "ToolName" character varying(128) NOT NULL,
            "ArgsHash" character varying(64) NOT NULL,
            "RequestedAt" timestamp with time zone NOT NULL,
            "ExpiresAt" timestamp with time zone NOT NULL,
            "Decision" character varying(24) NOT NULL,
            "DecidedByUserId" uuid,
            "DecidedAt" timestamp with time zone,
            "Comment" character varying(512),
            CONSTRAINT "PK_AgentRunApprovals" PRIMARY KEY ("Id")
        )
        """,
        """CREATE INDEX IF NOT EXISTS "IX_AgentRunApprovals_RunId_Decision" ON "agents"."AgentRunApprovals" ("RunId", "Decision")""",
        """
        CREATE TABLE IF NOT EXISTS "agents"."AgentRunArtifacts" (
            "Id" uuid NOT NULL,
            "RunId" uuid NOT NULL,
            "Kind" character varying(64) NOT NULL,
            "StorageKey" character varying(512) NOT NULL,
            "ContentType" character varying(128) NOT NULL,
            "SizeBytes" bigint NOT NULL,
            "Sha256" character varying(64) NOT NULL,
            "CreatedAt" timestamp with time zone NOT NULL,
            CONSTRAINT "PK_AgentRunArtifacts" PRIMARY KEY ("Id")
        )
        """,
        """CREATE INDEX IF NOT EXISTS "IX_AgentRunArtifacts_RunId" ON "agents"."AgentRunArtifacts" ("RunId")""",
        """
        CREATE TABLE IF NOT EXISTS "agents"."AgentRuntimeProfiles" (
            "Id" uuid NOT NULL,
            "Runtime" character varying(32) NOT NULL,
            "ProfileId" character varying(128) NOT NULL,
            "Version" character varying(32) NOT NULL,
            "CapabilitiesJson" jsonb NOT NULL DEFAULT '{{}}'::jsonb,
            "Enabled" boolean NOT NULL DEFAULT true,
            CONSTRAINT "PK_AgentRuntimeProfiles" PRIMARY KEY ("Id")
        )
        """,
        """CREATE UNIQUE INDEX IF NOT EXISTS "IX_AgentRuntimeProfiles_Key" ON "agents"."AgentRuntimeProfiles" ("Runtime", "ProfileId", "Version")"""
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
