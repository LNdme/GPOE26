using GPOE26.Models.Contracts;
using GPOE26.Models.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace GPOE26.Models;

public static class ModelsServiceCollectionExtensions
{
    public static IServiceCollection AddModelsGateway<TDbContext>(
        this IServiceCollection services,
        IConfiguration configuration)
        where TDbContext : class, IModelsDbContext
    {
        services.TryAddSingleton(TimeProvider.System);

        var encSection = configuration.GetSection(ModelsEncryptionOptions.SectionName);
        services.AddOptions<ModelsEncryptionOptions>()
            .Configure(opts =>
            {
                if (encSection["ActiveKeyVersion"] is { Length: > 0 } ver)
                    opts.ActiveKeyVersion = ver;
                foreach (var child in encSection.GetSection("MasterKeys").GetChildren())
                {
                    if (!string.IsNullOrWhiteSpace(child.Value))
                        opts.MasterKeys[child.Key] = child.Value!;
                }

                // Clé de développement éphémère si aucune clé maître n'est fournie (à surcharger en production via coffre de secrets)
                if (opts.MasterKeys.Count == 0)
                    opts.MasterKeys[opts.ActiveKeyVersion] = configuration["Jwt:Key"] ?? "gpoe26-dev-only-envelope-master-key-change-in-production";
            })
            .ValidateOnStart();

        var gwSection = configuration.GetSection(ModelsGatewayOptions.SectionName);
        services.AddOptions<ModelsGatewayOptions>()
            .Configure(opts =>
            {
                if (gwSection["DefaultProviderCode"] is { Length: > 0 } p) opts.DefaultProviderCode = p;
                if (gwSection["DefaultModelCode"] is { Length: > 0 } m) opts.DefaultModelCode = m;
                if (gwSection["DefaultOpenAiBaseUrl"] is { Length: > 0 } url) opts.DefaultOpenAiBaseUrl = url;
                else if (configuration["LLM:BaseUrl"] is { Length: > 0 } legacyUrl) opts.DefaultOpenAiBaseUrl = legacyUrl;
                if (gwSection["AnthropicBaseUrl"] is { Length: > 0 } aUrl) opts.AnthropicBaseUrl = aUrl;
                opts.PlatformOpenAiApiKey = gwSection["PlatformOpenAiApiKey"] ?? configuration["LLM:ApiKey"];
                opts.PlatformAnthropicApiKey = gwSection["PlatformAnthropicApiKey"];
                if (int.TryParse(gwSection["RequestTimeoutSeconds"], out var timeout)) opts.RequestTimeoutSeconds = timeout;
                if (long.TryParse(gwSection["DefaultDailyPlatformRequestLimit"], out var daily)) opts.DefaultDailyPlatformRequestLimit = daily;
                if (decimal.TryParse(gwSection["DefaultMonthlyPlatformBudgetUsd"], out var budget)) opts.DefaultMonthlyPlatformBudgetUsd = budget;
                if (bool.TryParse(gwSection["EmergencyPlatformKillSwitch"], out var kill)) opts.EmergencyPlatformKillSwitch = kill;
            })
            .ValidateOnStart();

        services.AddSingleton<IKeyEnvelopeEncryptor, AesGcmEnvelopeEncryptor>();
        services.AddHttpClient<OpenAiCompatibleProviderAdapter>();
        services.AddHttpClient<AnthropicProviderAdapter>();
        services.AddScoped<IProviderAdapter>(sp => sp.GetRequiredService<OpenAiCompatibleProviderAdapter>());
        services.AddScoped<IProviderAdapter>(sp => sp.GetRequiredService<AnthropicProviderAdapter>());

        services.AddScoped<ICredentialStore, EfCredentialStore<TDbContext>>();
        services.AddScoped<IPricingCatalog, EfPricingCatalog<TDbContext>>();
        services.AddScoped<EfPolicyAndQuotaResolver<TDbContext>>();
        services.AddScoped<IPolicyResolver>(sp => sp.GetRequiredService<EfPolicyAndQuotaResolver<TDbContext>>());
        services.AddScoped<ModelGatewayService<TDbContext>>();
        services.AddScoped<IModelGatewayClient>(sp => sp.GetRequiredService<ModelGatewayService<TDbContext>>());
        services.AddScoped<IModelCatalog>(sp => sp.GetRequiredService<ModelGatewayService<TDbContext>>());

        return services;
    }
}
