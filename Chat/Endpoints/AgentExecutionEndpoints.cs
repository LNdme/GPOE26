using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json;
using Chat.Data;
using GPOE26.Agent.Execution;
using GPOE26.Workspaces.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Chat.Endpoints;

/// <summary>
/// API d'exécution persistante d'agents (/api/v1/agent-runs/*) :
/// soumission idempotente (Idempotency-Key), liste paginée, consultation, événements polling,
/// streaming SSE avec Last-Event-ID, annulation et approbations humaines expirables.
/// </summary>
public static class AgentExecutionEndpoints
{
    public static void MapAgentExecutionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/agent-runs").WithTags("Agent Execution V2").RequireAuthorization();

        group.MapPost("", async (
            SubmitAgentRunApiRequest req,
            HttpContext http,
            ClaimsPrincipal principal,
            AgentRunOrchestrator<TutorContext> orchestrator,
            CancellationToken ct) =>
        {
            if (GetUserId(principal) is not { } userId)
                return Results.Unauthorized();

            var idempotencyKey = http.Request.Headers["Idempotency-Key"].ToString();
            if (string.IsNullOrWhiteSpace(idempotencyKey))
            {
                return Results.Problem(
                    title: "missing_idempotency_key",
                    detail: "L'en-tête HTTP 'Idempotency-Key' est obligatoire pour lancer un run d'agent.",
                    statusCode: 400);
            }

            Guid? workspaceId = principal.TryGetWorkspaceContext(out var ws) ? ws!.WorkspaceId : null;
            var inputJson = req.Input.ValueKind == JsonValueKind.Undefined ? "{}" : req.Input.GetRawText();
            var configJson = req.Config is { ValueKind: not JsonValueKind.Undefined } c ? c.GetRawText() : "{}";

            try
            {
                var (run, created) = await orchestrator.SubmitRunAsync(new SubmitAgentRunCommand(
                    UserId: userId,
                    WorkspaceId: workspaceId,
                    Runtime: req.Runtime,
                    ProfileId: req.ProfileId,
                    InputJson: inputJson,
                    IdempotencyKey: idempotencyKey,
                    ConfigJson: configJson,
                    TimeoutMinutes: req.TimeoutMinutes), ct);

                var dto = ToSummary(run);
                return created
                    ? Results.Created($"/api/v1/agent-runs/{run.Id}", dto)
                    : Results.Ok(dto);
            }
            catch (AgentExecutionException ex)
            {
                return Results.Problem(title: ex.Code, detail: ex.Message, statusCode: ex.StatusCode);
            }
        })
        .WithSummary("Soumettre un run d'agent persistant (Idempotency-Key obligatoire)");

        group.MapGet("", async (
            DateTimeOffset? cursor,
            int? limit,
            ClaimsPrincipal principal,
            TutorContext db,
            CancellationToken ct) =>
        {
            if (GetUserId(principal) is not { } userId)
                return Results.Unauthorized();

            var take = Math.Clamp(limit ?? 20, 1, 100);
            var query = db.AgentRuns.AsNoTracking().Where(r => r.UserId == userId);
            if (cursor is not null)
                query = query.Where(r => r.CreatedAt < cursor.Value);

            var items = await query
                .OrderByDescending(r => r.CreatedAt)
                .Take(take + 1)
                .ToListAsync(ct);

            var hasMore = items.Count > take;
            var page = items.Take(take).Select(ToSummary).ToArray();
            var nextCursor = hasMore ? page[^1].CreatedAt : (DateTimeOffset?)null;

            return Results.Ok(new { items = page, nextCursor });
        })
        .WithSummary("Lister les runs d'agents de l'utilisateur (pagination curseur)");

