using System.Collections.Concurrent;
using GPOE26.UI.Models;
using GPOE26.UI.Services;
using GPOE26.UI.Services.Offline;

namespace GPOE26.Desktop.Services;

/// <summary>
/// Orchestrateur de téléchargement en arrière-plan pour GPOE26.Windows :
/// - Dès qu'un article scientifique ou un document est ouvert, sa fiche, sa figure et son PDF
///   se téléchargent discrètement en arrière-plan (file bornée à 2 téléchargements simultanés) ;
/// - Les flux de découverte arXiv et leurs principales figures sont préchargés pour rester consultables hors connexion ;
/// - Notifie l'interface dès qu'un téléchargement démarre ou se termine.
/// </summary>
public sealed class DesktopOfflineSync
{
    public const string MediaHttpClientName = "OfflineMedia";
    private const long MaxFigureBytes = 6 * 1024 * 1024;
    private const long MaxPdfBytes = 25 * 1024 * 1024;

    private readonly IHttpClientFactory _httpFactory;
    private readonly ICourseApi _courses;
    private readonly AppSession _app;
    private readonly Connectivity _net;
    private readonly SemaphoreSlim _gate = new(2, 2);
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    public DesktopOfflineSync(
        LocalStore store,
        IHttpClientFactory httpFactory,
        ICourseApi courses,
        AppSession app,
        Connectivity net)
    {
        _httpFactory = httpFactory;
        _courses = courses;
        _app = app;
        _net = net;
        Library = new OfflineLibraryManager(store, Path.Combine(store.Folder, "offline"));
    }

    public OfflineLibraryManager Library { get; }

    /// <summary>Déclenché lorsqu'un document, article ou explication locale est ajouté, mis à jour ou supprimé.</summary>
    public event Action? LibraryChanged;

    /// <summary>Déclenché avec un message d'activité discret (ou null une fois terminé).</summary>
    public event Action<string?>? ActivityChanged;

    public bool IsDownloadingArticle(string paperId) =>
        _inFlight.ContainsKey($"article:{paperId}");

    /// <summary>Enregistre l'article immédiatement et lance en arrière-plan le téléchargement de sa figure et de son PDF.</summary>
    public async Task<OfflineArticleEntry> OpenOrSaveArticleAsync(
        Guid userId,
        ExplorerPaper paper,
        string? reason = null,
        bool? savedByUser = null,
        bool downloadPdf = true)
    {
        var entry = await Library.RecordArticleOpenedAsync(userId, paper, reason, savedByUser);
        NotifyLibraryChanged();

        if (!_app.IsReadOnly && _net.IsOnline)
        {
            _ = DownloadArticleAssetsInBackgroundAsync(userId, paper, entry, downloadPdf);
        }

        return entry;
    }

    /// <summary>Précharge en arrière-plan le flux de découverte et les figures publiées des premiers articles.</summary>
    public void PrefetchDiscoveryFeed(Guid userId, string query, string mode, ExplorerSearchResult result)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Library.SaveDiscoveryFeedAsync(userId, query, mode, result);
                if (_app.IsReadOnly || !_net.IsOnline) return;

