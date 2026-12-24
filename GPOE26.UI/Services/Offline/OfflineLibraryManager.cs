using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GPOE26.UI.Models;

namespace GPOE26.UI.Services.Offline;

/// <summary>
/// Gestionnaire de bibliothèque hors connexion :
/// - Enregistre automatiquement les articles découverts/ouverts, leurs figures et leurs PDF sur disque ;
/// - Suit les documents/cours ouverts, leurs PDF sources et les explications de l'agent ;
/// - Permet de relire hors connexion et de supprimer sélectivement un article, un document ou
///   uniquement les explications de l'agent en libérant l'espace disque correspondant.
/// </summary>
public sealed class OfflineLibraryManager
{
    public const string OfflineHost = "offline.gpoe26.local";
    public const string ArticleKeyPrefix = "offline:article:";
    public const string CourseIndexPrefix = "offline:course:";
    public const string DiscoveryFeedPrefix = "offline:discover:";
    public const string LatestDiscoveryKey = "offline:discover:latest";
    public const string CourseCachePrefix = "course:";
    public const string TutorCachePrefix = "tutor:";

    private readonly IOfflineKeyValueStore _store;
    private readonly string _filesRoot;

    public OfflineLibraryManager(IOfflineKeyValueStore store, string filesRoot)
    {
        _store = store;
        _filesRoot = Path.GetFullPath(filesRoot);
        Directory.CreateDirectory(_filesRoot);
    }

    /// <summary>Dossier racine des fichiers hors connexion (mappé sur https://offline.gpoe26.local dans WebView2).</summary>
    public string FilesRoot => _filesRoot;

    public static string ArticleKey(string paperId) => $"{ArticleKeyPrefix}{SanitizeId(paperId)}";
    public static string CourseIndexKey(Guid courseId) => $"{CourseIndexPrefix}{courseId:N}";
    public static string CourseCacheKey(Guid courseId) => $"{CourseCachePrefix}{courseId}";
    public static string TutorCacheKey(Guid courseId) => $"{TutorCachePrefix}{courseId}";

    /// <summary>Construit l'URL locale WebView2 pour un chemin relatif stocké dans <see cref="FilesRoot"/>.</summary>
    public static string? ToOfflineUrl(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        return $"https://{OfflineHost}/{normalized}";
    }

    // ── Découverte arXiv hors connexion ─────────────────────────────────────────────

    public async Task SaveDiscoveryFeedAsync(Guid userId, string query, string mode, ExplorerSearchResult result)
    {
        var feed = new OfflineDiscoveryFeed(query.Trim(), NormalizeMode(mode), result, DateTime.UtcNow);
        await _store.PutRecordAsync(userId, DiscoveryFeedKey(feed.Query, feed.Mode), feed);
        await _store.PutRecordAsync(userId, LatestDiscoveryKey, feed);
    }

    public async Task<OfflineDiscoveryFeed?> GetDiscoveryFeedAsync(Guid userId, string query, string mode)
    {
        var exact = await _store.GetRecordAsync<OfflineDiscoveryFeed>(userId, DiscoveryFeedKey(query.Trim(), NormalizeMode(mode)));
        if (exact is not null) return exact.Value;
        var latest = await _store.GetRecordAsync<OfflineDiscoveryFeed>(userId, LatestDiscoveryKey);
        return latest?.Value;
    }

    // ── Articles scientifiques (métadonnées + figure + PDF) ─────────────────────────

