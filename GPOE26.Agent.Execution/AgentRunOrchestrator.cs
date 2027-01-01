using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GPOE26.ActivityEvents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace GPOE26.Agent.Execution;

public sealed class AgentExecutionOptions
{
    public const string SectionName = "Agents:Execution";

    public int LeaseDurationSeconds { get; set; } = 60;
    public int DefaultRunTimeoutMinutes { get; set; } = 15;
    public int DefaultApprovalTimeoutMinutes { get; set; } = 10;
    public int DefaultMaxAttempts { get; set; } = 3;
    public int WorkerPollIntervalMilliseconds { get; set; } = 1000;
}

public sealed record SubmitAgentRunCommand(
    Guid UserId,
    Guid? WorkspaceId,
    AgentRuntimeKind Runtime,
    string ProfileId,
    string InputJson,
    string IdempotencyKey,
    string? ConfigJson = null,
    int? TimeoutMinutes = null);

public sealed record ClaimedAgentRun(AgentRunRecord Run, long FencingToken);

public interface IJobQueue
{
    Task<ClaimedAgentRun?> TryClaimNextAsync(string workerId, CancellationToken ct = default);
    Task<bool> RenewHeartbeatAsync(Guid runId, string workerId, long fencingToken, CancellationToken ct = default);
    Task<int> ReclaimExpiredLeasesAsync(CancellationToken ct = default);
}

