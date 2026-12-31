using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GPOE26.ActivityEvents;

/// <summary>
/// Consommateur idempotent d'événements métier publiés depuis l'Outbox.
/// </summary>
public interface IActivityEventHandler
{
    string ConsumerName { get; }
    Task HandleAsync(ActivityEventEnvelope envelope, CancellationToken ct);
}

/// <summary>
/// Projection par défaut vers la table append-only activity.ActivityEvents.
/// </summary>
public sealed class ActivityEventProjectionHandler<TDbContext>(
    TDbContext db,
    TimeProvider timeProvider) : IActivityEventHandler
    where TDbContext : IActivityOutboxDbContext
{
    public string ConsumerName => "activity.events.projection";

    public async Task HandleAsync(ActivityEventEnvelope envelope, CancellationToken ct)
    {
        var alreadyStored = await db.ActivityEvents
            .AsNoTracking()
            .AnyAsync(e => e.EventId == envelope.EventId, ct);

        if (alreadyStored)
            return;

        db.ActivityEvents.Add(new ActivityEventRecord
        {
            Id = Guid.CreateVersion7(),
            EventId = envelope.EventId,
            EventType = envelope.EventType,
            SchemaVersion = envelope.SchemaVersion,
            Producer = envelope.Producer,
            AggregateType = envelope.AggregateType,
            AggregateId = envelope.AggregateId,
            UserId = envelope.UserId,
            WorkspaceId = envelope.WorkspaceId,
            AgentRunId = envelope.AgentRunId,
            PayloadJson = envelope.PayloadJson,
            OccurredAt = envelope.OccurredAt,
            ReceivedAt = timeProvider.GetUtcNow(),
            TraceId = envelope.TraceId
        });
    }
}

public sealed class OutboxOptions
{
    public const string SectionName = "Activity:Outbox";

    public bool Enabled { get; set; } = true;
    public string ProducerName { get; set; } = "gpoe26";
    public int BatchSize { get; set; } = 50;
    public int PollIntervalMilliseconds { get; set; } = 1000;
    public int MaxAttempts { get; set; } = 5;
    public int BaseRetryDelaySeconds { get; set; } = 2;
}

public sealed class OutboxOptionsValidator : IValidateOptions<OutboxOptions>
{
    public ValidateOptionsResult Validate(string? name, OutboxOptions options)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(options.ProducerName))
            errors.Add("Activity:Outbox:ProducerName est requis.");
        if (options.BatchSize is < 1 or > 500)
            errors.Add("Activity:Outbox:BatchSize doit être compris entre 1 et 500.");
        if (options.PollIntervalMilliseconds is < 50 or > 60_000)
            errors.Add("Activity:Outbox:PollIntervalMilliseconds doit être compris entre 50 et 60000.");
        if (options.MaxAttempts is < 1 or > 20)
            errors.Add("Activity:Outbox:MaxAttempts doit être compris entre 1 et 20.");
        if (options.BaseRetryDelaySeconds is < 0 or > 300)
            errors.Add("Activity:Outbox:BaseRetryDelaySeconds doit être compris entre 0 et 300.");

        return errors.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(errors);
    }
}

public sealed record OutboxDispatchResult(int Published, int Failed, int DeadLettered);

public static class ActivityTelemetry
{
    public const string SourceName = "GPOE26.Activity";
    public static readonly ActivitySource ActivitySource = new(SourceName);
    public static readonly Meter Meter = new(SourceName);

    public static readonly Counter<long> EventsStaged =
        Meter.CreateCounter<long>("gpoe26.activity.outbox.staged", description: "Nombre d'événements écrits dans l'Outbox.");
    public static readonly Counter<long> EventsPublished =
        Meter.CreateCounter<long>("gpoe26.activity.outbox.published", description: "Nombre d'événements publiés avec succès.");
    public static readonly Counter<long> EventsFailed =
        Meter.CreateCounter<long>("gpoe26.activity.outbox.failed", description: "Nombre d'échecs de dispatch Outbox.");
    public static readonly Counter<long> EventsDeadLettered =
        Meter.CreateCounter<long>("gpoe26.activity.outbox.dead_lettered", description: "Nombre d'événements passés en dead-letter.");
}

