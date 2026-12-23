using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace GPOE26.ServiceDefaults.Storage;

/// <summary>
/// Abstraction de stockage objet pour les fichiers binaires (PDF de cours, figures extraites, copies et images du tuteur — lot C13).
/// Permet de basculer sans changement de code entre le disque local (développement) et un bucket S3/R2/MinIO (production).
/// </summary>
public interface IObjectStorage
{
    Task PutAsync(string key, Stream content, string contentType, CancellationToken ct = default);
    Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default);
    Task<bool> ExistsAsync(string key, CancellationToken ct = default);
    Task DeleteAsync(string key, CancellationToken ct = default);
}

public sealed class ObjectStorageOptions
{
    public const string SectionName = "Storage";

    /// <summary>"Local" (par défaut) ou "S3" (AWS S3, Cloudflare R2, MinIO, GCS interopérable).</summary>
    public string Provider { get; set; } = "Local";

    /// <summary>Répertoire racine sur disque quand Provider = Local.</summary>
    public string LocalRoot { get; set; } = "wwwroot";

    /// <summary>URL de base du service S3 compatible (ex. https://s3.eu-west-1.amazonaws.com ou http://localhost:9000).</summary>
    public string? Endpoint { get; set; }

    public string? Bucket { get; set; }
    public string Region { get; set; } = "us-east-1";
    public string? AccessKey { get; set; }
    public string? SecretKey { get; set; }
    public string? KeyPrefix { get; set; }
}

public static class ObjectStorageKey
{
    /// <summary>Normalise une clé objet et bloque toute traversée de répertoire.</summary>
    public static string Normalize(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("La clé d'objet ne peut pas être vide.", nameof(key));

        var cleaned = key.Replace('\\', '/').Trim().TrimStart('/');
        if (cleaned.Length == 0 || cleaned.Contains('\0'))
            throw new ArgumentException("Clé d'objet invalide.", nameof(key));

        var segments = cleaned.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".." || s.Contains(':')))
            throw new ArgumentException("La clé d'objet contient un segment interdit.", nameof(key));

        return string.Join('/', segments);
    }
}

/// <summary>Stockage local sur disque, protégé contre la traversée de chemin et à écriture atomique.</summary>
public sealed class LocalDiskObjectStorage : IObjectStorage
{
    private readonly string _rootFullPath;

    public LocalDiskObjectStorage(string rootPath)
    {
        _rootFullPath = Path.GetFullPath(rootPath);
        Directory.CreateDirectory(_rootFullPath);
    }

    public async Task PutAsync(string key, Stream content, string contentType, CancellationToken ct = default)
    {
        var fullPath = ResolveSafePath(key);
        var dir = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(dir);

        var tempPath = Path.Combine(dir, $".{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await content.CopyToAsync(fs, ct);
            }
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    public Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default)
    {
        var fullPath = ResolveSafePath(key);
        if (!File.Exists(fullPath))
            return Task.FromResult<Stream?>(null);

        Stream stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Task.FromResult<Stream?>(stream);
    }

    public Task<bool> ExistsAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(File.Exists(ResolveSafePath(key)));

    public Task DeleteAsync(string key, CancellationToken ct = default)
    {
        var fullPath = ResolveSafePath(key);
        if (File.Exists(fullPath))
            File.Delete(fullPath);
        return Task.CompletedTask;
    }

