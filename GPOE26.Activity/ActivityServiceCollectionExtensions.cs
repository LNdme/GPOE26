using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace GPOE26.ActivityEvents;

public static class ActivityServiceCollectionExtensions
{
    /// <summary>
    /// Enregistre le module Outbox transactionnel Activity sur le DbContext du service hôte.
    /// </summary>
    public static IServiceCollection AddActivityOutbox<TDbContext>(
        this IServiceCollection services,
        IConfiguration configuration,
        string producerName,
        bool enableBackgroundWorker = true)
        where TDbContext : class, IActivityOutboxDbContext
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IValidateOptions<OutboxOptions>, OutboxOptionsValidator>();
        var section = configuration.GetSection(OutboxOptions.SectionName);
        services.AddOptions<OutboxOptions>()
            .Configure(opts =>
            {
                if (bool.TryParse(section["Enabled"], out var enabled))
                    opts.Enabled = enabled;
                if (section["ProducerName"] is { Length: > 0 } configuredProducer)
                    opts.ProducerName = configuredProducer;
                if (int.TryParse(section["BatchSize"], out var batchSize))
                    opts.BatchSize = batchSize;
                if (int.TryParse(section["PollIntervalMilliseconds"], out var pollMs))
                    opts.PollIntervalMilliseconds = pollMs;
                if (int.TryParse(section["MaxAttempts"], out var maxAttempts))
                    opts.MaxAttempts = maxAttempts;
                if (int.TryParse(section["BaseRetryDelaySeconds"], out var baseDelay))
                    opts.BaseRetryDelaySeconds = baseDelay;
            })
            .PostConfigure(opts =>
            {
                if (string.IsNullOrWhiteSpace(opts.ProducerName) || opts.ProducerName == "gpoe26")
                    opts.ProducerName = producerName;

                // Permet aussi la coupure globale via le feature flag FeatureFlags:ActivityOutbox
                var flag = configuration["FeatureFlags:ActivityOutbox"];
                if (bool.TryParse(flag, out var flagEnabled) && !flagEnabled)
                    opts.Enabled = false;
            })
            .ValidateOnStart();

        services.AddScoped<IOutboxWriter, EfOutboxWriter<TDbContext>>();
        services.AddScoped<IActivityEventHandler, ActivityEventProjectionHandler<TDbContext>>();
        services.AddScoped<OutboxDispatcher<TDbContext>>();

        if (enableBackgroundWorker)
            services.AddHostedService<OutboxBackgroundService<TDbContext>>();

        return services;
    }

    public static IServiceCollection AddActivityAnalytics<TDbContext>(this IServiceCollection services)
        where TDbContext : class, IAnalyticsDbContext
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<AnalyticsAggregationService<TDbContext>>();
        services.AddScoped<ActivityRetentionService<TDbContext>>();
        return services;
    }
}
