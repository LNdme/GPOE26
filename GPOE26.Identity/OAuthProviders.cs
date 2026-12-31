using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace GPOE26.Identity;

public sealed record OAuthExternalProfile(
    ExternalIdentityProvider Provider,
    string ProviderUserId,
    string? Username,
    string? Email,
    bool EmailVerified);

public interface IOAuthProviderClient
{
    ExternalIdentityProvider Provider { get; }
    string BuildAuthorizationUrl(OAuthStateRecord stateRecord, string codeChallenge);
    Task<OAuthExternalProfile> ExchangeCodeAsync(string code, OAuthStateRecord stateRecord, CancellationToken ct);
}

public sealed class GoogleOidcProviderClient(
    HttpClient httpClient,
    IOptions<IdentityV2Options> options,
    TimeProvider timeProvider) : IOAuthProviderClient
{
    public ExternalIdentityProvider Provider => ExternalIdentityProvider.Google;

    public string BuildAuthorizationUrl(OAuthStateRecord stateRecord, string codeChallenge)
    {
        var cfg = options.Value.Google;
        if (!cfg.Enabled || string.IsNullOrWhiteSpace(cfg.ClientId))
            throw new InvalidOperationException("La connexion Google OIDC n'est pas configurée.");

        var query = new Dictionary<string, string>
        {
            ["client_id"] = cfg.ClientId,
            ["redirect_uri"] = stateRecord.RedirectUri,
            ["response_type"] = "code",
            ["scope"] = cfg.Scopes,
            ["state"] = stateRecord.State,
            ["nonce"] = stateRecord.Nonce ?? string.Empty,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256"
        };

        return AppendQuery(cfg.AuthorizationEndpoint, query);
    }

    public async Task<OAuthExternalProfile> ExchangeCodeAsync(
        string code,
        OAuthStateRecord stateRecord,
        CancellationToken ct)
    {
        var cfg = options.Value.Google;
        if (!cfg.Enabled || string.IsNullOrWhiteSpace(cfg.ClientId) || string.IsNullOrWhiteSpace(cfg.ClientSecret))
            throw new InvalidOperationException("La connexion Google OIDC n'est pas configurée.");

        using var tokenRequest = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = code,
            ["client_id"] = cfg.ClientId,
            ["client_secret"] = cfg.ClientSecret,
            ["redirect_uri"] = stateRecord.RedirectUri,
            ["grant_type"] = "authorization_code",
            ["code_verifier"] = stateRecord.CodeVerifier
        });

        using var tokenResponse = await httpClient.PostAsync(cfg.TokenEndpoint, tokenRequest, ct);
        if (!tokenResponse.IsSuccessStatusCode)
            throw new InvalidOperationException($"Échec d'échange de code Google OIDC (HTTP {(int)tokenResponse.StatusCode}).");

        using var tokenDoc = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync(ct));
        var root = tokenDoc.RootElement;
        var idToken = root.TryGetProperty("id_token", out var idTokEl) ? idTokEl.GetString() : null;
        var accessToken = root.TryGetProperty("access_token", out var accTokEl) ? accTokEl.GetString() : null;

        if (!string.IsNullOrWhiteSpace(idToken))
        {
            return ParseAndValidateIdToken(idToken, cfg, stateRecord.Nonce, timeProvider.GetUtcNow());
        }

        if (string.IsNullOrWhiteSpace(accessToken))
            throw new InvalidOperationException("Réponse Google OIDC invalide : id_token et access_token absents.");

        using var userInfoReq = new HttpRequestMessage(HttpMethod.Get, cfg.UserInfoEndpoint);
        userInfoReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var userInfoResp = await httpClient.SendAsync(userInfoReq, ct);
        userInfoResp.EnsureSuccessStatusCode();

        using var userDoc = JsonDocument.Parse(await userInfoResp.Content.ReadAsStringAsync(ct));
        var u = userDoc.RootElement;
        var sub = u.GetProperty("sub").GetString()
            ?? throw new InvalidOperationException("Réponse Google userinfo sans claim 'sub'.");
        var email = u.TryGetProperty("email", out var e) ? e.GetString() : null;
        var verified = u.TryGetProperty("email_verified", out var ev) && ev.ValueKind == JsonValueKind.True;
        var name = u.TryGetProperty("name", out var n) ? n.GetString() : null;

        return new OAuthExternalProfile(ExternalIdentityProvider.Google, sub, name, email, verified);
    }

    public static OAuthExternalProfile ParseAndValidateIdToken(
        string idToken,
        OAuthProviderOptions cfg,
        string? expectedNonce,
        DateTimeOffset now)
    {
        var handler = new JwtSecurityTokenHandler();
        var jwt = handler.ReadJwtToken(idToken);

        var validIssuers = new[] { cfg.Issuer, "accounts.google.com" };
        if (!validIssuers.Contains(jwt.Issuer, StringComparer.Ordinal))
            throw new InvalidOperationException("Émetteur (iss) Google OIDC invalide.");

        if (!jwt.Audiences.Contains(cfg.ClientId, StringComparer.Ordinal))
            throw new InvalidOperationException("Audience (aud) Google OIDC invalide.");

        if (jwt.ValidTo < now.UtcDateTime.AddMinutes(-2))
            throw new InvalidOperationException("Jeton Google OIDC expiré.");

        var tokenNonce = jwt.Claims.FirstOrDefault(c => c.Type == "nonce")?.Value;
        if (!string.IsNullOrEmpty(expectedNonce) && !string.Equals(tokenNonce, expectedNonce, StringComparison.Ordinal))
            throw new InvalidOperationException("Nonce Google OIDC invalide.");

        var sub = jwt.Subject;
        if (string.IsNullOrWhiteSpace(sub))
            throw new InvalidOperationException("Jeton Google OIDC sans sujet (sub).");

        var email = jwt.Claims.FirstOrDefault(c => c.Type == "email")?.Value;
        var emailVerified = string.Equals(
            jwt.Claims.FirstOrDefault(c => c.Type == "email_verified")?.Value,
            "true",
            StringComparison.OrdinalIgnoreCase);
        var name = jwt.Claims.FirstOrDefault(c => c.Type == "name")?.Value;

        return new OAuthExternalProfile(ExternalIdentityProvider.Google, sub, name, email, emailVerified);
    }

    private static string AppendQuery(string baseUrl, Dictionary<string, string> parameters)
    {
        var query = string.Join("&", parameters.Select(kv =>
            $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return $"{baseUrl}?{query}";
    }
}

public sealed class GitHubOAuthProviderClient(
    HttpClient httpClient,
    IOptions<IdentityV2Options> options) : IOAuthProviderClient
{
    public ExternalIdentityProvider Provider => ExternalIdentityProvider.GitHub;

    public string BuildAuthorizationUrl(OAuthStateRecord stateRecord, string codeChallenge)
    {
        var cfg = options.Value.GitHub;
        if (!cfg.Enabled || string.IsNullOrWhiteSpace(cfg.ClientId))
            throw new InvalidOperationException("La connexion GitHub OAuth n'est pas configurée.");

        var query = new Dictionary<string, string>
        {
            ["client_id"] = cfg.ClientId,
            ["redirect_uri"] = stateRecord.RedirectUri,
            ["scope"] = cfg.Scopes,
            ["state"] = stateRecord.State,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256"
        };

        var qs = string.Join("&", query.Select(kv =>
            $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return $"{cfg.AuthorizationEndpoint}?{qs}";
    }

    public async Task<OAuthExternalProfile> ExchangeCodeAsync(
        string code,
        OAuthStateRecord stateRecord,
        CancellationToken ct)
    {
        var cfg = options.Value.GitHub;
        if (!cfg.Enabled || string.IsNullOrWhiteSpace(cfg.ClientId) || string.IsNullOrWhiteSpace(cfg.ClientSecret))
            throw new InvalidOperationException("La connexion GitHub OAuth n'est pas configurée.");

        using var tokenReq = new HttpRequestMessage(HttpMethod.Post, cfg.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = cfg.ClientId,
                ["client_secret"] = cfg.ClientSecret,
                ["code"] = code,
                ["redirect_uri"] = stateRecord.RedirectUri,
                ["code_verifier"] = stateRecord.CodeVerifier
            })
        };
        tokenReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var tokenResp = await httpClient.SendAsync(tokenReq, ct);
        if (!tokenResp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Échec d'échange de code GitHub OAuth (HTTP {(int)tokenResp.StatusCode}).");

        using var tokenDoc = JsonDocument.Parse(await tokenResp.Content.ReadAsStringAsync(ct));
        var accessToken = tokenDoc.RootElement.TryGetProperty("access_token", out var at) ? at.GetString() : null;
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new InvalidOperationException("Réponse GitHub OAuth invalide : access_token absent.");

        using var userReq = new HttpRequestMessage(HttpMethod.Get, cfg.UserInfoEndpoint);
        userReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        userReq.Headers.UserAgent.ParseAdd("GPOE26-Identity/2.0");
        userReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var userResp = await httpClient.SendAsync(userReq, ct);
        userResp.EnsureSuccessStatusCode();

        using var userDoc = JsonDocument.Parse(await userResp.Content.ReadAsStringAsync(ct));
        var u = userDoc.RootElement;
        var id = u.GetProperty("id").GetRawText();
        var login = u.TryGetProperty("login", out var l) ? l.GetString() : null;
        var email = u.TryGetProperty("email", out var e) ? e.GetString() : null;

        return new OAuthExternalProfile(
            ExternalIdentityProvider.GitHub,
            ProviderUserId: id,
            Username: login,
            Email: email,
            EmailVerified: !string.IsNullOrWhiteSpace(email));
    }
}
