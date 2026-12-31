using Microsoft.EntityFrameworkCore;

namespace GPOE26.ActivityEvents;

public sealed class AnalyticsDailyAggregate
{
    public DateOnly Date { get; set; }
    public required string Metric { get; set; }
    public required string DimensionKey { get; set; }
    public required string DimensionValue { get; set; }
    public decimal Value { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class LlmUsageDailyAggregate
{
    public DateOnly Date { get; set; }
    public required string Provider { get; set; }
    public required string Model { get; set; }
    public required string FundingSource { get; set; }
    public required string Currency { get; set; }
    public long RequestCount { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public decimal EstimatedCost { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public interface IAnalyticsDbContext : IActivityOutboxDbContext
{
    DbSet<AnalyticsDailyAggregate> AnalyticsDailyAggregates { get; }
    DbSet<LlmUsageDailyAggregate> LlmUsageDailyAggregates { get; }
}

public static class AnalyticsModelBuilderExtensions
{
    public static ModelBuilder ConfigureActivityAnalytics(this ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AnalyticsDailyAggregate>(entity =>
        {
            entity.ToTable("AnalyticsDailyAggregates", ActivitySchemaSql.SchemaName);
            entity.HasKey(a => new { a.Date, a.Metric, a.DimensionKey, a.DimensionValue });
            entity.Property(a => a.Metric).HasMaxLength(128).IsRequired();
            entity.Property(a => a.DimensionKey).HasMaxLength(64).IsRequired();
            entity.Property(a => a.DimensionValue).HasMaxLength(128).IsRequired();
            entity.Property(a => a.Value).HasPrecision(18, 4);
            entity.HasIndex(a => new { a.Metric, a.Date });
        });

        modelBuilder.Entity<LlmUsageDailyAggregate>(entity =>
        {
            entity.ToTable("LLMUsageDailyAggregates", ActivitySchemaSql.SchemaName);
            entity.HasKey(a => new { a.Date, a.Provider, a.Model, a.FundingSource, a.Currency });
            entity.Property(a => a.Provider).HasMaxLength(64).IsRequired();
            entity.Property(a => a.Model).HasMaxLength(160).IsRequired();
            entity.Property(a => a.FundingSource).HasMaxLength(32).IsRequired();
            entity.Property(a => a.Currency).HasMaxLength(8).IsRequired();
            entity.Property(a => a.EstimatedCost).HasPrecision(18, 8);
            entity.HasIndex(a => new { a.Date, a.FundingSource });
        });

        return modelBuilder;
    }
}

public static class AnalyticsSchemaSql
{
    public static IReadOnlyList<string> EnsurePostgresStatements { get; } =
    [
        """CREATE SCHEMA IF NOT EXISTS "activity" """,
        """
        CREATE TABLE IF NOT EXISTS "activity"."AnalyticsDailyAggregates" (
            "Date" date NOT NULL,
            "Metric" character varying(128) NOT NULL,
            "DimensionKey" character varying(64) NOT NULL,
            "DimensionValue" character varying(128) NOT NULL,
            "Value" numeric(18,4) NOT NULL,
            "UpdatedAt" timestamp with time zone NOT NULL,
            CONSTRAINT "PK_AnalyticsDailyAggregates" PRIMARY KEY ("Date", "Metric", "DimensionKey", "DimensionValue")
        )
        """,
        """CREATE INDEX IF NOT EXISTS "IX_AnalyticsDailyAggregates_Metric_Date" ON "activity"."AnalyticsDailyAggregates" ("Metric", "Date")""",
        """
        CREATE TABLE IF NOT EXISTS "activity"."LLMUsageDailyAggregates" (
            "Date" date NOT NULL,
            "Provider" character varying(64) NOT NULL,
            "Model" character varying(160) NOT NULL,
            "FundingSource" character varying(32) NOT NULL,
            "Currency" character varying(8) NOT NULL,
            "RequestCount" bigint NOT NULL,
            "InputTokens" bigint NOT NULL,
            "OutputTokens" bigint NOT NULL,
            "EstimatedCost" numeric(18,8) NOT NULL,
            "UpdatedAt" timestamp with time zone NOT NULL,
            CONSTRAINT "PK_LLMUsageDailyAggregates" PRIMARY KEY ("Date", "Provider", "Model", "FundingSource", "Currency")
        )
        """,
        """CREATE INDEX IF NOT EXISTS "IX_LLMUsageDailyAggregates_Date_Funding" ON "activity"."LLMUsageDailyAggregates" ("Date", "FundingSource")"""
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
