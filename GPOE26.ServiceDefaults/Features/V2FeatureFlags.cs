using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace GPOE26.ServiceDefaults.Features;

/// <summary>
/// Drapeaux de bascule progressive des fondations Backend V2 (section "FeatureFlags").
/// Chaque flux migré reste désactivable sans redéploiement destructif (rollback immédiat).
/// </summary>
public sealed class V2FeatureFlags
{
    public const string SectionName = "FeatureFlags";

    /// <summary>Écriture et dispatch des événements métier dans l'Outbox (Phase 1).</summary>
    public bool ActivityOutbox { get; set; } = true;

    /// <summary>Routes /api/v1/auth/* et sessions V2 en coexistence avec /auth/* (Phase 2).</summary>
    public bool IdentityV2 { get; set; } = false;

    /// <summary>Connexion Google OIDC et GitHub OAuth (Phase 2).</summary>
    public bool IdentityOAuth { get; set; } = false;

    /// <summary>Sessions Web BFF par cookie HttpOnly + CSRF (Phase 2).</summary>
    public bool IdentityBffSession { get; set; } = false;

    /// <summary>Routage des appels LLM par la Model Gateway centrale (Phase 3).</summary>
    public bool ModelsGateway { get; set; } = false;

    /// <summary>Clés API personnelles BYOK chiffrées (Phase 3).</summary>
    public bool ModelsByok { get; set; } = false;

    /// <summary>Exécution cloud persistante des tâches d'agents (Phase 4).</summary>
    public bool AgentsCloudExecution { get; set; } = false;

    /// <summary>Endpoints et projections Analytics (Phase 5).</summary>
    public bool Analytics { get; set; } = false;
}

public static class V2FeatureFlagsExtensions
{
    public static IServiceCollection AddV2FeatureFlags(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<V2FeatureFlags>()
            .Bind(configuration.GetSection(V2FeatureFlags.SectionName))
            .ValidateOnStart();

        return services;
    }
}
