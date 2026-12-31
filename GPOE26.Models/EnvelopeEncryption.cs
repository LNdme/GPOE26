using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace GPOE26.Models;

public sealed class ModelsEncryptionOptions
{
    public const string SectionName = "Models:Encryption";

    public string ActiveKeyVersion { get; set; } = "v1";

    /// <summary>
    /// Clés maîtres indexées par KeyVersion (base64 d'une clé 256 bits, ou texte dérivé SHA-256 en dev).
    /// Fournies hors base (coffre de secrets / variables d'environnement).
    /// </summary>
    public Dictionary<string, string> MasterKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record EncryptedEnvelopePayload(
    string KeyVersion,
    string WrappedDek,
    string DekNonce,
    string DekTag,
    string Ciphertext,
    string DataNonce,
    string DataTag);

public interface IKeyEnvelopeEncryptor
{
    string ActiveKeyVersion { get; }
    (string EnvelopeJson, string KeyVersion) Encrypt(string plaintextSecret);
    string Decrypt(string envelopeJson);
    (string EnvelopeJson, string KeyVersion) RewrapDek(string envelopeJson, string targetKeyVersion);
}

/// <summary>
/// Chiffrement par enveloppe AES-256-GCM (ADR-0006) :
/// 1) Une clé de données (DEK) AES-256 aléatoire chiffre le secret utilisateur.
/// 2) La clé maître (KEK identifiée par KeyVersion, hors DB) enveloppe la DEK.
/// 3) La rotation de clé maître ré-enveloppe uniquement la DEK sans déchiffrer le secret utilisateur.
/// </summary>
public sealed class AesGcmEnvelopeEncryptor(IOptions<ModelsEncryptionOptions> options) : IKeyEnvelopeEncryptor
{
    private const int KeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    public string ActiveKeyVersion => options.Value.ActiveKeyVersion;

    public (string EnvelopeJson, string KeyVersion) Encrypt(string plaintextSecret)
    {
        if (string.IsNullOrWhiteSpace(plaintextSecret))
            throw new ArgumentException("Le secret à chiffrer ne peut pas être vide.", nameof(plaintextSecret));

        var version = options.Value.ActiveKeyVersion;
        var kek = ResolveMasterKey(version);

        var dek = RandomNumberGenerator.GetBytes(KeyBytes);
        try
        {
            var dataNonce = RandomNumberGenerator.GetBytes(NonceBytes);
            var plaintextBytes = Encoding.UTF8.GetBytes(plaintextSecret);
            var ciphertext = new byte[plaintextBytes.Length];
            var dataTag = new byte[TagBytes];

            using (var dataAes = new AesGcm(dek, TagBytes))
            {
                dataAes.Encrypt(dataNonce, plaintextBytes, ciphertext, dataTag);
            }

            var (wrappedDek, dekNonce, dekTag) = WrapDek(dek, kek);
            var envelope = new EncryptedEnvelopePayload(
                KeyVersion: version,
                WrappedDek: Convert.ToBase64String(wrappedDek),
                DekNonce: Convert.ToBase64String(dekNonce),
                DekTag: Convert.ToBase64String(dekTag),
                Ciphertext: Convert.ToBase64String(ciphertext),
                DataNonce: Convert.ToBase64String(dataNonce),
                DataTag: Convert.ToBase64String(dataTag));

            return (JsonSerializer.Serialize(envelope), version);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    public string Decrypt(string envelopeJson)
    {
        var envelope = JsonSerializer.Deserialize<EncryptedEnvelopePayload>(envelopeJson)
            ?? throw new InvalidOperationException("Enveloppe de chiffrement invalide.");

        var kek = ResolveMasterKey(envelope.KeyVersion);
        var dek = UnwrapDek(envelope, kek);
        try
        {
            var ciphertext = Convert.FromBase64String(envelope.Ciphertext);
            var dataNonce = Convert.FromBase64String(envelope.DataNonce);
            var dataTag = Convert.FromBase64String(envelope.DataTag);
            var plaintext = new byte[ciphertext.Length];

            using var dataAes = new AesGcm(dek, TagBytes);
            dataAes.Decrypt(dataNonce, ciphertext, dataTag, plaintext);
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    public (string EnvelopeJson, string KeyVersion) RewrapDek(string envelopeJson, string targetKeyVersion)
    {
        var envelope = JsonSerializer.Deserialize<EncryptedEnvelopePayload>(envelopeJson)
            ?? throw new InvalidOperationException("Enveloppe de chiffrement invalide.");

        var oldKek = ResolveMasterKey(envelope.KeyVersion);
        var newKek = ResolveMasterKey(targetKeyVersion);
        var dek = UnwrapDek(envelope, oldKek);
        try
        {
            var (wrappedDek, dekNonce, dekTag) = WrapDek(dek, newKek);
            var rewrapped = envelope with
            {
                KeyVersion = targetKeyVersion,
                WrappedDek = Convert.ToBase64String(wrappedDek),
                DekNonce = Convert.ToBase64String(dekNonce),
                DekTag = Convert.ToBase64String(dekTag)
            };
            return (JsonSerializer.Serialize(rewrapped), targetKeyVersion);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
            CryptographicOperations.ZeroMemory(oldKek);
            CryptographicOperations.ZeroMemory(newKek);
        }
    }

    private static (byte[] Wrapped, byte[] Nonce, byte[] Tag) WrapDek(byte[] dek, byte[] kek)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var wrapped = new byte[dek.Length];
        var tag = new byte[TagBytes];
        using var kekAes = new AesGcm(kek, TagBytes);
        kekAes.Encrypt(nonce, dek, wrapped, tag);
        return (wrapped, nonce, tag);
    }

    private static byte[] UnwrapDek(EncryptedEnvelopePayload envelope, byte[] kek)
    {
        var wrapped = Convert.FromBase64String(envelope.WrappedDek);
        var nonce = Convert.FromBase64String(envelope.DekNonce);
        var tag = Convert.FromBase64String(envelope.DekTag);
        var dek = new byte[wrapped.Length];
        using var kekAes = new AesGcm(kek, TagBytes);
        kekAes.Decrypt(nonce, wrapped, tag, dek);
        return dek;
    }

    private byte[] ResolveMasterKey(string version)
    {
        if (!options.Value.MasterKeys.TryGetValue(version, out var raw) || string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException($"Clé maître '{version}' absente de la configuration Models:Encryption:MasterKeys.");

        try
        {
            var decoded = Convert.FromBase64String(raw.Trim());
            if (decoded.Length == KeyBytes)
                return decoded;
        }
        catch (FormatException)
        {
            // Chaîne non-base64 : dérivation SHA-256 déterministe de 32 octets
        }

        return SHA256.HashData(Encoding.UTF8.GetBytes(raw.Trim()));
    }
}

public static class SecretMasking
{
    public static string MaskLast4(string rawKey)
    {
        var trimmed = rawKey.Trim();
        return trimmed.Length <= 4 ? "****" : trimmed[^4..];
    }

    public static string Redact(string text, params string?[] secrets)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var result = text;
        foreach (var secret in secrets)
        {
            if (!string.IsNullOrWhiteSpace(secret) && secret.Length >= 6)
            {
                result = result.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
            }
        }

        return result;
    }
}
