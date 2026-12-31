using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace GPOE26.Identity;

public sealed class OAuthProviderOptions
{
    public bool Enabled { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string AuthorizationEndpoint { get; set; } = string.Empty;
    public string TokenEndpoint { get; set; } = string.Empty;
    public string UserInfoEndpoint { get; set; } = string.Empty;
    public string Issuer { get; set; } = string.Empty;
    public string Scopes { get; set; } = string.Empty;
}

public sealed class IdentityV2Options
{
    public const string SectionName = "IdentityV2";

    public int AccessTokenMinutes { get; set; } = 15;
    public int RefreshTokenDays { get; set; } = 30;
    public int OAuthStateMinutes { get; set; } = 10;
    public int RecentAuthMaxMinutes { get; set; } = 5;
    public int MaxFailedAttempts { get; set; } = 5;
    public int LockoutMinutes { get; set; } = 15;

    public List<string> AllowedRedirectUris { get; set; } =
    [
        "https://localhost/bff/callback",
        "http://localhost:5000/bff/callback",
        "http://127.0.0.1/callback",
        "gpoe26://auth/callback"
    ];

    public OAuthProviderOptions Google { get; set; } = new()
    {
        AuthorizationEndpoint = "https://accounts.google.com/o/oauth2/v2/auth",
        TokenEndpoint = "https://oauth2.googleapis.com/token",
        UserInfoEndpoint = "https://openidconnect.googleapis.com/v1/userinfo",
        Issuer = "https://accounts.google.com",
        Scopes = "openid email profile"
    };

    public OAuthProviderOptions GitHub { get; set; } = new()
    {
        AuthorizationEndpoint = "https://github.com/login/oauth/authorize",
        TokenEndpoint = "https://github.com/login/oauth/access_token",
        UserInfoEndpoint = "https://api.github.com/user",
        Issuer = "https://github.com",
        Scopes = "read:user user:email"
    };

    public OAuthProviderOptions For(ExternalIdentityProvider provider) => provider switch
    {
        ExternalIdentityProvider.Google => Google,
        ExternalIdentityProvider.GitHub => GitHub,
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "Fournisseur non supporté.")
    };
}

public sealed class IdentityV2OptionsValidator : IValidateOptions<IdentityV2Options>
{
    public ValidateOptionsResult Validate(string? name, IdentityV2Options options)
    {
        var errors = new List<string>();
        if (options.AccessTokenMinutes is < 1 or > 60)
            errors.Add("IdentityV2:AccessTokenMinutes doit être compris entre 1 et 60.");
        if (options.RefreshTokenDays is < 1 or > 90)
            errors.Add("IdentityV2:RefreshTokenDays doit être compris entre 1 et 90.");
        if (options.OAuthStateMinutes is < 1 or > 30)
            errors.Add("IdentityV2:OAuthStateMinutes doit être compris entre 1 et 30.");
        if (options.RecentAuthMaxMinutes is < 1 or > 30)
            errors.Add("IdentityV2:RecentAuthMaxMinutes doit être compris entre 1 et 30.");
        if (options.MaxFailedAttempts is < 1 or > 50)
            errors.Add("IdentityV2:MaxFailedAttempts doit être compris entre 1 et 50.");
        if (options.LockoutMinutes is < 1 or > 1440)
            errors.Add("IdentityV2:LockoutMinutes doit être compris entre 1 et 1440.");

        ValidateProvider("Google", options.Google, errors);
        ValidateProvider("GitHub", options.GitHub, errors);

        return errors.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(errors);
    }

    private static void ValidateProvider(string name, OAuthProviderOptions provider, List<string> errors)
    {
        if (!provider.Enabled)
            return;

        if (string.IsNullOrWhiteSpace(provider.ClientId))
            errors.Add($"IdentityV2:{name}:ClientId requis lorsque {name} est activé.");
        if (string.IsNullOrWhiteSpace(provider.ClientSecret))
            errors.Add($"IdentityV2:{name}:ClientSecret requis lorsque {name} est activé.");
    }
}

public static class IdentityCrypto
{
    public static string GenerateOpaqueToken(int numBytes = 32)
    {
        Span<byte> bytes = stackalloc byte[numBytes];
        RandomNumberGenerator.Fill(bytes);
        return Base64UrlEncode(bytes);
    }

    public static string ComputePkceChallengeS256(string codeVerifier)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        return Base64UrlEncode(hash);
    }

    public static string Sha256Hex(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(hash);
    }

    public static string Base64UrlEncode(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
}
