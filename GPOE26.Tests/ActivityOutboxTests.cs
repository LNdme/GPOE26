using System.Diagnostics;
using GPOE26.ActivityEvents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GPOE26.Tests;

public sealed class ActivityOutboxTests
{
    private sealed class TestActivityDbContext(DbContextOptions<TestActivityDbContext> options)
        : DbContext(options), IActivityOutboxDbContext
    {
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
        public DbSet<ProcessedActivityEvent> ProcessedActivityEvents => Set<ProcessedActivityEvent>();
        public DbSet<ActivityEventRecord> ActivityEvents => Set<ActivityEventRecord>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureActivityOutbox();
        }
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class CountingHandler(string name, Func<ActivityEventEnvelope, int, Task>? behavior = null)
        : IActivityEventHandler
    {
        public string ConsumerName => name;
        public int CallCount { get; private set; }
        public List<ActivityEventEnvelope> Received { get; } = [];

        public async Task HandleAsync(ActivityEventEnvelope envelope, CancellationToken ct)
        {
            CallCount++;
            if (behavior is not null)
                await behavior(envelope, CallCount);
            Received.Add(envelope);
        }
    }

    private static TestActivityDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<TestActivityDbContext>()
            .UseInMemoryDatabase($"activity-outbox-{Guid.NewGuid():N}")
            .Options;
        return new TestActivityDbContext(options);
    }

    [Fact]
    public async Task StageAndDispatchPublishesOnceAndProjectsIntoActivityEvents()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = CreateDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 31, 18, 0, 0, TimeSpan.Zero));
        var opts = Options.Create(new OutboxOptions { Enabled = true, ProducerName = "user-service" });

        var writer = new EfOutboxWriter<TestActivityDbContext>(db, opts, clock);
        var userId = Guid.CreateVersion7();
        var workspaceId = Guid.CreateVersion7();

        var staged = writer.Stage(
            eventType: ActivityEventTypes.UserLoggedInV1,
            aggregateType: "User",
            aggregateId: userId.ToString(),
            payload: new { method = "local", role = "Student" },
            userId: userId,
            workspaceId: workspaceId);

        Assert.NotNull(staged);
        Assert.Equal(7, staged.Id.Version);
        await db.SaveChangesAsync(ct);

        var projection = new ActivityEventProjectionHandler<TestActivityDbContext>(db, clock);
        var dispatcher = new OutboxDispatcher<TestActivityDbContext>(
            db, [projection], opts, clock, NullLogger<OutboxDispatcher<TestActivityDbContext>>.Instance);

        var firstRun = await dispatcher.DispatchBatchAsync(ct);
        var secondRun = await dispatcher.DispatchBatchAsync(ct);

        Assert.Equal(new OutboxDispatchResult(Published: 1, Failed: 0, DeadLettered: 0), firstRun);
        Assert.Equal(new OutboxDispatchResult(Published: 0, Failed: 0, DeadLettered: 0), secondRun);

        var projected = await db.ActivityEvents.SingleAsync(ct);
        Assert.Equal(staged.Id, projected.EventId);
        Assert.Equal(ActivityEventTypes.UserLoggedInV1, projected.EventType);
        Assert.Equal("user-service", projected.Producer);
        Assert.Equal(userId, projected.UserId);
        Assert.Equal(workspaceId, projected.WorkspaceId);
    }

    [Fact]
    public async Task PartialConsumerFailureRetriesOnlyFailingConsumerAndGuaranteesExactlyOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = CreateDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 31, 18, 0, 0, TimeSpan.Zero));
        var opts = Options.Create(new OutboxOptions
        {
            Enabled = true,
            ProducerName = "user-service",
            MaxAttempts = 3,
            BaseRetryDelaySeconds = 5
        });

        var writer = new EfOutboxWriter<TestActivityDbContext>(db, opts, clock);
        var userId = Guid.CreateVersion7();
        writer.Stage(ActivityEventTypes.UserRegisteredV1, "User", userId.ToString(), new { method = "local" }, userId: userId);
        await db.SaveChangesAsync(ct);

        var consumerA = new CountingHandler("consumer.a");
        var consumerB = new CountingHandler("consumer.b", (_, attempt) =>
        {
            if (attempt == 1)
                throw new InvalidOperationException("Panne transitoire simulée sur consumer.b");
            return Task.CompletedTask;
        });

        var dispatcher = new OutboxDispatcher<TestActivityDbContext>(
            db, [consumerA, consumerB], opts, clock, NullLogger<OutboxDispatcher<TestActivityDbContext>>.Instance);

        // Tentative 1 : consumerA réussit, consumerB échoue
        var run1 = await dispatcher.DispatchBatchAsync(ct);
        Assert.Equal(new OutboxDispatchResult(Published: 0, Failed: 1, DeadLettered: 0), run1);
        Assert.Equal(1, consumerA.CallCount);
        Assert.Equal(1, consumerB.CallCount);

        // Avant expiration du backoff : rien n'est rejoué
        var runDuringBackoff = await dispatcher.DispatchBatchAsync(ct);
        Assert.Equal(new OutboxDispatchResult(Published: 0, Failed: 0, DeadLettered: 0), runDuringBackoff);

        // Après expiration du backoff : seul consumerB est rejoué, consumerA reste à 1 appel exact
        clock.Advance(TimeSpan.FromSeconds(10));
        var run2 = await dispatcher.DispatchBatchAsync(ct);
        Assert.Equal(new OutboxDispatchResult(Published: 1, Failed: 0, DeadLettered: 0), run2);
        Assert.Equal(1, consumerA.CallCount);
        Assert.Equal(2, consumerB.CallCount);

        var msg = await db.OutboxMessages.SingleAsync(ct);
        Assert.NotNull(msg.PublishedAt);
        Assert.Null(msg.DeadLetteredAt);
        Assert.Null(msg.LastError);
    }

    [Fact]
    public async Task PermanentConsumerFailureMovesMessageToDeadLetterAfterMaxAttempts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = CreateDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 31, 18, 0, 0, TimeSpan.Zero));
        var opts = Options.Create(new OutboxOptions
        {
            Enabled = true,
            ProducerName = "user-service",
            MaxAttempts = 2,
            BaseRetryDelaySeconds = 1
        });

        var writer = new EfOutboxWriter<TestActivityDbContext>(db, opts, clock);
        writer.Stage(ActivityEventTypes.UserLoggedInV1, "User", "u-1", new { method = "local" });
        await db.SaveChangesAsync(ct);

        var alwaysFailing = new CountingHandler("consumer.poison", (_, _) =>
            throw new TimeoutException("Dépendance indisponible"));

        var dispatcher = new OutboxDispatcher<TestActivityDbContext>(
            db, [alwaysFailing], opts, clock, NullLogger<OutboxDispatcher<TestActivityDbContext>>.Instance);

        var run1 = await dispatcher.DispatchBatchAsync(ct);
        Assert.Equal(new OutboxDispatchResult(Published: 0, Failed: 1, DeadLettered: 0), run1);

        clock.Advance(TimeSpan.FromSeconds(5));
        var run2 = await dispatcher.DispatchBatchAsync(ct);
        Assert.Equal(new OutboxDispatchResult(Published: 0, Failed: 0, DeadLettered: 1), run2);

        clock.Advance(TimeSpan.FromMinutes(10));
        var run3 = await dispatcher.DispatchBatchAsync(ct);
        Assert.Equal(new OutboxDispatchResult(Published: 0, Failed: 0, DeadLettered: 0), run3);

        var msg = await db.OutboxMessages.SingleAsync(ct);
        Assert.Null(msg.PublishedAt);
        Assert.NotNull(msg.DeadLetteredAt);
        Assert.Equal(2, msg.Attempts);
        Assert.Contains("consumer.poison", msg.LastError);
    }

    [Theory]
    [InlineData("""{"password":"secret"}""")]
    [InlineData("""{"apiKey":"sk-12345"}""")]
    [InlineData("""{"prompt":"explique la dérivée"}""")]
    [InlineData("""{"responseText":"voici la réponse"}""")]
    [InlineData("""{"nested":{"refresh_token":"tok"}}""")]
    public void PayloadGuardRejectsSecretsAndPromptContents(string forbiddenJson)
    {
        Assert.Throws<InvalidOperationException>(() => ActivityPayloadGuard.ValidateJson(forbiddenJson));
    }

    [Theory]
    [InlineData("user.logged_in.v1", true, 1)]
    [InlineData("model.usage.recorded.v2", true, 2)]
    [InlineData("user.logged_in", false, 0)]
    [InlineData("User.LoggedIn.v1", false, 0)]
    [InlineData("user.logged_in.v0", false, 0)]
    [InlineData("", false, 0)]
    public void EventTypeValidationRequiresVersionedName(string eventType, bool expectedValid, int expectedVersion)
    {
        var valid = ActivityEventTypes.TryParseVersion(eventType, out var version);
        Assert.Equal(expectedValid, valid);
        Assert.Equal(expectedVersion, version);
    }

    [Fact]
    public async Task DisabledOutboxFeatureFlagStagesNothingAndDispatchesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = CreateDb();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var opts = Options.Create(new OutboxOptions { Enabled = false, ProducerName = "user-service" });

        var writer = new EfOutboxWriter<TestActivityDbContext>(db, opts, clock);
        var staged = writer.Stage(ActivityEventTypes.UserLoggedInV1, "User", "u-1", new { method = "local" });
        await db.SaveChangesAsync(ct);

        Assert.Null(staged);
        Assert.Empty(await db.OutboxMessages.ToListAsync(ct));
    }

    [Fact]
    public void OutboxCapturesCurrentOtelTraceId()
    {
        using var db = CreateDb();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var opts = Options.Create(new OutboxOptions { Enabled = true, ProducerName = "user-service" });
        var writer = new EfOutboxWriter<TestActivityDbContext>(db, opts, clock);

        using var activity = new System.Diagnostics.Activity("test-http-request");
        activity.Start();

        var staged = writer.Stage(ActivityEventTypes.UserLoggedInV1, "User", "u-1", new { method = "local" });

        Assert.NotNull(staged);
        Assert.Equal(activity.TraceId.ToString(), staged.TraceId);
    }

    [Fact]
    public void OptionsValidatorRejectsInvalidConfiguration()
    {
        var validator = new OutboxOptionsValidator();
        var bad = validator.Validate(null, new OutboxOptions
        {
            ProducerName = "",
            BatchSize = 0,
            PollIntervalMilliseconds = 10,
            MaxAttempts = 0,
            BaseRetryDelaySeconds = -1
        });

        Assert.True(bad.Failed);
        Assert.Equal(5, bad.Failures!.Count());
    }

    [Fact]
    public void CorrelationIdPreservesSafeIncomingHeaderAndRejectsUnsafeCharacters()
    {
        var valid = GPOE26.ServiceDefaults.Observability.CorrelationIdStartupFilter
            .ResolveCorrelationId("req-abc_123.45", "trace-xyz", "fallback");
        Assert.Equal("req-abc_123.45", valid);

        var sanitized = GPOE26.ServiceDefaults.Observability.CorrelationIdStartupFilter
            .ResolveCorrelationId("bad\r\nheader", "trace-xyz", "fallback");
        Assert.Equal("trace-xyz", sanitized);

        var fallbackUsed = GPOE26.ServiceDefaults.Observability.CorrelationIdStartupFilter
            .ResolveCorrelationId(null, null, "http-trace-1");
        Assert.Equal("http-trace-1", fallbackUsed);
    }

    [Fact]
    public void FeatureFlagsDefaultToSafeCoexistenceMode()
    {
        var flags = new GPOE26.ServiceDefaults.Features.V2FeatureFlags();
        Assert.True(flags.ActivityOutbox);
        Assert.False(flags.IdentityV2);
        Assert.False(flags.IdentityOAuth);
        Assert.False(flags.IdentityBffSession);
        Assert.False(flags.ModelsGateway);
        Assert.False(flags.ModelsByok);
        Assert.False(flags.AgentsCloudExecution);
        Assert.False(flags.Analytics);
    }

    [Theory]
    [InlineData("/auth/login", "legacy.auth.login")]
    [InlineData("/auth/register", "legacy.auth.register")]
    [InlineData("/auth/refresh", "legacy.auth.refresh")]
    [InlineData("/chat/draft", "legacy.chat.draft")]
    [InlineData("/api/v1/auth/login", null)]
    [InlineData("/api/v1/models", null)]
    public void LegacyRouteClassifierTracksOnlyLegacyPathsForDecommissionMetrics(string path, string? expected)
    {
        var classified = GPOE26.ServiceDefaults.Observability.LegacyRouteUsageStartupFilter.ClassifyLegacyRoute(path);
        Assert.Equal(expected, classified);
    }
}