/// <summary>
/// Orchestrateur persistant de runs d'agents + file de travaux PostgreSQL (FOR UPDATE SKIP LOCKED),
/// leases avec FencingToken, approbations expirables avec empreinte des arguments et événements Outbox.
/// </summary>
public sealed class AgentRunOrchestrator<TDbContext>(
    TDbContext db,
    IOutboxWriter outbox,
    IOptions<AgentExecutionOptions> options,
    TimeProvider timeProvider) : IJobQueue
    where TDbContext : DbContext, IAgentExecutionDbContext
{
    public async Task<(AgentRunRecord Run, bool Created)> SubmitRunAsync(
        SubmitAgentRunCommand cmd,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cmd.IdempotencyKey))
            throw new AgentExecutionException("missing_idempotency_key", "L'en-tête Idempotency-Key est obligatoire.", 400);
        if (string.IsNullOrWhiteSpace(cmd.ProfileId))
            throw new AgentExecutionException("missing_profile", "Le profil d'agent est requis.", 400);

        var idempotencyKey = cmd.IdempotencyKey.Trim();
        var existing = await db.AgentRuns
            .FirstOrDefaultAsync(r => r.UserId == cmd.UserId && r.IdempotencyKey == idempotencyKey, ct);
        if (existing is not null)
            return (existing, false);

        var now = timeProvider.GetUtcNow();
        var timeoutMinutes = Math.Clamp(cmd.TimeoutMinutes ?? options.Value.DefaultRunTimeoutMinutes, 1, 120);

        var run = new AgentRunRecord
        {
            Id = Guid.CreateVersion7(),
            UserId = cmd.UserId,
            WorkspaceId = cmd.WorkspaceId,
            Runtime = cmd.Runtime,
            ProfileId = cmd.ProfileId.Trim(),
            Status = AgentRunStatus.Queued,
            InputJson = string.IsNullOrWhiteSpace(cmd.InputJson) ? "{}" : cmd.InputJson,
            ConfigJson = string.IsNullOrWhiteSpace(cmd.ConfigJson) ? "{}" : cmd.ConfigJson,
            IdempotencyKey = idempotencyKey,
            Attempt = 0,
            MaxAttempts = options.Value.DefaultMaxAttempts,
            CreatedAt = now,
            QueuedAt = now,
            TimeoutAt = now.AddMinutes(timeoutMinutes),
            TraceId = Activity.Current?.TraceId.ToString()
        };

        db.AgentRuns.Add(run);
        await AppendEventInternalAsync(run.Id, "run.queued", new { runtime = run.Runtime.ToString(), profileId = run.ProfileId }, now, ct);
        await db.SaveChangesAsync(ct);

        return (run, true);
    }

    public async Task<ClaimedAgentRun?> TryClaimNextAsync(string workerId, CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();
        var leaseExpires = now.AddSeconds(options.Value.LeaseDurationSeconds);

        AgentRunRecord? candidate;
        if (db.Database.IsRelational())
        {
            // Acquisition atomique PostgreSQL via FOR UPDATE SKIP LOCKED (ADR-0009)
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            candidate = await db.AgentRuns
                .FromSqlRaw(
                    """
                    SELECT * FROM "agents"."AgentRuns"
                    WHERE "Status" = 'Queued' AND "CancelRequestedAt" IS NULL
                    ORDER BY "QueuedAt" ASC
                    FOR UPDATE SKIP LOCKED
                    LIMIT 1
                    """)
                .FirstOrDefaultAsync(ct);

            if (candidate is null)
            {
                await tx.RollbackAsync(ct);
                return null;
            }

            ClaimRun(candidate, workerId, now, leaseExpires);
            await AppendEventInternalAsync(candidate.Id, "run.claimed", new { workerId, attempt = candidate.Attempt, fencingToken = candidate.FencingToken }, now, ct);
            outbox.Stage(
                ActivityEventTypes.AgentRunStartedV1,
                "AgentRun",
                candidate.Id.ToString(),
                new { runtime = candidate.Runtime.ToString(), profileId = candidate.ProfileId, attempt = candidate.Attempt },
                userId: candidate.UserId,
                workspaceId: candidate.WorkspaceId,
                agentRunId: candidate.Id);

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new ClaimedAgentRun(candidate, candidate.FencingToken);
        }

        // Chemin InMemory pour tests unitaires et d'injection de panne
        candidate = await db.AgentRuns
            .Where(r => r.Status == AgentRunStatus.Queued && r.CancelRequestedAt == null)
            .OrderBy(r => r.QueuedAt)
            .FirstOrDefaultAsync(ct);

        if (candidate is null)
            return null;

        ClaimRun(candidate, workerId, now, leaseExpires);
        await AppendEventInternalAsync(candidate.Id, "run.claimed", new { workerId, attempt = candidate.Attempt, fencingToken = candidate.FencingToken }, now, ct);
        outbox.Stage(
            ActivityEventTypes.AgentRunStartedV1,
            "AgentRun",
            candidate.Id.ToString(),
            new { runtime = candidate.Runtime.ToString(), profileId = candidate.ProfileId, attempt = candidate.Attempt },
            userId: candidate.UserId,
            workspaceId: candidate.WorkspaceId,
            agentRunId: candidate.Id);
        await db.SaveChangesAsync(ct);
        return new ClaimedAgentRun(candidate, candidate.FencingToken);
    }

    public async Task<bool> RenewHeartbeatAsync(Guid runId, string workerId, long fencingToken, CancellationToken ct = default)
    {
        var run = await db.AgentRuns.FirstOrDefaultAsync(r => r.Id == runId, ct);
        if (run is null || AgentRunStateMachine.IsTerminal(run.Status))
            return false;

        if (!string.Equals(run.LeaseOwner, workerId, StringComparison.Ordinal) || run.FencingToken != fencingToken)
            return false;

        var now = timeProvider.GetUtcNow();
        run.LeaseExpiresAt = now.AddSeconds(options.Value.LeaseDurationSeconds);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<int> ReclaimExpiredLeasesAsync(CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();

        // 1) Expiration des runs ayant dépassé leur TimeoutAt global
        var timedOutRuns = await db.AgentRuns
            .Where(r =>
                (r.Status == AgentRunStatus.Queued || r.Status == AgentRunStatus.Provisioning || r.Status == AgentRunStatus.Running || r.Status == AgentRunStatus.WaitingForApproval) &&
                r.TimeoutAt <= now)
            .ToListAsync(ct);

        foreach (var run in timedOutRuns)
        {
            AgentRunStateMachine.EnsureValidTransition(run.Status, AgentRunStatus.TimedOut);
            run.Status = AgentRunStatus.TimedOut;
            run.EndedAt = now;
            run.LeaseOwner = null;
            run.LeaseExpiresAt = null;
            run.LastError = "Durée maximale d'exécution dépassée (TimedOut).";
            await AppendEventInternalAsync(run.Id, "run.timed_out", new { timeoutAt = run.TimeoutAt }, now, ct);
            outbox.Stage(
                ActivityEventTypes.AgentRunFailedV1,
                "AgentRun",
                run.Id.ToString(),
                new { runtime = run.Runtime.ToString(), reason = "timed_out" },
                userId: run.UserId,
                workspaceId: run.WorkspaceId,
                agentRunId: run.Id);
        }

        // 2) Reprise des runs actifs dont le bail worker a expiré (coupure worker)
        var staleLeases = await db.AgentRuns
            .Where(r =>
                (r.Status == AgentRunStatus.Provisioning || r.Status == AgentRunStatus.Running) &&
                r.LeaseExpiresAt != null &&
                r.LeaseExpiresAt <= now)
            .ToListAsync(ct);

        var reclaimed = 0;
        foreach (var run in staleLeases)
        {
            if (run.Attempt >= run.MaxAttempts)
            {
                AgentRunStateMachine.EnsureValidTransition(run.Status, AgentRunStatus.Failed);
                run.Status = AgentRunStatus.Failed;
                run.EndedAt = now;
                run.LeaseOwner = null;
                run.LeaseExpiresAt = null;
                run.LastError = $"Nombre maximal de tentatives atteint ({run.MaxAttempts}) après expiration de bail worker.";
                await AppendEventInternalAsync(run.Id, "run.failed", new { reason = "max_attempts_exceeded" }, now, ct);
                outbox.Stage(
                    ActivityEventTypes.AgentRunFailedV1,
                    "AgentRun",
                    run.Id.ToString(),
                    new { runtime = run.Runtime.ToString(), reason = "max_attempts_exceeded" },
                    userId: run.UserId,
                    workspaceId: run.WorkspaceId,
                    agentRunId: run.Id);
            }
            else
            {
                AgentRunStateMachine.EnsureValidTransition(run.Status, AgentRunStatus.Queued);
                run.Status = AgentRunStatus.Queued;
                run.LeaseOwner = null;
                run.LeaseExpiresAt = null;
                run.QueuedAt = now;
                await AppendEventInternalAsync(run.Id, "run.lease_reclaimed", new { attempt = run.Attempt }, now, ct);
            }
            reclaimed++;
        }

        if (timedOutRuns.Count > 0 || reclaimed > 0)
            await db.SaveChangesAsync(ct);

        return reclaimed + timedOutRuns.Count;
    }

    public async Task MarkRunningAsync(Guid runId, string workerId, long fencingToken, CancellationToken ct = default)
    {
        var run = await RequireLeasedRunAsync(runId, workerId, fencingToken, ct);
        AgentRunStateMachine.EnsureValidTransition(run.Status, AgentRunStatus.Running);
        var now = timeProvider.GetUtcNow();
        run.Status = AgentRunStatus.Running;
        run.StartedAt ??= now;
        await AppendEventInternalAsync(run.Id, "run.running", new { workerId }, now, ct);
        await db.SaveChangesAsync(ct);
    }

    public async Task<AgentRunEventRecord> AppendEventAsync(Guid runId, string eventType, object payload, CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();
        var ev = await AppendEventInternalAsync(runId, eventType, payload, now, ct);
        await db.SaveChangesAsync(ct);
        return ev;
    }

    public async Task<AgentRunApprovalRecord> RequestApprovalAsync(
        Guid runId,
        string workerId,
        long fencingToken,
        string toolCallId,
        string toolName,
        string serializedArguments,
        CancellationToken ct = default)
    {
        var run = await RequireLeasedRunAsync(runId, workerId, fencingToken, ct);
        AgentRunStateMachine.EnsureValidTransition(run.Status, AgentRunStatus.WaitingForApproval);

        var now = timeProvider.GetUtcNow();
        var approval = new AgentRunApprovalRecord
        {
            Id = Guid.CreateVersion7(),
            RunId = run.Id,
            ToolCallId = toolCallId,
            ToolName = toolName,
            ArgsHash = ComputeSha256Hex(serializedArguments),
            RequestedAt = now,
            ExpiresAt = now.AddMinutes(options.Value.DefaultApprovalTimeoutMinutes),
            Decision = ApprovalDecision.Pending
        };

        run.Status = AgentRunStatus.WaitingForApproval;
        run.LeaseOwner = null;
        run.LeaseExpiresAt = null;

        db.AgentRunApprovals.Add(approval);
        await AppendEventInternalAsync(run.Id, "run.waiting_approval", new { approvalId = approval.Id, toolName, argsHash = approval.ArgsHash, expiresAt = approval.ExpiresAt }, now, ct);
        outbox.Stage(
            ActivityEventTypes.AgentRunWaitingApprovalV1,
            "AgentRun",
            run.Id.ToString(),
            new { toolName, approvalId = approval.Id },
            userId: run.UserId,
            workspaceId: run.WorkspaceId,
            agentRunId: run.Id);

        await db.SaveChangesAsync(ct);
        return approval;
    }

    public async Task<AgentRunApprovalRecord> DecideApprovalAsync(
        Guid runId,
        Guid approvalId,
        Guid decidingUserId,
        bool approve,
        string? expectedArgsHash,
        string? comment = null,
        CancellationToken ct = default)
    {
        var run = await db.AgentRuns.FirstOrDefaultAsync(r => r.Id == runId, ct)
            ?? throw new AgentExecutionException("run_not_found", "Exécution introuvable.", 404);

        if (run.UserId != decidingUserId)
            throw new AgentExecutionException("forbidden", "Seul le propriétaire du run peut statuer sur cette approbation.", 403);

        var approval = await db.AgentRunApprovals.FirstOrDefaultAsync(a => a.Id == approvalId && a.RunId == runId, ct)
            ?? throw new AgentExecutionException("approval_not_found", "Demande d'approbation introuvable.", 404);

        if (approval.Decision != ApprovalDecision.Pending)
            throw new AgentExecutionException("approval_already_decided", "Cette approbation a déjà reçu une décision.", 409);

        if (!string.IsNullOrWhiteSpace(expectedArgsHash) &&
            !string.Equals(approval.ArgsHash, expectedArgsHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new AgentExecutionException("approval_args_mismatch", "L'empreinte des arguments ne correspond pas à la demande initiale.", 409);
        }

        var now = timeProvider.GetUtcNow();

        // Règle de sécurité non négociable : une approbation expirée vaut toujours refus (Expired)
        if (approval.ExpiresAt <= now)
        {
            approval.Decision = ApprovalDecision.Expired;
            approval.DecidedByUserId = decidingUserId;
            approval.DecidedAt = now;
            approval.Comment = "Expirée (refus par défaut).";

            if (run.Status == AgentRunStatus.WaitingForApproval)
            {
                AgentRunStateMachine.EnsureValidTransition(run.Status, AgentRunStatus.Failed);
                run.Status = AgentRunStatus.Failed;
                run.EndedAt = now;
                run.LastError = "Approbation d'outil expirée (refus par défaut).";
                await AppendEventInternalAsync(run.Id, "run.approval_expired", new { approvalId = approval.Id }, now, ct);
            }

            await db.SaveChangesAsync(ct);
            return approval;
        }

        approval.Decision = approve ? ApprovalDecision.Approved : ApprovalDecision.Denied;
        approval.DecidedByUserId = decidingUserId;
        approval.DecidedAt = now;
        approval.Comment = comment;

        if (approve)
        {
            AgentRunStateMachine.EnsureValidTransition(run.Status, AgentRunStatus.Queued);
            run.Status = AgentRunStatus.Queued;
            run.QueuedAt = now;
            await AppendEventInternalAsync(run.Id, "run.approved_resumed", new { approvalId = approval.Id, toolName = approval.ToolName }, now, ct);
        }
        else
        {
            AgentRunStateMachine.EnsureValidTransition(run.Status, AgentRunStatus.Cancelled);
            run.Status = AgentRunStatus.Cancelled;
            run.EndedAt = now;
            run.LastError = "Action refusée par l'utilisateur.";
            await AppendEventInternalAsync(run.Id, "run.approval_denied", new { approvalId = approval.Id, toolName = approval.ToolName }, now, ct);
            outbox.Stage(
                ActivityEventTypes.AgentRunCancelledV1,
                "AgentRun",
                run.Id.ToString(),
                new { runtime = run.Runtime.ToString(), reason = "approval_denied" },
                userId: run.UserId,
                workspaceId: run.WorkspaceId,
                agentRunId: run.Id);
        }

        await db.SaveChangesAsync(ct);
        return approval;
    }

    public async Task CompleteRunAsync(Guid runId, string workerId, long fencingToken, string? resultSummary, CancellationToken ct = default)
    {
        var run = await RequireLeasedRunAsync(runId, workerId, fencingToken, ct);
        AgentRunStateMachine.EnsureValidTransition(run.Status, AgentRunStatus.Completed);

        var now = timeProvider.GetUtcNow();
        run.Status = AgentRunStatus.Completed;
        run.EndedAt = now;
        run.LeaseOwner = null;
        run.LeaseExpiresAt = null;
        run.ResultSummary = resultSummary;

        await AppendEventInternalAsync(run.Id, "run.completed", new { status = "Completed" }, now, ct);
        outbox.Stage(
            ActivityEventTypes.AgentRunCompletedV1,
            "AgentRun",
            run.Id.ToString(),
            new { runtime = run.Runtime.ToString(), profileId = run.ProfileId, attempts = run.Attempt },
            userId: run.UserId,
            workspaceId: run.WorkspaceId,
            agentRunId: run.Id);

        await db.SaveChangesAsync(ct);
    }

    public async Task FailRunAsync(Guid runId, string workerId, long fencingToken, string errorMessage, CancellationToken ct = default)
    {
        var run = await RequireLeasedRunAsync(runId, workerId, fencingToken, ct);
        AgentRunStateMachine.EnsureValidTransition(run.Status, AgentRunStatus.Failed);

        var now = timeProvider.GetUtcNow();
        run.Status = AgentRunStatus.Failed;
        run.EndedAt = now;
        run.LeaseOwner = null;
        run.LeaseExpiresAt = null;
        run.LastError = errorMessage.Length <= 1024 ? errorMessage : errorMessage[..1024];

        await AppendEventInternalAsync(run.Id, "run.failed", new { reason = "execution_error" }, now, ct);
        outbox.Stage(
            ActivityEventTypes.AgentRunFailedV1,
            "AgentRun",
            run.Id.ToString(),
            new { runtime = run.Runtime.ToString(), profileId = run.ProfileId },
            userId: run.UserId,
            workspaceId: run.WorkspaceId,
            agentRunId: run.Id);

        await db.SaveChangesAsync(ct);
    }

    public async Task<AgentRunRecord> CancelRunAsync(Guid runId, Guid userId, CancellationToken ct = default)
    {
        var run = await db.AgentRuns.FirstOrDefaultAsync(r => r.Id == runId, ct)
            ?? throw new AgentExecutionException("run_not_found", "Exécution introuvable.", 404);

        if (run.UserId != userId)
            throw new AgentExecutionException("forbidden", "Accès interdit à cette exécution.", 403);

        if (AgentRunStateMachine.IsTerminal(run.Status))
            return run;

        var now = timeProvider.GetUtcNow();
        run.CancelRequestedAt = now;
        AgentRunStateMachine.EnsureValidTransition(run.Status, AgentRunStatus.Cancelled);
        run.Status = AgentRunStatus.Cancelled;
        run.EndedAt = now;
        run.LeaseOwner = null;
        run.LeaseExpiresAt = null;

        await AppendEventInternalAsync(run.Id, "run.cancelled", new { requestedBy = "user" }, now, ct);
        outbox.Stage(
            ActivityEventTypes.AgentRunCancelledV1,
            "AgentRun",
            run.Id.ToString(),
            new { runtime = run.Runtime.ToString(), reason = "user_cancelled" },
            userId: run.UserId,
            workspaceId: run.WorkspaceId,
            agentRunId: run.Id);

        await db.SaveChangesAsync(ct);
        return run;
    }

    public static string ComputeSha256Hex(string text)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexStringLower(hash);
    }

    private static void ClaimRun(AgentRunRecord run, string workerId, DateTimeOffset now, DateTimeOffset leaseExpires)
    {
        AgentRunStateMachine.EnsureValidTransition(run.Status, AgentRunStatus.Provisioning);
        run.Status = AgentRunStatus.Provisioning;
        run.Attempt += 1;
        run.FencingToken += 1;
        run.LeaseOwner = workerId;
        run.LeaseExpiresAt = leaseExpires;
    }

    private async Task<AgentRunRecord> RequireLeasedRunAsync(Guid runId, string workerId, long fencingToken, CancellationToken ct)
    {
        var run = await db.AgentRuns.FirstOrDefaultAsync(r => r.Id == runId, ct)
            ?? throw new AgentExecutionException("run_not_found", "Exécution introuvable.", 404);

        if (!string.Equals(run.LeaseOwner, workerId, StringComparison.Ordinal) || run.FencingToken != fencingToken)
        {
            throw new AgentExecutionException(
                "stale_worker_lease",
                "Le bail worker ou le FencingToken est obsolète (le run a été repris par un autre worker).",
                409);
        }

        return run;
    }

    private async Task<AgentRunEventRecord> AppendEventInternalAsync(
        Guid runId,
        string eventType,
        object payload,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var maxSeq = await db.AgentRunEvents
            .Where(e => e.RunId == runId)
            .Select(e => (long?)e.Seq)
            .MaxAsync(ct) ?? 0;

        var record = new AgentRunEventRecord
        {
            Id = Guid.CreateVersion7(),
            RunId = runId,
            Seq = maxSeq + 1,
            EventType = eventType,
            PayloadJson = JsonSerializer.Serialize(payload),
            OccurredAt = now
        };
        db.AgentRunEvents.Add(record);
        return record;
    }
}