    public async Task<OfflineArticleEntry> RecordArticleOpenedAsync(
        Guid userId,
        ExplorerPaper paper,
        string? reason = null,
        bool? savedByUser = null)
    {
        var key = ArticleKey(paper.Id);
        var existing = (await _store.GetRecordAsync<OfflineArticleEntry>(userId, key))?.Value;
        var now = DateTime.UtcNow;

        var entry = new OfflineArticleEntry(
            Paper: paper,
            Reason: reason ?? existing?.Reason,
            SavedByUser: savedByUser ?? existing?.SavedByUser ?? false,
            LocalFigureRelativePath: existing?.LocalFigureRelativePath,
            LocalPdfRelativePath: existing?.LocalPdfRelativePath,
            TotalBytes: existing?.TotalBytes ?? EstimateJsonBytes(paper),
            SavedAt: existing?.SavedAt ?? now,
            LastOpenedAt: now,
            Detail: existing?.Detail,
            Overview: existing?.Overview,
            ExtractedFullText: existing?.ExtractedFullText);

        entry = entry with { TotalBytes = ComputeArticleBytes(entry) };
        await _store.PutRecordAsync(userId, key, entry);
        return entry;
    }

    public async Task<OfflineArticleEntry?> SaveArticleEnrichmentAsync(
        Guid userId,
        string paperId,
        PaperDetail? detail = null,
        PaperOverview? overview = null,
        string? extractedFullText = null)
    {
        var key = ArticleKey(paperId);
        var existing = (await _store.GetRecordAsync<OfflineArticleEntry>(userId, key))?.Value;
        if (existing is null) return null;

        var updated = existing with
        {
            Detail = detail ?? existing.Detail,
            Overview = overview ?? existing.Overview,
            ExtractedFullText = !string.IsNullOrWhiteSpace(extractedFullText) ? extractedFullText : existing.ExtractedFullText
        };
        updated = updated with { TotalBytes = ComputeArticleBytes(updated) };
        await _store.PutRecordAsync(userId, key, updated);
        return updated;
    }

    public async Task<OfflineArticleEntry?> GetArticleAsync(Guid userId, string paperId) =>
        (await _store.GetRecordAsync<OfflineArticleEntry>(userId, ArticleKey(paperId)))?.Value;

    public async Task<OfflineArticleEntry?> SaveArticleFigureAsync(
        Guid userId,
        ExplorerPaper paper,
        byte[] bytes,
        string? contentType)
    {
        if (bytes.Length == 0) return null;
        var entry = await RecordArticleOpenedAsync(userId, paper);
        var ext = ExtensionFromContentType(contentType, paper.ThumbnailUrl);
        var rel = Path.Combine(userId.ToString("N"), "papers", $"{SanitizeId(paper.Id)}-fig{ext}").Replace('\\', '/');
        await WriteFileAtomicallyAsync(rel, bytes);

        var updated = entry with { LocalFigureRelativePath = rel };
        updated = updated with { TotalBytes = ComputeArticleBytes(updated) };
        await _store.PutRecordAsync(userId, ArticleKey(paper.Id), updated);
        return updated;
    }

    public async Task<OfflineArticleEntry?> SaveArticlePdfAsync(
        Guid userId,
        ExplorerPaper paper,
        byte[] pdfBytes)
    {
        if (pdfBytes.Length == 0) return null;
        var entry = await RecordArticleOpenedAsync(userId, paper);
        var rel = Path.Combine(userId.ToString("N"), "papers", $"{SanitizeId(paper.Id)}.pdf").Replace('\\', '/');
        await WriteFileAtomicallyAsync(rel, pdfBytes);

        var updated = entry with { LocalPdfRelativePath = rel };
        updated = updated with { TotalBytes = ComputeArticleBytes(updated) };
        await _store.PutRecordAsync(userId, ArticleKey(paper.Id), updated);
        return updated;
    }

    public async Task<bool> DeleteArticleAsync(Guid userId, string paperId)
    {
        var key = ArticleKey(paperId);
        var existing = (await _store.GetRecordAsync<OfflineArticleEntry>(userId, key))?.Value;
        if (existing is null) return false;

        TryDeleteRelativeFile(existing.LocalFigureRelativePath);
        TryDeleteRelativeFile(existing.LocalPdfRelativePath);
        await _store.DeleteRecordAsync(userId, key);
        return true;
    }

    // ── Documents / cours & explications de l'agent ─────────────────────────────────