        group.MapGet("/{runId:guid}", async (
            Guid runId,
            ClaimsPrincipal principal,
            TutorContext db,
            CancellationToken ct) =>
        {
            if (GetUserId(principal) is not { } userId)
                return Results.Unauthorized();

            var run = await db.AgentRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId && r.UserId == userId, ct);
            if (run is null)
                return Results.NotFound();

            var approvals = await db.AgentRunApprovals.AsNoTracking()
                .Where(a => a.RunId == runId)
                .OrderBy(a => a.RequestedAt)
                .ToListAsync(ct);
            var artifacts = await db.AgentRunArtifacts.AsNoTracking()
                .Where(a => a.RunId == runId)
                .OrderBy(a => a.CreatedAt)
                .ToListAsync(ct);

            return Results.Ok(new { run = ToSummary(run), approvals, artifacts });
        })
        .WithSummary("Consulter un run d'agent, ses approbations et ses artefacts");

        group.MapGet("/{runId:guid}/events", async (
            Guid runId,
            long? afterSeq,
            int? limit,
            ClaimsPrincipal principal,
            TutorContext db,
            CancellationToken ct) =>
        {
            if (GetUserId(principal) is not { } userId)
                return Results.Unauthorized();

            var owns = await db.AgentRuns.AsNoTracking().AnyAsync(r => r.Id == runId && r.UserId == userId, ct);
            if (!owns)
                return Results.NotFound();

            var seq = afterSeq ?? 0;
            var take = Math.Clamp(limit ?? 100, 1, 500);

            var events = await db.AgentRunEvents.AsNoTracking()
                .Where(e => e.RunId == runId && e.Seq > seq)
                .OrderBy(e => e.Seq)
                .Take(take)
                .ToListAsync(ct);

            return Results.Ok(events);
        })
        .WithSummary("Lire les événements d'un run (polling / rattrapage par Seq)");

        group.MapGet("/{runId:guid}/stream", async (
            Guid runId,
            HttpContext http,
            ClaimsPrincipal principal,
            TutorContext db,
            CancellationToken ct) =>
        {
            if (GetUserId(principal) is not { } userId)
            {
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            var run = await db.AgentRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId && r.UserId == userId, ct);
            if (run is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var lastSeq = long.TryParse(http.Request.Headers["Last-Event-ID"].ToString(), out var parsedSeq) ? parsedSeq : 0L;

            http.Response.ContentType = "text/event-stream; charset=utf-8";
            http.Response.Headers.CacheControl = "no-cache";
            http.Response.Headers["X-Accel-Buffering"] = "no";

            while (!ct.IsCancellationRequested)
            {
                var batch = await db.AgentRunEvents.AsNoTracking()
                    .Where(e => e.RunId == runId && e.Seq > lastSeq)
                    .OrderBy(e => e.Seq)
                    .Take(50)
                    .ToListAsync(ct);

                foreach (var ev in batch)
                {
                    lastSeq = ev.Seq;
                    await http.Response.WriteAsync($"id: {ev.Seq}\nevent: {ev.EventType}\ndata: {ev.PayloadJson}\n\n", ct);
                }
                await http.Response.Body.FlushAsync(ct);

                var currentStatus = await db.AgentRuns.AsNoTracking()
                    .Where(r => r.Id == runId)
                    .Select(r => r.Status)
                    .FirstAsync(ct);

                if (AgentRunStateMachine.IsTerminal(currentStatus) && batch.Count == 0)
                    break;

                await http.Response.WriteAsync(": keep-alive\n\n", ct);
                await http.Response.Body.FlushAsync(ct);
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        })
        .WithSummary("Streaming SSE des événements d'un run avec reprise Last-Event-ID");

        group.MapPost("/{runId:guid}/cancel", async (
            Guid runId,
            ClaimsPrincipal principal,
            AgentRunOrchestrator<TutorContext> orchestrator,
            CancellationToken ct) =>
        {
            if (GetUserId(principal) is not { } userId)
                return Results.Unauthorized();

            try
            {
                var cancelled = await orchestrator.CancelRunAsync(runId, userId, ct);
                return Results.Ok(ToSummary(cancelled));
            }
            catch (AgentExecutionException ex)
            {
                return Results.Problem(title: ex.Code, detail: ex.Message, statusCode: ex.StatusCode);
            }
        })
        .WithSummary("Annuler un run d'agent");

        group.MapPost("/{runId:guid}/approvals/{approvalId:guid}", async (
            Guid runId,
            Guid approvalId,
            DecideApprovalApiRequest req,
            ClaimsPrincipal principal,
            AgentRunOrchestrator<TutorContext> orchestrator,
            CancellationToken ct) =>
        {
            if (GetUserId(principal) is not { } userId)
                return Results.Unauthorized();

            try
            {
                var decided = await orchestrator.DecideApprovalAsync(
                    runId, approvalId, userId, req.Approve, req.ArgsHash, req.Comment, ct);
                return Results.Ok(decided);
            }
            catch (AgentExecutionException ex)
            {
                return Results.Problem(title: ex.Code, detail: ex.Message, statusCode: ex.StatusCode);
            }
        })
        .WithSummary("Approuver ou refuser une action sensible suspendue (vérification empreinte & expiration)");
    }

    private static AgentRunSummaryDto ToSummary(AgentRunRecord r) => new(
        r.Id,
        r.Runtime.ToString(),
        r.ProfileId,
        r.Status.ToString(),
        r.Attempt,
        r.MaxAttempts,
        r.CreatedAt,
        r.StartedAt,
        r.EndedAt,
        r.TimeoutAt,
        r.LastError,
        r.ResultSummary);

    private static Guid? GetUserId(ClaimsPrincipal principal)
    {
        var raw = principal.FindFirst("sub")?.Value ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(raw, out var id) ? id : null;
    }
}

public sealed record SubmitAgentRunApiRequest(
    [Required] string ProfileId,
    JsonElement Input,
    AgentRuntimeKind Runtime = AgentRuntimeKind.Maf,
    JsonElement? Config = null,
    int? TimeoutMinutes = null);

public sealed record DecideApprovalApiRequest(
    bool Approve,
    string? ArgsHash = null,
    string? Comment = null);

public sealed record AgentRunSummaryDto(
    Guid Id,
    string Runtime,
    string ProfileId,
    string Status,
    int Attempt,
    int MaxAttempts,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt,
    DateTimeOffset TimeoutAt,
    string? LastError,
    string? ResultSummary);
