using GPOE26.ActivityEvents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using User.Data;
using User.Model;

namespace User.Tests;

[Collection(nameof(PostgresCollection))]
public sealed class ActivityOutboxPostgresTests(PostgresFixture pg)
{
    [Fact]
    public async Task UserSchemaAndOutboxEndToEndPersistAndProjectExactlyOnceInPostgres()
    {
        var ct = TestContext.Current.CancellationToken;

        // Vérifie que UserSchema.EnsureAsync est idempotent sur les tables activity.*
        await using (var schemaDb = pg.NewContext())
        {
            await UserSchema.EnsureAsync(schemaDb);
        }

        var user = PostgresFixture.NewUser("outbox-slice", UserRole.Student);
        var opts = Options.Create(new OutboxOptions
        {
            Enabled = true,
            ProducerName = "user-service",
            BatchSize = 50,
            MaxAttempts = 3,
            BaseRetryDelaySeconds = 1
        });

        Guid eventId;
        await using (var writeDb = pg.NewContext())
        {
            var writer = new EfOutboxWriter<UserContext>(writeDb, opts, TimeProvider.System);
            writeDb.AppUsers.Add(user);

            var staged = writer.Stage(
                eventType: ActivityEventTypes.UserRegisteredV1,
                aggregateType: "User",
                aggregateId: user.Id.ToString(),
                payload: new { method = "local", role = user.Role.ToString(), hasEmail = true },
                userId: user.Id);

            Assert.NotNull(staged);
            eventId = staged.Id;

            // Transaction unique : AppUser + activity.OutboxMessages commités ensemble
            await writeDb.SaveChangesAsync(ct);
        }

        await using (var dispatchDb = pg.NewContext())
        {
            var projection = new ActivityEventProjectionHandler<UserContext>(dispatchDb, TimeProvider.System);
            var dispatcher = new OutboxDispatcher<UserContext>(
                dispatchDb,
                [projection],
                opts,
                TimeProvider.System,
                NullLogger<OutboxDispatcher<UserContext>>.Instance);

            var first = await dispatcher.DispatchBatchAsync(ct);
            var second = await dispatcher.DispatchBatchAsync(ct);

            Assert.True(first.Published >= 1);
            Assert.Equal(0, first.Failed);
            Assert.Equal(0, first.DeadLettered);
            Assert.Equal(0, second.Published);

            var outboxRow = await dispatchDb.OutboxMessages
                .AsNoTracking()
                .SingleAsync(m => m.Id == eventId, ct);
            Assert.NotNull(outboxRow.PublishedAt);
            Assert.Null(outboxRow.DeadLetteredAt);

            var projected = await dispatchDb.ActivityEvents
                .AsNoTracking()
                .SingleAsync(e => e.EventId == eventId, ct);
            Assert.Equal(ActivityEventTypes.UserRegisteredV1, projected.EventType);
            Assert.Equal("user-service", projected.Producer);
            Assert.Equal(user.Id, projected.UserId);

            var processedCount = await dispatchDb.ProcessedActivityEvents
                .AsNoTracking()
                .CountAsync(p => p.EventId == eventId, ct);
            Assert.Equal(1, processedCount);
        }
    }
}
