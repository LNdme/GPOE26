using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace GPOE26.Identity;

public static class IdentityServiceCollectionExtensions
{
    public static IServiceCollection AddIdentityV2<TDbContext>(
        this IServiceCollection services,
        IConfiguration configuration)
        where TDbContext : class, IIdentityDbContext
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IValidateOptions<IdentityV2Options>, IdentityV2OptionsValidator>();

        var section = configuration.GetSection(IdentityV2Options.SectionName);
        services.AddOptions<IdentityV2Options>()
            .Configure(opts =>
            {
                if (int.TryParse(section["AccessTokenMinutes"], out var accessMin))
                    opts.AccessTokenMinutes = accessMin;
                if (int.TryParse(section["RefreshTokenDays"], out var refreshDays))
                    opts.RefreshTokenDays = refreshDays;
                if (int.TryParse(section["OAuthStateMinutes"], out var stateMin))
                    opts.OAuthStateMinutes = stateMin;
                if (int.TryParse(section["RecentAuthMaxMinutes"], out var recentMin))
                    opts.RecentAuthMaxMinutes = recentMin;
                if (int.TryParse(section["MaxFailedAttempts"], out var maxFailed))
                    opts.MaxFailedAttempts = maxFailed;
                if (int.TryParse(section["LockoutMinutes"], out var lockMin))
                    opts.LockoutMinutes = lockMin;

                var allowedRedirects = section.GetSection("AllowedRedirectUris").GetChildren()
                    .Select(c => c.Value)
                    .Where(v => !string.IsNullOrWhiteSpace(v))
                    .Select(v => v!)
                    .ToList();
                if (allowedRedirects.Count > 0)
                    opts.AllowedRedirectUris = allowedRedirects;

                BindProvider(section.GetSection("Google"), opts.Google);
                BindProvider(section.GetSection("GitHub"), opts.GitHub);
            })
            .ValidateOnStart();

        services.AddHttpClient<GoogleOidcProviderClient>();
        services.AddHttpClient<GitHubOAuthProviderClient>();
        services.AddScoped<IOAuthProviderClient>(sp => sp.GetRequiredService<GoogleOidcProviderClient>());
        services.AddScoped<IOAuthProviderClient>(sp => sp.GetRequiredService<GitHubOAuthProviderClient>());

        services.AddScoped<IdentitySessionService<TDbContext>>();
        services.AddScoped<IdentityOAuthService<TDbContext>>();

        return services;
    }

    private static void BindProvider(IConfigurationSection section, OAuthProviderOptions target)
    {
        if (bool.TryParse(section["Enabled"], out var enabled))
            target.Enabled = enabled;
        if (section["ClientId"] is { Length: > 0 } clientId)
            target.ClientId = clientId;
        if (section["ClientSecret"] is { Length: > 0 } clientSecret)
            target.ClientSecret = clientSecret;
        if (section["AuthorizationEndpoint"] is { Length: > 0 } authEp)
            target.AuthorizationEndpoint = authEp;
        if (section["TokenEndpoint"] is { Length: > 0 } tokenEp)
            target.TokenEndpoint = tokenEp;
        if (section["UserInfoEndpoint"] is { Length: > 0 } userInfoEp)
            target.UserInfoEndpoint = userInfoEp;
        if (section["Issuer"] is { Length: > 0 } issuer)
            target.Issuer = issuer;
        if (section["Scopes"] is { Length: > 0 } scopes)
            target.Scopes = scopes;
    }
}
