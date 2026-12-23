namespace User.Model;

public enum AccountTokenPurpose
{
    PasswordReset,
    EmailVerification
}

/// <summary>
/// Jeton à usage unique et durée limitée pour la réinitialisation de mot de passe ou la vérification d'e-mail (lot B12).
/// Seul le condensat SHA-256 du jeton est stocké en base ; le jeton brut n'est jamais persisté.
/// </summary>
public class AccountToken
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid UserId { get; set; }

    public AccountTokenPurpose Purpose { get; set; }

    public required string TokenHash { get; set; }

    public DateTime ExpiresAt { get; set; }

    public DateTime? UsedAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
