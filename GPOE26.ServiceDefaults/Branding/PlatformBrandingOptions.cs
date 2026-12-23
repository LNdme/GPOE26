using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace GPOE26.ServiceDefaults.Branding;

/// <summary>
/// Identité configurable de la plateforme (remplace tout nom d'établissement codé en dur).
/// Par défaut : « GPOE26 », surchargeable via la section de configuration « Branding ».
/// </summary>
public sealed class PlatformBrandingOptions
{
    public const string SectionName = "Branding";

    public string Name { get; set; } = "GPOE26";
    public string Tagline { get; set; } = "Plateforme ouverte d'apprentissage, de lecture et de recherche";
    public string SupportEmail { get; set; } = "contact@gpoe26.local";
    public string PublicBaseUrl { get; set; } = "http://localhost:5000";
}

public static class PlatformBrandingExtensions
{
    public static IServiceCollection AddPlatformBranding(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<PlatformBrandingOptions>(configuration.GetSection(PlatformBrandingOptions.SectionName));
        return services;
    }
}