public static class AgentExecutionServiceCollectionExtensions
{
    public static IServiceCollection AddAgentExecution<TDbContext>(
        this IServiceCollection services,
        IConfiguration configuration)
        where TDbContext : DbContext, IAgentExecutionDbContext
    {
        services.TryAddSingleton(TimeProvider.System);
        var section = configuration.GetSection(AgentExecutionOptions.SectionName);
        services.AddOptions<AgentExecutionOptions>()
            .Configure(opts =>
            {
                if (int.TryParse(section["LeaseDurationSeconds"], out var lease)) opts.LeaseDurationSeconds = lease;
                if (int.TryParse(section["DefaultRunTimeoutMinutes"], out var timeout)) opts.DefaultRunTimeoutMinutes = timeout;
                if (int.TryParse(section["DefaultApprovalTimeoutMinutes"], out var appTimeout)) opts.DefaultApprovalTimeoutMinutes = appTimeout;
                if (int.TryParse(section["DefaultMaxAttempts"], out var attempts)) opts.DefaultMaxAttempts = attempts;
                if (int.TryParse(section["WorkerPollIntervalMilliseconds"], out var poll)) opts.WorkerPollIntervalMilliseconds = poll;
            })
            .ValidateOnStart();

        services.AddScoped<AgentRunOrchestrator<TDbContext>>();
        services.AddScoped<IJobQueue>(sp => sp.GetRequiredService<AgentRunOrchestrator<TDbContext>>());
        return services;
    }
}
