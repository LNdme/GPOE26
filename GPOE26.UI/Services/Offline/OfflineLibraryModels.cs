using GPOE26.UI.Models;

namespace GPOE26.UI.Services.Offline;

/// <summary>Valeur relue depuis le stockage local clé/valeur avec sa date d'enregistrement UTC.</summary>
public sealed record OfflineRecord<T>(T Value, DateTime SavedAt);

/// <summary>
/// Contrat minimal de stockage clé/valeur local par utilisateur (implémenté par SQLite dans GPOE26.Windows
/// et en mémoire dans les tests unitaires).
/// </summary>
public interface IOfflineKeyValueStore
{
    Task<OfflineRecord<T>?> GetRecordAsync<T>(Guid userId, string key);
    Task PutRecordAsync<T>(Guid userId, string key, T value);
    Task DeleteRecordAsync(Guid userId, string key);
    Task<IReadOnlyList<string>> ListKeysByPrefixAsync(Guid userId, string prefix);
    Task DeleteByPrefixAsync(Guid userId, string prefix);
}

/// <summary>Article scientifique (découverte arXiv) mis en cache localement pour lecture hors connexion.</summary>
public sealed record OfflineArticleEntry(
    ExplorerPaper Paper,
    string? Reason,
    bool SavedByUser,
    string? LocalFigureRelativePath,
    string? LocalPdfRelativePath,
    long TotalBytes,
    DateTime SavedAt,
    DateTime LastOpenedAt,
    PaperDetail? Detail = null,
    PaperOverview? Overview = null,
    string? ExtractedFullText = null)
{
    public bool HasLocalPdf => !string.IsNullOrWhiteSpace(LocalPdfRelativePath);
    public bool HasLocalFigure => !string.IsNullOrWhiteSpace(LocalFigureRelativePath);
    public bool HasExtractedFullText => !string.IsNullOrWhiteSpace(ExtractedFullText);
}

/// <summary>
/// État local d'un document / cours sur ce poste : contenu du cours, PDF sources téléchargés
/// et explications/discussions de l'agent, chacun supprimable indépendamment.
/// </summary>
public sealed record OfflineCourseEntry(
    Guid CourseId,
    string Title,
    string Subject,
    bool HasLocalDocument,
    IReadOnlyList<string> LocalPdfRelativePaths,
    int AgentMessageCount,
    long DocumentBytes,
    long AgentBytes,
    DateTime LastOpenedAt)
{
    public bool HasAgentExplanations => AgentMessageCount > 0 || AgentBytes > 0;
    public long TotalBytes => DocumentBytes + AgentBytes;
}

/// <summary>Dernier flux de découverte arXiv conservé pour parcourir la découverte hors connexion.</summary>
public sealed record OfflineDiscoveryFeed(
    string Query,
    string Mode,
    ExplorerSearchResult Result,
    DateTime SavedAt);

/// <summary>Vue consolidée de tout ce qui est enregistré hors connexion sur le poste pour un utilisateur.</summary>
public sealed record OfflineLibrarySummary(
    IReadOnlyList<OfflineArticleEntry> Articles,
    IReadOnlyList<OfflineCourseEntry> Courses,
    long TotalBytes)
{
    public int TotalItems =>
        Articles.Count + Courses.Count(c => c.HasLocalDocument || c.HasAgentExplanations);
}