    public async Task<OfflineCourseEntry> RecordCourseOpenedAsync(
        Guid userId,
        CourseDetail course,
        TutorConversation? conversation = null)
    {
        var key = CourseIndexKey(course.Id);
        var existing = (await _store.GetRecordAsync<OfflineCourseEntry>(userId, key))?.Value;
        var pdfs = existing?.LocalPdfRelativePaths ?? [];
        var docBytes = EstimateJsonBytes(course) + SumFileBytes(pdfs);
        var msgCount = conversation?.Messages.Count ?? existing?.AgentMessageCount ?? 0;
        var agentBytes = conversation is not null ? EstimateJsonBytes(conversation) : existing?.AgentBytes ?? 0;

        var entry = new OfflineCourseEntry(
            CourseId: course.Id,
            Title: course.Title,
            Subject: course.Subject,
            HasLocalDocument: true,
            LocalPdfRelativePaths: pdfs,
            AgentMessageCount: msgCount,
            DocumentBytes: docBytes,
            AgentBytes: agentBytes,
            LastOpenedAt: DateTime.UtcNow);

        await _store.PutRecordAsync(userId, key, entry);
        return entry;
    }

    public async Task<OfflineCourseEntry> SaveCourseSourcePdfAsync(
        Guid userId,
        CourseDetail course,
        Guid sourceId,
        byte[] pdfBytes)
    {
        var entry = await RecordCourseOpenedAsync(userId, course);
        if (pdfBytes.Length == 0) return entry;

        var rel = Path.Combine(userId.ToString("N"), "courses", course.Id.ToString("N"), $"{sourceId:N}.pdf").Replace('\\', '/');
        await WriteFileAtomicallyAsync(rel, pdfBytes);

        var pdfs = entry.LocalPdfRelativePaths.Contains(rel, StringComparer.OrdinalIgnoreCase)
            ? entry.LocalPdfRelativePaths
            : [.. entry.LocalPdfRelativePaths, rel];

        var updated = entry with
        {
            HasLocalDocument = true,
            LocalPdfRelativePaths = pdfs,
            DocumentBytes = EstimateJsonBytes(course) + SumFileBytes(pdfs),
            LastOpenedAt = DateTime.UtcNow
        };
        await _store.PutRecordAsync(userId, CourseIndexKey(course.Id), updated);
        return updated;
    }

    public async Task<OfflineCourseEntry> RecordAgentExplanationsAsync(
        Guid userId,
        Guid courseId,
        string title,
        string subject,
        TutorConversation conversation)
    {
        var key = CourseIndexKey(courseId);
        var existing = (await _store.GetRecordAsync<OfflineCourseEntry>(userId, key))?.Value;
        var hasMessages = conversation.Messages.Count > 0;
        var agentBytes = hasMessages ? EstimateJsonBytes(conversation) : 0;

        var entry = new OfflineCourseEntry(
            CourseId: courseId,
            Title: string.IsNullOrWhiteSpace(title) ? existing?.Title ?? "Document" : title,
            Subject: string.IsNullOrWhiteSpace(subject) ? existing?.Subject ?? "" : subject,
            HasLocalDocument: existing?.HasLocalDocument ?? false,
            LocalPdfRelativePaths: existing?.LocalPdfRelativePaths ?? [],
            AgentMessageCount: conversation.Messages.Count,
            DocumentBytes: existing?.DocumentBytes ?? 0,
            AgentBytes: agentBytes,
            LastOpenedAt: DateTime.UtcNow);

        if (!entry.HasLocalDocument && !entry.HasAgentExplanations)
            await _store.DeleteRecordAsync(userId, key);
        else
            await _store.PutRecordAsync(userId, key, entry);

        return entry;
    }

