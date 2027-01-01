using GPOE26.ActivityEvents;
using GPOE26.Agent.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GPOE26.Tests;

public sealed class AgentExecutionTests
{
    private sealed class TestAgentsDbContext(DbContextOptions<TestAgentsDbContext> options)
        : DbContext(options), IAgentExecutionDbContext, IActivityOutboxDbContext
    {
        public DbSet<AgentRunRecord> AgentRuns => Set<AgentRunRecord>();
        public DbSet<AgentRunEventRecord> AgentRunEvents => Set<AgentRunEventRecord>();
        public DbSet<AgentRunApprovalRecord> AgentRunApprovals => Set<AgentRunApprovalRecord>();
        public DbSet<AgentRunArtifactRecord> AgentRunArtifacts => Set<AgentRunArtifactRecord>();
        public DbSet<AgentRuntimeProfileRecord> AgentRuntimeProfiles => Set<AgentRuntimeProfileRecord>();
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
        public DbSet<ProcessedActivityEvent> ProcessedActivityEvents => Set<ProcessedActivityEvent>();
        public DbSet<ActivityEventRecord> ActivityEvents => Set<ActivityEventRecord>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureActivityOutbox();
            modelBuilder.ConfigureAgentExecution();
        }
    }

    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private static (TestAgentsDbContext Db, FakeClock Clock, AgentRunOrchestrator<TestAgentsDbContext> Orchestrator)
        CreateHarness(AgentExecutionOptions? opts = null)
    {
        var dbOpts = new DbContextOptionsBuilder<TestAgentsDbContext>()
            .UseInMemoryDatabase($"agent-exec-{Guid.NewGuid():N}")
            .Options;
        var db = new TestAgentsDbContext(dbOpts);
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 31, 18, 0, 0, TimeSpan.Zero));
        var outbox = new EfOutboxWriter<TestAgentsDbContext>(
            db, Options.Create(new OutboxOptions { Enabled = true, ProducerName = "agent-exec" }), clock);
        var execOpts = Options.Create(opts ?? new AgentExecutionOptions
        {
            LeaseDurationSeconds = 30,
            DefaultRunTimeoutMinutes = 10,
            DefaultApprovalTimeoutMinutes = 5,
            DefaultMaxAttempts = 3
        });

        var orchestrator = new AgentRunOrchestrator<TestAgentsDbContext>(db, outbox, execOpts, clock);
        return (db, clock, orchestrator);
    }

    [Fact]
    public void StateMachineEnforcesValidTransitionsAndImmutableTerminals()
    {
        Assert.True(AgentRunStateMachine.CanTransition(AgentRunStatus.Pending, AgentRunStatus.Queued));
        Assert.True(AgentRunStateMachine.CanTransition(AgentRunStatus.Queued, AgentRunStatus.Provisioning));
        Assert.True(AgentRunStateMachine.CanTransition(AgentRunStatus.Provisioning, AgentRunStatus.Running));
        Assert.True(AgentRunStateMachine.CanTransition(AgentRunStatus.Running, AgentRunStatus.WaitingForApproval));
        Assert.True(AgentRunStateMachine.CanTransition(AgentRunStatus.WaitingForApproval, AgentRunStatus.Queued));
        Assert.True(AgentRunStateMachine.CanTransition(AgentRunStatus.Running, AgentRunStatus.Completed));

        Assert.False(AgentRunStateMachine.CanTransition(AgentRunStatus.Completed, AgentRunStatus.Running));
        Assert.False(AgentRunStateMachine.CanTransition(AgentRunStatus.Cancelled, AgentRunStatus.Queued));
        Assert.False(AgentRunStateMachine.CanTransition(AgentRunStatus.Failed, AgentRunStatus.Running));
        Assert.False(AgentRunStateMachine.CanTransition(AgentRunStatus.TimedOut, AgentRunStatus.Queued));
    }

    [Fact]
    public async Task SubmitRunEnforcesIdempotencyKeyPerUser()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, _, orchestrator) = CreateHarness();
        await using var _ = db;

        var userId = Guid.CreateVersion7();
        var cmd = new SubmitAgentRunCommand(userId, null, AgentRuntimeKind.Maf, "study-tutor", """{"prompt":"Explique les limites"}""", "idem-key-1");

        var (first, created1) = await orchestrator.SubmitRunAsync(cmd, ct);
        var (second, created2) = await orchestrator.SubmitRunAsync(cmd, ct);

        Assert.True(created1);
        Assert.False(created2);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(1, await db.AgentRuns.CountAsync(ct));
    }

    [Fact]
    public async Task CrashedWorkerLeaseIsReclaimedAndStaleFencingTokenIsRejected()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, clock, orchestrator) = CreateHarness();
        await using var _ = db;

        var userId = Guid.CreateVersion7();
        var (run, _) = await orchestrator.SubmitRunAsync(
            new SubmitAgentRunCommand(userId, null, AgentRuntimeKind.Maf, "pdf-structurer", """{"courseId":"c1"}""", "crash-recovery-1"), ct);

        // Worker A acquiert le run (FencingToken = 1) et démarre
        var claimA = await orchestrator.TryClaimNextAsync("worker-A", ct);
        Assert.NotNull(claimA);
        Assert.Equal(1, claimA.FencingToken);
        await orchestrator.MarkRunningAsync(run.Id, "worker-A", claimA.FencingToken, ct);

        // Worker A tombe en panne : 35s s'écoulent (> bail de 30s)
        clock.Advance(TimeSpan.FromSeconds(35));
        var reclaimed = await orchestrator.ReclaimExpiredLeasesAsync(ct);
        Assert.Equal(1, reclaimed);

        // Worker B reprend le run (FencingToken = 2)
        var claimB = await orchestrator.TryClaimNextAsync("worker-B", ct);
        Assert.NotNull(claimB);
        Assert.Equal(2, claimB.FencingToken);
        Assert.Equal(2, claimB.Run.Attempt);
        await orchestrator.MarkRunningAsync(run.Id, "worker-B", claimB.FencingToken, ct);

        // Worker A revient tardivement avec son ancien FencingToken = 1 -> rejeté !
        Assert.False(await orchestrator.RenewHeartbeatAsync(run.Id, "worker-A", claimA.FencingToken, ct));
        var staleEx = await Assert.ThrowsAsync<AgentExecutionException>(() =>
            orchestrator.CompleteRunAsync(run.Id, "worker-A", claimA.FencingToken, "stale", ct));
        Assert.Equal("stale_worker_lease", staleEx.Code);

        // Worker B termine légitimement le run
        await orchestrator.CompleteRunAsync(run.Id, "worker-B", claimB.FencingToken, "Structuration terminée", ct);
        var finalRun = await db.AgentRuns.SingleAsync(r => r.Id == run.Id, ct);
        Assert.Equal(AgentRunStatus.Completed, finalRun.Status);
        Assert.Contains(await db.OutboxMessages.ToListAsync(ct), m => m.EventType == ActivityEventTypes.AgentRunCompletedV1);
    }

    [Fact]
    public async Task ApprovalChecksArgsHashAndExpiresToRefusalByDefault()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, clock, orchestrator) = CreateHarness();
        await using var _ = db;

        var owner = Guid.CreateVersion7();
        var otherUser = Guid.CreateVersion7();
        var (run, _) = await orchestrator.SubmitRunAsync(
            new SubmitAgentRunCommand(owner, null, AgentRuntimeKind.Mcp, "mcp-writer", """{"task":"write"}""", "approval-1"), ct);

        var claim = await orchestrator.TryClaimNextAsync("worker-1", ct);
        Assert.NotNull(claim);
        await orchestrator.MarkRunningAsync(run.Id, "worker-1", claim.FencingToken, ct);

        var approval = await orchestrator.RequestApprovalAsync(
            run.Id, "worker-1", claim.FencingToken, "call-1", "write_note", """{"path":"notes.md"}""", ct);

        // Un autre utilisateur ne peut pas approuver (isolation multi-tenant)
        var forbidden = await Assert.ThrowsAsync<AgentExecutionException>(() =>
            orchestrator.DecideApprovalAsync(run.Id, approval.Id, otherUser, approve: true, approval.ArgsHash, ct: ct));
        Assert.Equal(403, forbidden.StatusCode);

        // Une empreinte altérée est refusée
        var mismatch = await Assert.ThrowsAsync<AgentExecutionException>(() =>
            orchestrator.DecideApprovalAsync(run.Id, approval.Id, owner, approve: true, expectedArgsHash: "deadbeef", ct: ct));
        Assert.Equal("approval_args_mismatch", mismatch.Code);

        // Après expiration (6 min > 5 min), même une tentative d'approbation vaut refus (Expired)
        clock.Advance(TimeSpan.FromMinutes(6));
        var decided = await orchestrator.DecideApprovalAsync(run.Id, approval.Id, owner, approve: true, approval.ArgsHash, ct: ct);
        Assert.Equal(ApprovalDecision.Expired, decided.Decision);

        var reloaded = await db.AgentRuns.SingleAsync(r => r.Id == run.Id, ct);
        Assert.Equal(AgentRunStatus.Failed, reloaded.Status);
    }

    [Fact]
    public async Task CancelAndTimeoutTransitionCleanlyAndEnforceOwnership()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, clock, orchestrator) = CreateHarness();
        await using var _ = db;

        var owner = Guid.CreateVersion7();
        var attacker = Guid.CreateVersion7();

        var (run1, _) = await orchestrator.SubmitRunAsync(
            new SubmitAgentRunCommand(owner, null, AgentRuntimeKind.Maf, "tutor", "{}", "cancel-key"), ct);

        var forbidden = await Assert.ThrowsAsync<AgentExecutionException>(() =>
            orchestrator.CancelRunAsync(run1.Id, attacker, ct));
        Assert.Equal(403, forbidden.StatusCode);

        var cancelled = await orchestrator.CancelRunAsync(run1.Id, owner, ct);
        Assert.Equal(AgentRunStatus.Cancelled, cancelled.Status);

        var (run2, _) = await orchestrator.SubmitRunAsync(
            new SubmitAgentRunCommand(owner, null, AgentRuntimeKind.Maf, "tutor", "{}", "timeout-key", TimeoutMinutes: 2), ct);

        clock.Advance(TimeSpan.FromMinutes(3));
        await orchestrator.ReclaimExpiredLeasesAsync(ct);

        var timedOut = await db.AgentRuns.SingleAsync(r => r.Id == run2.Id, ct);
        Assert.Equal(AgentRunStatus.TimedOut, timedOut.Status);
    }
}
