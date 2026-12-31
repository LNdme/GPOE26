using System.Security.Claims;
using GPOE26.ActivityEvents;
using Microsoft.EntityFrameworkCore;

namespace GPOE26.Tests;

public sealed class ActivityAnalyticsTests
{
    private sealed class TestAnalyticsDbContext(DbContextOptions<TestAnalyticsDbContext> options)
        : DbContext(options), IAnalyticsDbContext
    {
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
        public DbSet<ProcessedActivityEvent> ProcessedActivityEvents => Set<ProcessedActivityEvent>();
        public DbSet<ActivityEventRecord> ActivityEvents => Set<ActivityEventRecord>();
        public DbSet<AnalyticsDailyAggregate> AnalyticsDailyAggregates => Set<AnalyticsDailyAggregate>();
        public DbSet<LlmUsageDailyAggregate> LlmUsageDailyAggregates => Set<LlmUsageDailyAggregate>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureActivityOutbox();
            modelBuilder.ConfigureActivityAnalytics();
        }
    }

    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => start;
    }

    private static TestAnalyticsDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<TestAnalyticsDbContext>()
            .UseInMemoryDatabase($"analytics-{Guid.NewGuid():N}")
            .Options);

    [Fact]
    public async Task RebuildDailyAggregatesIsIdempotentAndSeparatesPlatformFromByokCosts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = CreateDb();
        var day = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var userId = Guid.CreateVersion7();

        db.ActivityEvents.AddRange(
            new ActivityEventRecord
            {
                EventId = Guid.CreateVersion7(),
                EventType = ActivityEventTypes.ModelUsageRecordedV1,
                Producer = "chat-service",
                UserId = userId,
                PayloadJson = """{"provider":"openrouter","model":"gpt-4o-mini","fundingSource":"PlatformFunded","inputTokens":1000,"outputTokens":500,"estimatedCost":0.0125,"currency":"USD"}""",
                OccurredAt = day
            },
            new ActivityEventRecord
            {
                EventId = Guid.CreateVersion7(),
                EventType = ActivityEventTypes.ModelUsageRecordedV1,
                Producer = "chat-service",
                UserId = userId,
                PayloadJson = """{"provider":"anthropic","model":"claude-sonnet-4","fundingSource":"UserFunded","inputTokens":2000,"outputTokens":1000,"estimatedCost":0.0210,"currency":"USD"}""",
                OccurredAt = day.AddHours(1)
            },
            new ActivityEventRecord
            {
                EventId = Guid.CreateVersion7(),
                EventType = ActivityEventTypes.AgentRunCompletedV1,
                Producer = "agent-worker",
                UserId = userId,
                PayloadJson = """{"runtime":"Maf","profileId":"study-tutor","attempts":1}""",
                OccurredAt = day.AddHours(2)
            });
        await db.SaveChangesAsync(ct);

        var service = new AnalyticsAggregationService<TestAnalyticsDbContext>(db, new FakeClock(day.AddHours(3)));
        var date = new DateOnly(2026, 12, 31);

        // Exécuter 2 fois pour prouver l'idempotence exacte du recalcul
        await service.RebuildDailyAggregatesAsync(date, date, ct);
        await service.RebuildDailyAggregatesAsync(date, date, ct);

        var overview = await service.GetOverviewAsync(date, date, ct);
        Assert.Equal(3, overview.TotalEvents);
        Assert.Equal(0.0125m, overview.PlatformFundedCostUsd);
        Assert.Equal(0.0210m, overview.UserFundedCostUsd);
        Assert.Equal(1500, overview.PlatformFundedTokens);
        Assert.Equal(3000, overview.UserFundedTokens);
        Assert.Equal(1, overview.EventsByType[ActivityEventTypes.AgentRunCompletedV1]);
    }

    [Fact]
    public async Task RetentionPurgesOldRawEventsPreservesAggregatesAndPropagatesUserErasure()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = CreateDb();
        var now = new DateTimeOffset(2026, 12, 31, 18, 0, 0, TimeSpan.Zero);
        var userId = Guid.CreateVersion7();

        // Événement vieux de 100 jours (> 90 j) -> doit être purgé
        db.ActivityEvents.Add(new ActivityEventRecord
        {
            EventId = Guid.CreateVersion7(),
            EventType = ActivityEventTypes.UserLoggedInV1,
            Producer = "user-service",
            UserId = userId,
            PayloadJson = """{"method":"local"}""",
            OccurredAt = now.AddDays(-100)
        });
        // Événement récent de 5 jours (< 90 j) -> conservé mais anonymisé lors de EraseUserDataAsync
        db.ActivityEvents.Add(new ActivityEventRecord
        {
            EventId = Guid.CreateVersion7(),
            EventType = ActivityEventTypes.UserLoggedInV1,
            Producer = "user-service",
            UserId = userId,
            PayloadJson = """{"method":"google"}""",
            OccurredAt = now.AddDays(-5)
        });
        // Agrégat de 200 jours (< 24 mois) -> doit être conservé !
        db.AnalyticsDailyAggregates.Add(new AnalyticsDailyAggregate
        {
            Date = DateOnly.FromDateTime(now.AddDays(-200).UtcDateTime),
            Metric = ActivityEventTypes.UserLoggedInV1,
            DimensionKey = "producer",
            DimensionValue = "user-service",
            Value = 42,
            UpdatedAt = now.AddDays(-200)
        });
        await db.SaveChangesAsync(ct);

        var retention = new ActivityRetentionService<TestAnalyticsDbContext>(db, new FakeClock(now));
        var purgeResult = await retention.ApplyRetentionAsync(ct: ct);

        Assert.Equal(1, purgeResult.PurgedRawEvents);
        Assert.Equal(0, purgeResult.PurgedExpiredAggregates);
        Assert.Single(await db.ActivityEvents.ToListAsync(ct));
        Assert.Single(await db.AnalyticsDailyAggregates.ToListAsync(ct));

        // Propagation suppression RGPD
        var anonymized = await retention.EraseUserDataAsync(userId, ct);
        Assert.Equal(1, anonymized);
        var remaining = await db.ActivityEvents.SingleAsync(ct);
        Assert.Null(remaining.UserId);
    }

    [Fact]
    public void AnalyticsAccessPolicySeparatesSchoolRolesFromDedicatedAnalyticsPermission()
    {
        static ClaimsPrincipal MakePrincipal(params Claim[] claims) =>
            new(new ClaimsIdentity(claims, authenticationType: "jwt"));

        var teacher = MakePrincipal(new Claim("role", "Teacher"), new Claim("admin", "false"));
        var student = MakePrincipal(new Claim("role", "Student"));
        var parent = MakePrincipal(new Claim("role", "Parent"));
        var analyst = MakePrincipal(new Claim("role", "Student"), new Claim("permission", "analytics.read"));
        var platformAdmin = MakePrincipal(new Claim("role", "Teacher"), new Claim("admin", "true"));

        Assert.False(AnalyticsAccessPolicy.HasAnalyticsReadPermission(teacher));
        Assert.False(AnalyticsAccessPolicy.HasAnalyticsReadPermission(student));
        Assert.False(AnalyticsAccessPolicy.HasAnalyticsReadPermission(parent));
        Assert.True(AnalyticsAccessPolicy.HasAnalyticsReadPermission(analyst));
        Assert.True(AnalyticsAccessPolicy.HasAnalyticsReadPermission(platformAdmin));
    }
}