    /// <summary>
    /// Supprime la copie hors connexion d'un document (contenu + PDF sources sur disque),
    /// avec la possibilité de supprimer aussi les explications de l'agent associées ou de les garder.
    /// </summary>
    public async Task DeleteCourseDocumentAsync(Guid userId, Guid courseId, bool alsoDeleteAgentExplanations)
    {
        var key = CourseIndexKey(courseId);
        var existing = (await _store.GetRecordAsync<OfflineCourseEntry>(userId, key))?.Value;

        if (existing is not null)
        {
            foreach (var rel in existing.LocalPdfRelativePaths)
                TryDeleteRelativeFile(rel);
        }
        TryDeleteDirectory(Path.Combine(userId.ToString("N"), "courses", courseId.ToString("N")));

        await _store.DeleteRecordAsync(userId, CourseCacheKey(courseId));
        await _store.DeleteRecordAsync(userId, $"quiz:{courseId}");
        await _store.DeleteRecordAsync(userId, $"problems:{courseId}");

        if (alsoDeleteAgentExplanations)
        {
            await _store.DeleteRecordAsync(userId, TutorCacheKey(courseId));
            await _store.DeleteRecordAsync(userId, key);
            return;
        }

        if (existing is not null && existing.HasAgentExplanations)
        {
            var remaining = existing with
            {
                HasLocalDocument = false,
                LocalPdfRelativePaths = [],
                DocumentBytes = 0
            };
            await _store.PutRecordAsync(userId, key, remaining);
        }
        else
        {
            await _store.DeleteRecordAsync(userId, key);
        }
    }

    /// <summary>
    /// Supprime uniquement la copie locale des explications/discussions de l'agent pour ce document,
    /// en conservant le document lui-même lisible hors connexion s'il est présent.
    /// </summary>
    public async Task DeleteAgentExplanationsAsync(Guid userId, Guid courseId)
    {
        await _store.DeleteRecordAsync(userId, TutorCacheKey(courseId));

        var key = CourseIndexKey(courseId);
        var existing = (await _store.GetRecordAsync<OfflineCourseEntry>(userId, key))?.Value;
        if (existing is null) return;

        if (existing.HasLocalDocument)
        {
            var updated = existing with { AgentMessageCount = 0, AgentBytes = 0 };
            await _store.PutRecordAsync(userId, key, updated);
        }
        else
        {
            await _store.DeleteRecordAsync(userId, key);
        }
    }

    /// <summary>Supprime tous les articles, documents et explications enregistrés hors connexion pour cet utilisateur.</summary>
    public async Task ClearAllOfflineDataAsync(Guid userId)
    {
        await _store.DeleteByPrefixAsync(userId, ArticleKeyPrefix);
        await _store.DeleteByPrefixAsync(userId, CourseIndexPrefix);
        await _store.DeleteByPrefixAsync(userId, DiscoveryFeedPrefix);
        await _store.DeleteByPrefixAsync(userId, CourseCachePrefix);
        await _store.DeleteByPrefixAsync(userId, TutorCachePrefix);
        await _store.DeleteByPrefixAsync(userId, "quiz:");
        await _store.DeleteByPrefixAsync(userId, "problems:");
        TryDeleteDirectory(userId.ToString("N"));
    }

    // ── Consultation & inventaire local ─────────────────────────────────────────────