    private string ResolveSafePath(string key)
    {
        var normalized = ObjectStorageKey.Normalize(key);
        var combined = Path.GetFullPath(Path.Combine(_rootFullPath, normalized.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSep = _rootFullPath.EndsWith(Path.DirectorySeparatorChar)
            ? _rootFullPath
            : _rootFullPath + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(rootWithSep, StringComparison.Ordinal))
            throw new InvalidOperationException("Accès en dehors de la racine de stockage refusé.");
        return combined;
    }
}

/// <summary>
/// Client S3 compatible léger utilisant AWS Signature V4 (sans dépendance SDK externe).
/// Compatible AWS S3, Cloudflare R2, MinIO, Scaleway Object Storage et GCS interopérable.
/// </summary>
public sealed class S3CompatibleObjectStorage(
    HttpClient http,
    IOptions<ObjectStorageOptions> options,
    TimeProvider? time = null) : IObjectStorage
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task PutAsync(string key, Stream content, string contentType, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        var payload = ms.ToArray();
        var payloadHash = Sha256Hex(payload);

        using var request = CreateSignedRequest(HttpMethod.Put, key, payloadHash, contentType);
        request.Content = new ByteArrayContent(payload);
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(
            string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType);

        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default)
    {
        using var request = CreateSignedRequest(HttpMethod.Get, key, EmptyPayloadHash);
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            return null;
        }
        response.EnsureSuccessStatusCode();
        var ms = new MemoryStream();
        using (response)
            await response.Content.CopyToAsync(ms, ct);
        ms.Position = 0;
        return ms;
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct = default)
    {
        using var request = CreateSignedRequest(HttpMethod.Head, key, EmptyPayloadHash);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    public async Task DeleteAsync(string key, CancellationToken ct = default)
    {
        using var request = CreateSignedRequest(HttpMethod.Delete, key, EmptyPayloadHash);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return;
        response.EnsureSuccessStatusCode();
    }

    private const string EmptyPayloadHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    private HttpRequestMessage CreateSignedRequest(HttpMethod method, string key, string payloadHash, string? contentType = null)
    {
        var cfg = options.Value;
        if (string.IsNullOrWhiteSpace(cfg.Endpoint) || string.IsNullOrWhiteSpace(cfg.Bucket)
            || string.IsNullOrWhiteSpace(cfg.AccessKey) || string.IsNullOrWhiteSpace(cfg.SecretKey))
            throw new InvalidOperationException("La configuration Storage:S3 (Endpoint, Bucket, AccessKey, SecretKey) est incomplète.");

        var normalizedKey = ObjectStorageKey.Normalize(key);
        var prefixed = string.IsNullOrWhiteSpace(cfg.KeyPrefix)
            ? normalizedKey
            : $"{ObjectStorageKey.Normalize(cfg.KeyPrefix)}/{normalizedKey}";

        var endpoint = new Uri(cfg.Endpoint.TrimEnd('/') + "/");
        var encodedBucket = Uri.EscapeDataString(cfg.Bucket.Trim());
        var encodedKey = string.Join('/', prefixed.Split('/').Select(Uri.EscapeDataString));
        var canonicalUri = $"/{encodedBucket}/{encodedKey}";
        var fullUri = new Uri(endpoint, canonicalUri.TrimStart('/'));

        var request = new HttpRequestMessage(method, fullUri);
        var utcNow = _time.GetUtcNow().UtcDateTime;
        SignRequest(request, canonicalUri, payloadHash, cfg.Region, cfg.AccessKey, cfg.SecretKey, utcNow);
        return request;
    }

    /// <summary>Signe une requête HTTP selon AWS Signature Version 4 (service s3).</summary>
    public static void SignRequest(
        HttpRequestMessage request,
        string canonicalUri,
        string payloadHash,
        string region,
        string accessKey,
        string secretKey,
        DateTime utcNow)
    {
        var amzDate = utcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = utcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var host = request.RequestUri!.IsDefaultPort
            ? request.RequestUri.Host
            : $"{request.RequestUri.Host}:{request.RequestUri.Port}";

        request.Headers.Host = host;
        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);

        var canonicalHeaders = $"host:{host}\nx-amz-content-sha256:{payloadHash}\nx-amz-date:{amzDate}\n";
        const string signedHeaders = "host;x-amz-content-sha256;x-amz-date";
        var canonicalRequest = $"{request.Method.Method}\n{canonicalUri}\n\n{canonicalHeaders}\n{signedHeaders}\n{payloadHash}";

        var credentialScope = $"{dateStamp}/{region}/s3/aws4_request";
        var stringToSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{credentialScope}\n{Sha256Hex(Encoding.UTF8.GetBytes(canonicalRequest))}";

        var kDate = HmacSha256(Encoding.UTF8.GetBytes("AWS4" + secretKey), dateStamp);
        var kRegion = HmacSha256(kDate, region);
        var kService = HmacSha256(kRegion, "s3");
        var kSigning = HmacSha256(kService, "aws4_request");
        var signature = Convert.ToHexString(HmacSha256(kSigning, stringToSign)).ToLowerInvariant();

        var authorization = $"AWS4-HMAC-SHA256 Credential={accessKey}/{credentialScope}, SignedHeaders={signedHeaders}, Signature={signature}";
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
    }

    private static string Sha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static byte[] HmacSha256(byte[] key, string data)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
    }
}

public static class ObjectStorageExtensions
{
    public static IServiceCollection AddObjectStorage(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        services.Configure<ObjectStorageOptions>(configuration.GetSection(ObjectStorageOptions.SectionName));
        var opts = configuration.GetSection(ObjectStorageOptions.SectionName).Get<ObjectStorageOptions>() ?? new();

        if (string.Equals(opts.Provider, "S3", StringComparison.OrdinalIgnoreCase))
        {
            services.AddHttpClient<S3CompatibleObjectStorage>();
            services.AddScoped<IObjectStorage>(sp => sp.GetRequiredService<S3CompatibleObjectStorage>());
        }
        else
        {
            var root = Path.IsPathRooted(opts.LocalRoot)
                ? opts.LocalRoot
                : Path.Combine(environment.ContentRootPath, opts.LocalRoot);
            services.AddSingleton<IObjectStorage>(new LocalDiskObjectStorage(root));
        }

        return services;
    }
}
