using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using User.Data;
using User.Model;

namespace User.Service;

public enum AccountTokenError
{
    None,
    InvalidOrExpired,
    WeakPassword,
    NoEmail,
    AlreadyVerified
}

/// <summary>
/// Gestion de la réinitialisation de mot de passe et de la vérification d'adresse e-mail (lot B12).
/// Les jetons bruts sont transmis par e-mail ; seul leur condensat SHA-256 est stocké en base.
/// </summary>
public sealed class AccountRecoveryService(
    UserContext db,
    IEmailSender emailSender,
    IOptions<EmailOptions> emailOptions,
    TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public static readonly TimeSpan PasswordResetTtl = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan EmailVerificationTtl = TimeSpan.FromHours(24);
    public const int MinPasswordLength = 8;

    public static string GenerateRawToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static string HashToken(string rawToken)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken.Trim()));
        return Convert.ToHexString(bytes);
    }

    /// <summary>
    /// Crée un jeton de réinitialisation si un compte correspond à l'adresse, puis envoie l'e-mail.
    /// Ne révèle jamais si l'adresse existe (anti-énumération). Retourne le jeton uniquement pour les tests unitaires internes.
    /// </summary>
    public async Task<string?> RequestPasswordResetAsync(string email, CancellationToken ct = default)
    {
        var normalized = email.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalized))
            return null;

        var user = await db.AppUsers.FirstOrDefaultAsync(u => u.Email == normalized, ct);
        if (user is null)
            return null;

        var now = _time.GetUtcNow().UtcDateTime;
        var existing = await db.AccountTokens
            .Where(t => t.UserId == user.Id && t.Purpose == AccountTokenPurpose.PasswordReset && t.UsedAt == null)
            .ToListAsync(ct);
        foreach (var old in existing)
            old.UsedAt = now;

        var rawToken = GenerateRawToken();
        db.AccountTokens.Add(new AccountToken
        {
            UserId = user.Id,
            Purpose = AccountTokenPurpose.PasswordReset,
            TokenHash = HashToken(rawToken),
            CreatedAt = now,
            ExpiresAt = now.Add(PasswordResetTtl)
        });
        await db.SaveChangesAsync(ct);

        var cfg = emailOptions.Value;
        var baseUrl = cfg.PublicBaseUrl.TrimEnd('/');
        var link = $"{baseUrl}/reinitialiser-mot-de-passe?token={Uri.EscapeDataString(rawToken)}";
        var brand = string.IsNullOrWhiteSpace(cfg.FromName) ? "GPOE26" : cfg.FromName;

        await emailSender.SendAsync(
            normalized,
            $"[{brand}] Réinitialisation de votre mot de passe",
            $"Bonjour {user.Username},\n\nVous avez demandé la réinitialisation de votre mot de passe sur {brand}.\n" +
            $"Utilisez ce lien (valable 30 minutes) : {link}\n\nSi vous n'êtes pas à l'origine de cette demande, ignorez simplement ce message.",
            ct);

        return rawToken;
    }

    public async Task<AccountTokenError> ResetPasswordAsync(string rawToken, string newPassword, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < MinPasswordLength)
            return AccountTokenError.WeakPassword;
        if (string.IsNullOrWhiteSpace(rawToken))
            return AccountTokenError.InvalidOrExpired;

        var now = _time.GetUtcNow().UtcDateTime;
        var hash = HashToken(rawToken);
        var token = await db.AccountTokens
            .FirstOrDefaultAsync(t => t.TokenHash == hash
                                      && t.Purpose == AccountTokenPurpose.PasswordReset
                                      && t.UsedAt == null
                                      && t.ExpiresAt > now, ct);
        if (token is null)
            return AccountTokenError.InvalidOrExpired;

        var user = await db.AppUsers.FindAsync([token.UserId], ct);
        if (user is null)
            return AccountTokenError.InvalidOrExpired;

        user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(newPassword);
        user.MustChangePassword = false;
        token.UsedAt = now;
        await db.SaveChangesAsync(ct);
        return AccountTokenError.None;
    }

    public async Task<(AccountTokenError Error, string? RawToken)> RequestEmailVerificationAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await db.AppUsers.FindAsync([userId], ct);
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
            return (AccountTokenError.NoEmail, null);
        if (user.EmailVerified)
            return (AccountTokenError.AlreadyVerified, null);

        var now = _time.GetUtcNow().UtcDateTime;
        var existing = await db.AccountTokens
            .Where(t => t.UserId == user.Id && t.Purpose == AccountTokenPurpose.EmailVerification && t.UsedAt == null)
            .ToListAsync(ct);
        foreach (var old in existing)
            old.UsedAt = now;

        var rawToken = GenerateRawToken();
        db.AccountTokens.Add(new AccountToken
        {
            UserId = user.Id,
            Purpose = AccountTokenPurpose.EmailVerification,
            TokenHash = HashToken(rawToken),
            CreatedAt = now,
            ExpiresAt = now.Add(EmailVerificationTtl)
        });
        await db.SaveChangesAsync(ct);

        var cfg = emailOptions.Value;
        var baseUrl = cfg.PublicBaseUrl.TrimEnd('/');
        var link = $"{baseUrl}/verifier-email?token={Uri.EscapeDataString(rawToken)}";
        var brand = string.IsNullOrWhiteSpace(cfg.FromName) ? "GPOE26" : cfg.FromName;

        await emailSender.SendAsync(
            user.Email,
            $"[{brand}] Vérifiez votre adresse e-mail",
            $"Bonjour {user.Username},\n\nConfirmez votre adresse e-mail sur {brand} en ouvrant ce lien (valable 24 heures) :\n{link}",
            ct);

        return (AccountTokenError.None, rawToken);
    }

    public async Task<AccountTokenError> ConfirmEmailVerificationAsync(string rawToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
            return AccountTokenError.InvalidOrExpired;

        var now = _time.GetUtcNow().UtcDateTime;
        var hash = HashToken(rawToken);
        var token = await db.AccountTokens
            .FirstOrDefaultAsync(t => t.TokenHash == hash
                                      && t.Purpose == AccountTokenPurpose.EmailVerification
                                      && t.UsedAt == null
                                      && t.ExpiresAt > now, ct);
        if (token is null)
            return AccountTokenError.InvalidOrExpired;

        var user = await db.AppUsers.FindAsync([token.UserId], ct);
        if (user is null)
            return AccountTokenError.InvalidOrExpired;

        user.EmailVerified = true;
        user.EmailVerifiedAt = now;
        token.UsedAt = now;
        await db.SaveChangesAsync(ct);
        return AccountTokenError.None;
    }

    public static string Message(AccountTokenError error) => error switch
    {
        AccountTokenError.WeakPassword => $"Le mot de passe doit contenir au moins {MinPasswordLength} caractères.",
        AccountTokenError.NoEmail => "Aucune adresse e-mail n'est associée à ce compte.",
        AccountTokenError.AlreadyVerified => "Cette adresse e-mail est déjà vérifiée.",
        AccountTokenError.InvalidOrExpired => "Ce lien est invalide ou a expiré.",
        _ => ""
    };
}