    public async Task<OfflineLibrarySummary> GetSummaryAsync(Guid userId)
    {
        var articleKeys = await _store.ListKeysByPrefixAsync(userId, ArticleKeyPrefix);
        var articles = new List<OfflineArticleEntry>(articleKeys.Count);
        foreach (var k in articleKeys)
        {
            var rec = await _store.GetRecordAsync<OfflineArticleEntry>(userId, k);
            if (rec?.Value is { } item) articles.Add(item);
        }

        var courseKeys = await _store.ListKeysByPrefixAsync(userId, CourseIndexPrefix);
        var courses = new List<OfflineCourseEntry>(courseKeys.Count);
        foreach (var k in courseKeys)
        {
            var rec = await _store.GetRecordAsync<OfflineCourseEntry>(userId, k);
            if (rec?.Value is { } item && (item.HasLocalDocument || item.HasAgentExplanations))
                courses.Add(item);
        }

        articles = articles.OrderByDescending(a => a.LastOpenedAt).ToList();
        courses = courses.OrderByDescending(c => c.LastOpenedAt).ToList();
        var total = articles.Sum(a => a.TotalBytes) + courses.Sum(c => c.TotalBytes);
        return new OfflineLibrarySummary(articles, courses, total);
    }

    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024L * 1024L => $"{bytes / (1024.0 * 1024.0):0.#} Mo",
        >= 1024L => $"{bytes / 1024.0:0} Ko",
        > 0 => $"{bytes} o",
        _ => "0 Ko"
    };

    // ── Helpers internes sécurisés ──────────────────────────────────────────────────

    public static string SanitizeId(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "item";
        var sb = new StringBuilder(id.Length);
        foreach (var ch in id)
        {
            if (char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_') sb.Append(ch);
            else sb.Append('_');
        }
        var clean = sb.ToString().Trim('.');
        if (clean.Length == 0 || clean.Contains("..", StringComparison.Ordinal))
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..16].ToLowerInvariant();
        return clean.Length > 80 ? clean[..80] : clean;
    }

    private static string DiscoveryFeedKey(string query, string mode)
    {
        var norm = $"{mode}:{query.Trim().ToLowerInvariant()}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(norm)))[..16].ToLowerInvariant();
        return $"{DiscoveryFeedPrefix}{hash}";
    }

    private static string NormalizeMode(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        "latest" => "latest",
        "saved" => "saved",
        _ => "for-you"
    };

    private static string ExtensionFromContentType(string? contentType, string? url)
    {
        if (contentType is not null)
        {
            if (contentType.Contains("webp", StringComparison.OrdinalIgnoreCase)) return ".webp";
            if (contentType.Contains("jpeg", StringComparison.OrdinalIgnoreCase) || contentType.Contains("jpg", StringComparison.OrdinalIgnoreCase)) return ".jpg";
            if (contentType.Contains("png", StringComparison.OrdinalIgnoreCase)) return ".png";
        }
        if (url is not null)
        {
            var ext = Path.GetExtension(url.Split('?')[0]).ToLowerInvariant();
            if (ext is ".png" or ".jpg" or ".jpeg" or ".webp") return ext;
        }
        return ".png";
    }

    private string ResolveSafePath(string relativePath)
    {
        var full = Path.GetFullPath(Path.Combine(_filesRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(_filesRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(full, _filesRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Chemin de fichier hors connexion invalide.");
        }
        return full;
    }

    private async Task WriteFileAtomicallyAsync(string relativePath, byte[] bytes)
    {
        var full = ResolveSafePath(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var tmp = full + ".tmp";
        await File.WriteAllBytesAsync(tmp, bytes);
        File.Move(tmp, full, overwrite: true);
    }

    private void TryDeleteRelativeFile(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return;
        try
        {
            var full = ResolveSafePath(relativePath);
            if (File.Exists(full)) File.Delete(full);
        }
        catch { /* fichier déjà supprimé ou verrouillé */ }
    }

    private void TryDeleteDirectory(string relativeDir)
    {
        try
        {
            var full = ResolveSafePath(relativeDir);
            if (Directory.Exists(full)) Directory.Delete(full, recursive: true);
        }
        catch { }
    }

    private long ComputeArticleBytes(OfflineArticleEntry entry) =>
        EstimateJsonBytes(entry.Paper) + FileSize(entry.LocalFigureRelativePath) + FileSize(entry.LocalPdfRelativePath);

    private long SumFileBytes(IReadOnlyList<string> paths)
    {
        long total = 0;
        foreach (var p in paths) total += FileSize(p);
        return total;
    }

    private long FileSize(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return 0;
        try
        {
            var full = ResolveSafePath(relativePath);
            return File.Exists(full) ? new FileInfo(full).Length : 0;
        }
        catch { return 0; }
    }

    private static long EstimateJsonBytes<T>(T value) =>
        Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
}