/// <summary>
/// Traite un lot de messages Outbox en assurant l'idempotence par (EventId, ConsumerName),
/// les nouvelles tentatives à délai exponentiel et la mise en lettre morte au-delà de MaxAttempts.
/// </summary>
public sealed class OutboxDispatcher<TDbContext>(
    TDbContext db,
    IEnumerable<IActivityEventHandler> handlers,
    IOptions<OutboxOptions> options,
    TimeProvider timeProvider,
    ILogger<OutboxDispatcher<TDbContext>> logger)
    where TDbContext : IActivityOutboxDbContext
{
    private readonly IReadOnlyList<IActivityEventHandler> _handlers = handlers.ToList();

    public async Task<OutboxDispatchResult> DispatchBatchAsync(CancellationToken ct = default)
    {
        var opts = options.Value;
        if (!opts.Enabled)
            return new OutboxDispatchResult(0, 0, 0);

        var now = timeProvider.GetUtcNow();
        var candidates = await db.OutboxMessages
            .Where(m => m.PublishedAt == null && m.DeadLetteredAt == null && (m.NextAttemptAt == null || m.NextAttemptAt <= now))
            .OrderBy(m => m.OccurredAt)
            .Take(opts.BatchSize)
            .ToListAsync(ct);

        if (candidates.Count == 0)
            return new OutboxDispatchResult(0, 0, 0);

        var published = 0;
        var failed = 0;
        var deadLettered = 0;

        foreach (var message in candidates)
        {
            using var span = ActivityTelemetry.ActivitySource.StartActivity("activity.outbox.dispatch");
            span?.SetTag("activity.event_id", message.Id.ToString());
            span?.SetTag("activity.event_type", message.EventType);
            span?.SetTag("activity.producer", message.Producer);

            var envelope = message.ToEnvelope();
            var messageFailed = false;

            foreach (var handler in _handlers)
            {
                var alreadyProcessed = await db.ProcessedActivityEvents
                    .AsNoTracking()
                    .AnyAsync(p => p.EventId == message.Id && p.ConsumerName == handler.ConsumerName, ct);

                if (alreadyProcessed)
                    continue;

                try
                {
                    await handler.HandleAsync(envelope, ct);
                    db.ProcessedActivityEvents.Add(new ProcessedActivityEvent
                    {
                        EventId = message.Id,
                        ConsumerName = handler.ConsumerName,
                        ProcessedAt = timeProvider.GetUtcNow()
                    });
                    await db.SaveChangesAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    messageFailed = true;
                    message.Attempts += 1;
                    message.LastError = Truncate($"{handler.ConsumerName}: {ex.GetType().Name}: {ex.Message}", 1024);

                    if (message.Attempts >= opts.MaxAttempts)
                    {
                        message.DeadLetteredAt = timeProvider.GetUtcNow();
                        message.NextAttemptAt = null;
                        deadLettered += 1;
                        ActivityTelemetry.EventsDeadLettered.Add(1, new KeyValuePair<string, object?>("event.type", message.EventType));
                        logger.LogError(ex, "Événement Outbox {EventId} ({EventType}) mis en lettre morte après {Attempts} tentatives.",
                            message.Id, message.EventType, message.Attempts);
                    }
                    else
                    {
                        var delaySeconds = opts.BaseRetryDelaySeconds * Math.Pow(2, Math.Max(0, message.Attempts - 1));
                        message.NextAttemptAt = timeProvider.GetUtcNow().AddSeconds(delaySeconds);
                        failed += 1;
                        ActivityTelemetry.EventsFailed.Add(1, new KeyValuePair<string, object?>("event.type", message.EventType));
                        logger.LogWarning(ex, "Échec de dispatch Outbox {EventId} ({EventType}) sur {Consumer} (tentative {Attempts}/{MaxAttempts}).",
                            message.Id, message.EventType, handler.ConsumerName, message.Attempts, opts.MaxAttempts);
                    }

                    await db.SaveChangesAsync(ct);
                    break;
                }
            }

            if (!messageFailed)
            {
                message.PublishedAt = timeProvider.GetUtcNow();
                message.NextAttemptAt = null;
                message.LastError = null;
                await db.SaveChangesAsync(ct);
                published += 1;
                ActivityTelemetry.EventsPublished.Add(1, new KeyValuePair<string, object?>("event.type", message.EventType));
            }
        }

        return new OutboxDispatchResult(published, failed, deadLettered);
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}

/// <summary>
/// Service d'arrière-plan qui draine périodiquement la table Outbox du service hôte.
/// </summary>
public sealed class OutboxBackgroundService<TDbContext>(
    IServiceScopeFactory scopeFactory,
    IOptions<OutboxOptions> options,
    ILogger<OutboxBackgroundService<TDbContext>> logger) : BackgroundService
    where TDbContext : IActivityOutboxDbContext
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogInformation("Outbox Activity désactivé par configuration.");
            return;
        }

        var interval = TimeSpan.FromMilliseconds(options.Value.PollIntervalMilliseconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher<TDbContext>>();
                var result = await dispatcher.DispatchBatchAsync(stoppingToken);

                if (result.Published > 0)
                {
                    // Si un lot complet a été vidé, enchaîner rapidement sans attendre l'intervalle complet.
                    if (result.Published >= options.Value.BatchSize)
                        continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Erreur inattendue dans la boucle de dispatch Outbox.");
            }

            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
