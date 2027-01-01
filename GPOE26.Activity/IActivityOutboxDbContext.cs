using Microsoft.EntityFrameworkCore;

namespace GPOE26.ActivityEvents;

/// <summary>
/// Contrat minimal à implémenter par tout DbContext qui participe au pattern Outbox transactionnel.
/// </summary>
public interface IActivityOutboxDbContext
{
    DbSet<OutboxMessage> OutboxMessages { get; }
    DbSet<ProcessedActivityEvent> ProcessedActivityEvents { get; }
    DbSet<ActivityEventRecord> ActivityEvents { get; }
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}

public static class ActivityModelBuilderExtensions
{
    public static ModelBuilder ConfigureActivityOutbox(this ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<OutboxMessage>(entity =>
        {
            entity.ToTable("OutboxMessages", ActivitySchemaSql.SchemaName);
            entity.HasKey(m => m.Id);
            entity.Property(m => m.EventType).HasMaxLength(128).IsRequired();
            entity.Property(m => m.Producer).HasMaxLength(64).IsRequired();
            entity.Property(m => m.AggregateType).HasMaxLength(64).IsRequired();
            entity.Property(m => m.AggregateId).HasMaxLength(128).IsRequired();
            entity.Property(m => m.PayloadJson).HasColumnType("jsonb").IsRequired();
            entity.Property(m => m.TraceId).HasMaxLength(64);
            entity.Property(m => m.LastError).HasMaxLength(1024);

            entity.HasIndex(m => new { m.PublishedAt, m.DeadLetteredAt, m.NextAttemptAt, m.OccurredAt });
            entity.HasIndex(m => m.OccurredAt);
        });

        modelBuilder.Entity<ProcessedActivityEvent>(entity =>
        {
            entity.ToTable("ProcessedEvents", ActivitySchemaSql.SchemaName);
            entity.HasKey(e => new { e.EventId, e.ConsumerName });
            entity.Property(e => e.ConsumerName).HasMaxLength(128).IsRequired();
            entity.HasIndex(e => e.ProcessedAt);
        });

        modelBuilder.Entity<ActivityEventRecord>(entity =>
        {
            entity.ToTable("ActivityEvents", ActivitySchemaSql.SchemaName);
            entity.HasKey(e => e.Id);
            entity.Property(e => e.EventType).HasMaxLength(128).IsRequired();
            entity.Property(e => e.Producer).HasMaxLength(64).IsRequired();
            entity.Property(e => e.AggregateType).HasMaxLength(64).IsRequired();
            entity.Property(e => e.AggregateId).HasMaxLength(128).IsRequired();
            entity.Property(e => e.PayloadJson).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.TraceId).HasMaxLength(64);

            entity.HasIndex(e => e.EventId).IsUnique();
            entity.HasIndex(e => new { e.EventType, e.OccurredAt });
            entity.HasIndex(e => new { e.UserId, e.OccurredAt });
            entity.HasIndex(e => e.OccurredAt);
        });

        return modelBuilder;
    }
}

/// <summary>
/// DDL PostgreSQL 16+ idempotent pour le schéma dédié "activity" (ADR-0003).
/// </summary>
public static class ActivitySchemaSql
{
    public const string SchemaName = "activity";

    public static IReadOnlyList<string> EnsurePostgresStatements { get; } =
    [
        """CREATE SCHEMA IF NOT EXISTS "activity" """,
        """
        CREATE TABLE IF NOT EXISTS "activity"."OutboxMessages" (
            "Id" uuid NOT NULL,
            "EventType" character varying(128) NOT NULL,
            "SchemaVersion" integer NOT NULL,
            "Producer" character varying(64) NOT NULL,
            "AggregateType" character varying(64) NOT NULL,
            "AggregateId" character varying(128) NOT NULL,
            "UserId" uuid,
            "WorkspaceId" uuid,
            "AgentRunId" uuid,
            "PayloadJson" jsonb NOT NULL,
            "OccurredAt" timestamp with time zone NOT NULL,
            "PublishedAt" timestamp with time zone,
            "Attempts" integer NOT NULL DEFAULT 0,
            "NextAttemptAt" timestamp with time zone,
            "DeadLetteredAt" timestamp with time zone,
            "LastError" character varying(1024),
            "TraceId" character varying(64),
            CONSTRAINT "PK_OutboxMessages" PRIMARY KEY ("Id")
        )
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_OutboxMessages_Pending"
            ON "activity"."OutboxMessages" ("PublishedAt", "DeadLetteredAt", "NextAttemptAt", "OccurredAt")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_OutboxMessages_OccurredAt"
            ON "activity"."OutboxMessages" ("OccurredAt")
        """,
        """
        CREATE TABLE IF NOT EXISTS "activity"."ProcessedEvents" (
            "EventId" uuid NOT NULL,
            "ConsumerName" character varying(128) NOT NULL,
            "ProcessedAt" timestamp with time zone NOT NULL,
            CONSTRAINT "PK_ProcessedEvents" PRIMARY KEY ("EventId", "ConsumerName")
        )
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_ProcessedEvents_ProcessedAt"
            ON "activity"."ProcessedEvents" ("ProcessedAt")
        """,
        """
        CREATE TABLE IF NOT EXISTS "activity"."ActivityEvents" (
            "Id" uuid NOT NULL,
            "EventId" uuid NOT NULL,
            "EventType" character varying(128) NOT NULL,
            "SchemaVersion" integer NOT NULL,
            "Producer" character varying(64) NOT NULL,
            "AggregateType" character varying(64) NOT NULL,
            "AggregateId" character varying(128) NOT NULL,
            "UserId" uuid,
            "WorkspaceId" uuid,
            "AgentRunId" uuid,
            "PayloadJson" jsonb NOT NULL,
            "OccurredAt" timestamp with time zone NOT NULL,
            "ReceivedAt" timestamp with time zone NOT NULL,
            "TraceId" character varying(64),
            CONSTRAINT "PK_ActivityEvents" PRIMARY KEY ("Id")
        )
        """,
        """
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_ActivityEvents_EventId"
            ON "activity"."ActivityEvents" ("EventId")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_ActivityEvents_EventType_OccurredAt"
            ON "activity"."ActivityEvents" ("EventType", "OccurredAt")
        """,
        """
        CREATE INDEX IF NOT EXISTS "IX_ActivityEvents_UserId_OccurredAt"
            ON "activity"."ActivityEvents" ("UserId", "OccurredAt")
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
