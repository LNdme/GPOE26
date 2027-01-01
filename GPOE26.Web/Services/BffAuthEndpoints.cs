using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace GPOE26.Web.Services;

/// <summary>
/// Endpoints HTTP BFF hors circuit SignalR (ADR-0005) : stocke la session dans un cookie chiffré
/// HttpOnly / SameSite=Lax (Secure hors dev) avec protection CSRF double-submit (X-CSRF-Token).
/// </summary>
public static class BffAuthEndpoints
{
    public const string SessionCookieName = "__gpoe26_bff_session";
    public const string CsrfCookieName = "__gpoe26_bff_csrf";
    public const string CsrfHeaderName = "X-CSRF-Token";
    private const string ProtectorPurpose = "GPOE26.Web.BffSession.v1";

    public static void MapBffAuthEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/bff").WithTags("BFF");

        group.MapGet("/csrf", (HttpContext http) =>
        {
            var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');

            http.Response.Cookies.Append(CsrfCookieName, token, new CookieOptions
            {
                HttpOnly = false,
                Secure = !app.Environment.IsDevelopment(),
                SameSite = SameSiteMode.Lax,
                Path = "/",
                IsEssential = true
            });

            return Results.Ok(new { csrfToken = token });
        });

        group.MapPost("/login", async (
            BffLoginRequest req,
            HttpContext http,
            IHttpClientFactory httpClients,
            IDataProtectionProvider dataProtection,
            CancellationToken ct) =>
        {
            if (!ValidateCsrf(http))
                return Results.Problem(title: "csrf_invalid", detail: "Jeton anti-CSRF invalide ou manquant.", statusCode: 403);

            var userClient = httpClients.CreateClient("user");
            using var resp = await userClient.PostAsJsonAsync("/api/v1/auth/login", new
            {
                identifier = req.Identifier,
                password = req.Password,
                clientKind = "WebBff",
                deviceLabel = http.Request.Headers.UserAgent.ToString()
            }, ct);

            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                return Results.Content(body, "application/problem+json", statusCode: (int)resp.StatusCode);
            }

            var payload = await resp.Content.ReadFromJsonAsync<BffUserTokenPayload>(cancellationToken: ct);
            if (payload is null)
                return Results.StatusCode(502);

            WriteSessionCookie(http, dataProtection, payload, !app.Environment.IsDevelopment());
            return Results.Ok(new
            {
                sessionId = payload.SessionId,
                accessTokenExpiresAt = payload.AccessTokenExpiresAt,
                user = payload.User
            });
        });

        group.MapPost("/refresh", async (
            HttpContext http,
            IHttpClientFactory httpClients,
            IDataProtectionProvider dataProtection,
            CancellationToken ct) =>
        {
            if (!ValidateCsrf(http))
                return Results.Problem(title: "csrf_invalid", detail: "Jeton anti-CSRF invalide ou manquant.", statusCode: 403);

            var current = ReadSessionCookie(http, dataProtection);
            if (current is null)
                return Results.Unauthorized();

            var userClient = httpClients.CreateClient("user");
            using var resp = await userClient.PostAsJsonAsync("/api/v1/auth/refresh", new
            {
                refreshToken = current.RefreshToken
            }, ct);

            if (!resp.IsSuccessStatusCode)
            {
                ClearSessionCookie(http);
                return Results.Unauthorized();
            }

            var refreshed = await resp.Content.ReadFromJsonAsync<BffUserTokenPayload>(cancellationToken: ct);
            if (refreshed is null)
                return Results.StatusCode(502);

            WriteSessionCookie(http, dataProtection, refreshed, !app.Environment.IsDevelopment());
            return Results.Ok(new
            {
                sessionId = refreshed.SessionId,
                accessTokenExpiresAt = refreshed.AccessTokenExpiresAt,
                user = refreshed.User
            });
        });

        group.MapPost("/logout", async (
            HttpContext http,
            IHttpClientFactory httpClients,
            IDataProtectionProvider dataProtection,
            CancellationToken ct) =>
        {
            if (!ValidateCsrf(http))
                return Results.Problem(title: "csrf_invalid", detail: "Jeton anti-CSRF invalide ou manquant.", statusCode: 403);

            var current = ReadSessionCookie(http, dataProtection);
            if (current is not null)
            {
                var userClient = httpClients.CreateClient("user");
                using var reqMsg = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/logout")
                {
                    Content = JsonContent.Create(new { sessionId = current.SessionId })
                };
                reqMsg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", current.AccessToken);
                try { await userClient.SendAsync(reqMsg, ct); } catch { /* nettoyage local garanti */ }
            }

            ClearSessionCookie(http);
            return Results.NoContent();
        });

        group.MapGet("/session", (HttpContext http, IDataProtectionProvider dataProtection) =>
        {
            var current = ReadSessionCookie(http, dataProtection);
            if (current is null)
                return Results.Ok(new { authenticated = false });

            return Results.Ok(new
            {
                authenticated = true,
                sessionId = current.SessionId,
                accessTokenExpiresAt = current.AccessTokenExpiresAt,
                user = current.User
            });
        });
    }

    public static bool ValidateCsrf(HttpContext http)
    {
        var cookie = http.Request.Cookies[CsrfCookieName];
        var header = http.Request.Headers[CsrfHeaderName].ToString();
        if (string.IsNullOrWhiteSpace(cookie) || string.IsNullOrWhiteSpace(header))
            return false;

        var cookieBytes = System.Text.Encoding.UTF8.GetBytes(cookie);
        var headerBytes = System.Text.Encoding.UTF8.GetBytes(header);
        return cookieBytes.Length == headerBytes.Length &&
               CryptographicOperations.FixedTimeEquals(cookieBytes, headerBytes);
    }

    private static void WriteSessionCookie(
        HttpContext http,
        IDataProtectionProvider dataProtection,
        BffUserTokenPayload payload,
        bool secure)
    {
        var protector = dataProtection.CreateProtector(ProtectorPurpose);
        var serialized = JsonSerializer.Serialize(payload);
        var encrypted = protector.Protect(serialized);

        http.Response.Cookies.Append(SessionCookieName, encrypted, new CookieOptions
        {
            HttpOnly = true,
            Secure = secure,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            Expires = payload.RefreshTokenExpiresAt,
            IsEssential = true
        });
    }

    private static BffUserTokenPayload? ReadSessionCookie(HttpContext http, IDataProtectionProvider dataProtection)
    {
        if (!http.Request.Cookies.TryGetValue(SessionCookieName, out var encrypted) || string.IsNullOrWhiteSpace(encrypted))
            return null;

        try
        {
            var protector = dataProtection.CreateProtector(ProtectorPurpose);
            var json = protector.Unprotect(encrypted);
            return JsonSerializer.Deserialize<BffUserTokenPayload>(json);
        }
        catch
        {
            return null;
        }
    }

    private static void ClearSessionCookie(HttpContext http) =>
        http.Response.Cookies.Delete(SessionCookieName, new CookieOptions { Path = "/" });

    public sealed record BffLoginRequest(string Identifier, string Password);

    private sealed record BffUserTokenPayload(
        string AccessToken,
        DateTime AccessTokenExpiresAt,
        string RefreshToken,
        DateTimeOffset RefreshTokenExpiresAt,
        Guid SessionId,
        JsonElement User);
}