                foreach (var paper in result.Papers.Where(p => !string.IsNullOrWhiteSpace(p.ThumbnailUrl)).Take(6))
                {
                    var existing = await Library.GetArticleAsync(userId, paper.Id);
                    if (existing?.HasLocalFigure == true) continue;
                    await DownloadFigureOnlyAsync(userId, paper, result.Reasons.GetValueOrDefault(paper.Id));
                }
            }
            catch { /* préchargement silencieux */ }
        });
    }

    /// <summary>Enregistre un document ouvert et télécharge en arrière-plan ses PDF sources éventuels.</summary>
    public void EnqueueCourseBackgroundCache(Guid userId, CourseDetail course, TutorConversation? conversation = null)
    {
        var key = $"course:{userId:N}:{course.Id:N}";
        if (!_inFlight.TryAdd(key, 0)) return;

        _ = Task.Run(async () =>
        {
            try
            {
                var entry = await Library.RecordCourseOpenedAsync(userId, course, conversation);
                NotifyLibraryChanged();

                var pdfSources = (course.Sources ?? []).Where(s => s.Kind == CourseSourceKind.Pdf).ToList();
                if (pdfSources.Count == 0 || _app.IsReadOnly || !_net.IsOnline) return;

                await _gate.WaitAsync();
                try
                {
                    ActivityChanged?.Invoke($"Téléchargement hors connexion : {course.Title}…");
                    foreach (var src in pdfSources)
                    {
                        var expectedRel = $"{userId:N}/courses/{course.Id:N}/{src.Id:N}.pdf";
                        if (entry.LocalPdfRelativePaths.Contains(expectedRel, StringComparer.OrdinalIgnoreCase))
                            continue;

                        var dataUrl = await _courses.SourcePdfAsync(course.Id, src.Id);
                        if (TryDecodeBase64DataUrl(dataUrl, out var pdfBytes))
                        {
                            entry = await Library.SaveCourseSourcePdfAsync(userId, course, src.Id, pdfBytes);
                            NotifyLibraryChanged();
                        }
                    }
                }
                finally
                {
                    _gate.Release();
                    ActivityChanged?.Invoke(null);
                }
            }
            catch { /* échec réseau silencieux : la fiche texte reste en cache */ }
            finally
            {
                _inFlight.TryRemove(key, out _);
            }
        });
    }

    public async Task NotifyAgentExplanationsUpdatedAsync(
        Guid userId,
        Guid courseId,
        string title,
        string subject,
        TutorConversation conversation)
    {
        await Library.RecordAgentExplanationsAsync(userId, courseId, title, subject, conversation);
        NotifyLibraryChanged();
    }

    public void NotifyLibraryChanged() => LibraryChanged?.Invoke();

    private async Task DownloadArticleAssetsInBackgroundAsync(
        Guid userId,
        ExplorerPaper paper,
        OfflineArticleEntry current,
        bool downloadPdf)
    {
        var key = $"article:{paper.Id}";
        if (!_inFlight.TryAdd(key, 0)) return;

        try
        {
            await _gate.WaitAsync();
            try
            {
                ActivityChanged?.Invoke($"Mise hors connexion : {paper.Title}…");
                var http = _httpFactory.CreateClient(MediaHttpClientName);

                if (!current.HasLocalFigure && !string.IsNullOrWhiteSpace(paper.ThumbnailUrl))
                {
                    var fig = await TryFetchBytesAsync(http, paper.ThumbnailUrl, MaxFigureBytes);
                    if (fig is not null)
                    {
                        await Library.SaveArticleFigureAsync(userId, paper, fig.Value.Bytes, fig.Value.ContentType);
                        NotifyLibraryChanged();
                    }
                }

                if (downloadPdf && !current.HasLocalPdf)
                {
                    var pdfUrl = BuildArxivPdfUrl(paper);
                    var pdf = await TryFetchBytesAsync(http, pdfUrl, MaxPdfBytes);
                    if (pdf is not null && IsPdfHeader(pdf.Value.Bytes))
                    {
                        await Library.SaveArticlePdfAsync(userId, paper, pdf.Value.Bytes);
                        NotifyLibraryChanged();
                    }
                }
            }
            finally
            {
                _gate.Release();
                ActivityChanged?.Invoke(null);
            }
        }
        catch { /* téléchargement en arrière-plan best-effort */ }
        finally
        {
            _inFlight.TryRemove(key, out _);
            NotifyLibraryChanged();
        }
    }

    private async Task DownloadFigureOnlyAsync(Guid userId, ExplorerPaper paper, string? reason)
    {
        if (string.IsNullOrWhiteSpace(paper.ThumbnailUrl)) return;
        var key = $"fig:{paper.Id}";
        if (!_inFlight.TryAdd(key, 0)) return;

        try
        {
            await _gate.WaitAsync();
            try
            {
                var http = _httpFactory.CreateClient(MediaHttpClientName);
                var fig = await TryFetchBytesAsync(http, paper.ThumbnailUrl, MaxFigureBytes);
                if (fig is not null)
                {
                    await Library.RecordArticleOpenedAsync(userId, paper, reason);
                    await Library.SaveArticleFigureAsync(userId, paper, fig.Value.Bytes, fig.Value.ContentType);
                    NotifyLibraryChanged();
                }
            }
            finally
            {
                _gate.Release();
            }
        }
        catch { }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }

    private static string BuildArxivPdfUrl(ExplorerPaper paper)
    {
        if (!string.IsNullOrWhiteSpace(paper.Url) && paper.Url.Contains("/pdf/", StringComparison.OrdinalIgnoreCase))
            return paper.Url;
        return $"https://arxiv.org/pdf/{Uri.EscapeDataString(paper.Id)}.pdf";
    }

    private static async Task<(byte[] Bytes, string? ContentType)?> TryFetchBytesAsync(
        HttpClient http,
        string url,
        long maxBytes)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            return null;

        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
        if (!response.IsSuccessStatusCode) return null;
        if (response.Content.Headers.ContentLength is { } len && len > maxBytes) return null;

        await using var stream = await response.Content.ReadAsStreamAsync();
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            if (ms.Length + read > maxBytes) return null;
            ms.Write(buffer, 0, read);
        }
        return (ms.ToArray(), response.Content.Headers.ContentType?.MediaType);
    }

    private static bool IsPdfHeader(byte[] bytes) =>
        bytes.Length >= 4 && bytes[0] == (byte)'%' && bytes[1] == (byte)'P' && bytes[2] == (byte)'D' && bytes[3] == (byte)'F';

    private static bool TryDecodeBase64DataUrl(string? dataUrl, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(dataUrl)) return false;
        var comma = dataUrl.IndexOf(',');
        if (comma < 0 || comma >= dataUrl.Length - 1) return false;
        try
        {
            bytes = Convert.FromBase64String(dataUrl[(comma + 1)..]);
            return bytes.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
