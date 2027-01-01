using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace GPOE26.ServiceDefaults.Observability;

/// <summary>
/// Propage un identifiant de corrélation HTTP (X-Correlation-Id) sur chaque requête et l'injecte
/// dans le scope de logs structurés ainsi que dans l'Activity OpenTelemetry courante.
/// </summary>
public sealed class CorrelationIdStartupFilter : IStartupFilter
{
    public const string HeaderName = "X-Correlation-Id";
    private const int MaxHeaderLength = 128;

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextMiddleware) =>
        {
            var correlationId = ResolveCorrelationId(
                context.Request.Headers[HeaderName].ToString(),
                Activity.Current?.TraceId.ToString(),
                context.TraceIdentifier);

            context.Items[HeaderName] = correlationId;
            Activity.Current?.SetTag("gpoe26.correlation_id", correlationId);
            context.Response.OnStarting(() =>
            {
                context.Response.Headers[HeaderName] = correlationId;
                return Task.CompletedTask;
            });

            var logger = context.RequestServices
                .GetService(typeof(ILogger<CorrelationIdStartupFilter>)) as ILogger;

            using var scope = logger?.BeginScope(new Dictionary<string, object?>
            {
                ["CorrelationId"] = correlationId,
                ["TraceId"] = Activity.Current?.TraceId.ToString()
            });

            await nextMiddleware();
        });

        next(app);
    };

    public static string ResolveCorrelationId(string? incomingHeader, string? traceId, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(incomingHeader))
        {
            var trimmed = incomingHeader.Trim();
            if (trimmed.Length <= MaxHeaderLength && trimmed.All(IsSafeCorrelationChar))
                return trimmed;
        }

        if (!string.IsNullOrWhiteSpace(traceId) && traceId != default(ActivityTraceId).ToString())
            return traceId;

        return string.IsNullOrWhiteSpace(fallback) ? Guid.CreateVersion7().ToString("N") : fallback;
    }

    private static bool IsSafeCorrelationChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':';
}
