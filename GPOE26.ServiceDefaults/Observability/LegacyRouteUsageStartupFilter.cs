using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace GPOE26.ServiceDefaults.Observability;

/// <summary>
/// Mesure le trafic résiduel sur les routes legacy (/auth/login, /auth/register, /auth/refresh, /chat/draft)
/// afin d'objectiver le seuil de retrait après 2 releases à trafic nul (ADR-0013).
/// </summary>
public sealed class LegacyRouteUsageStartupFilter : IStartupFilter
{
    public const string MeterName = "GPOE26.Migration";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> LegacyRouteHits =
        Meter.CreateCounter<long>("gpoe26.legacy.route.hits", description: "Nombre d'appels reçus sur une route legacy pendant la coexistence V2.");

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextMiddleware) =>
        {
            if (ClassifyLegacyRoute(context.Request.Path.Value) is { } legacyGroup)
            {
                LegacyRouteHits.Add(1,
                    new KeyValuePair<string, object?>("route_group", legacyGroup),
                    new KeyValuePair<string, object?>("http.method", context.Request.Method));
            }

            await nextMiddleware();
        });

        next(app);
    };

    public static string? ClassifyLegacyRoute(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        if (path.Equals("/auth/login", StringComparison.OrdinalIgnoreCase)) return "legacy.auth.login";
        if (path.Equals("/auth/register", StringComparison.OrdinalIgnoreCase)) return "legacy.auth.register";
        if (path.Equals("/auth/refresh", StringComparison.OrdinalIgnoreCase)) return "legacy.auth.refresh";
        if (path.Equals("/chat/draft", StringComparison.OrdinalIgnoreCase)) return "legacy.chat.draft";
        return null;
    }
}
