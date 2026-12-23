using GPOE26.Desktop.Controls;
using GPOE26.Desktop.Services;
using GPOE26.UI.Models;
using GPOE26.UI.Services;
using GPOE26.UI.Services.Offline;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;

namespace GPOE26.Desktop;

/// <summary>
/// Découverte d'articles scientifiques (arXiv), lecture hors connexion avec téléchargement en arrière-plan
/// et gestion/suppression sélective des documents, articles et explications de l'agent stockés sur ce poste.
/// </summary>
public sealed partial class MainWindow
{
    private readonly ExplorerApi _explorer = App.Services.GetRequiredService<ExplorerApi>();
    private readonly RecommendationApi _recommendations = App.Services.GetRequiredService<RecommendationApi>();
    private readonly ICourseApi _courseApi = App.Services.GetRequiredService<ICourseApi>();
    private readonly DesktopOfflineSync _offline = App.Services.GetRequiredService<DesktopOfflineSync>();

    private string _discoverQuery = "";
    private string _discoverMode = "for-you";
    private ExplorerSearchResult? _discoverResult;
    private DateTime? _discoverCachedAt;
    private string? _openArticleId;
    private string _articleBackTool = "discover";
    private string? _offlineActivity;

    private bool IsOnlineNow => _net.IsOnline && !_app.IsReadOnly;

    private async Task RefreshOfflineBadgeAsync()
    {
        if (_app.UserId is not { } userId) { OfflineBadge.Text = ""; return; }
        var summary = await _offline.Library.GetSummaryAsync(userId);
        OfflineBadge.Text = summary.TotalItems > 0
            ? $"{summary.TotalItems} · {OfflineLibraryManager.FormatBytes(summary.TotalBytes)}"
            : "";
    }

    private void OnOfflineLibraryChanged()
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            await RefreshOfflineBadgeAsync();
            if (_tool == "offline")
                await ShowOfflineLibraryAsync();
            else if (_tool == "discover" && _openArticleId is { } paperId)
                await RenderOpenArticleAsync(paperId);
            else if (_tool == "discover")
                await RenderDiscoverAsync();
        });
    }

    private void OnOfflineActivityChanged(string? message)
    {
        _offlineActivity = message;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!string.IsNullOrWhiteSpace(message))
                SyncDetails.Text = message;
            else
                _ = UpdateSyncDetailsAsync();
        });
    }

    // ══════════════════════════ Découverte d'articles arXiv ══════════════════════════

    private async Task ShowDiscoverAsync(string? query = null, string? mode = null, bool forceRefresh = false)
    {
        _openArticleId = null;
        if (query is not null) _discoverQuery = query.Trim();
        if (mode is not null) _discoverMode = mode;

        if (_app.UserId is not { } userId) return;

        if (_discoverMode == "saved")
        {
            await RenderDiscoverAsync();
            return;
        }

        if (!forceRefresh && _discoverResult is not null && string.Equals(_discoverResult.Mode, _discoverMode, StringComparison.OrdinalIgnoreCase))
        {
            await RenderDiscoverAsync();
            return;
        }

        await ToolView.ShowToolAsync(ToolPages.Loading("Recherche d'articles scientifiques…"));

        if (IsOnlineNow)
        {
            var profile = _app.Profile;
            var request = new ExplorerSearchRequest(
                Query: _discoverQuery,
                Mode: _discoverMode,
                Level: profile?.Level,
                Goal: null,
                Subjects: null,
                UseHistory: true,
                History: null,
                Limit: 18);

            var res = await _explorer.SearchAsync(request);
            if (_tool != "discover") return;

            if (res.Ok && res.Value is not null)
            {
                _net.Report(true);
                _discoverResult = res.Value;
                _discoverCachedAt = null;
                _offline.PrefetchDiscoveryFeed(userId, _discoverQuery, _discoverMode, res.Value);
                await RenderDiscoverAsync(res.Value.Notice);
                return;
            }

            if (Connectivity.IsNetworkFailure(res.Status))
                _net.Report(false);
            else
            {
                await RenderDiscoverAsync(res.Error);
                return;
            }
        }

        // Hors connexion : relire le dernier flux de découverte en cache local
        var cached = await _offline.Library.GetDiscoveryFeedAsync(userId, _discoverQuery, _discoverMode);
        if (_tool != "discover") return;
        _discoverResult = cached?.Result;
        _discoverCachedAt = cached?.SavedAt;
        await RenderDiscoverAsync();
    }

    private async Task RenderDiscoverAsync(string? statusBanner = null)
    {
        if (_app.UserId is not { } userId) return;
        var summary = await _offline.Library.GetSummaryAsync(userId);
        var byId = summary.Articles.ToDictionary(a => a.Paper.Id, StringComparer.OrdinalIgnoreCase);
        var html = DesktopOfflinePages.Discover(
            _discoverQuery,
            _discoverMode,
            _discoverResult,
            byId,
            IsOnlineNow,
            _discoverCachedAt,
            statusBanner);
        await ToolView.ShowToolAsync(html);
    }

    private ExplorerPaper? FindKnownPaper(string paperId) =>
        _discoverResult?.Papers.FirstOrDefault(p => string.Equals(p.Id, paperId, StringComparison.OrdinalIgnoreCase));

    private async Task OpenArticleAsync(string paperId, string backTool)
    {
        if (_app.UserId is not { } userId) return;
        _articleBackTool = backTool;
        _openArticleId = paperId;

        var existing = await _offline.Library.GetArticleAsync(userId, paperId);
        var paper = existing?.Paper ?? FindKnownPaper(paperId);
        if (paper is null)
        {
            await ToolView.ShowToolAsync(ToolPages.Message("Article introuvable", "Cet article n'est pas disponible hors connexion sur ce poste."));
            return;
        }

        string? reason = existing?.Reason;
        if (reason is null && _discoverResult?.Reasons.TryGetValue(paper.Id, out var r) == true)
            reason = r;

        // Enregistre immédiatement l'article localement et télécharge figure + PDF en arrière-plan
        var entry = await _offline.OpenOrSaveArticleAsync(userId, paper, reason, downloadPdf: true);

        if (IsOnlineNow)
        {
            _ = _recommendations.RecordInteractionAsync(new RecordRecommendationInteractionRequest(
                RecommendationCatalog.Arxiv, paper.Id, RecommendationAction.Viewed, null, true));
        }

        await RenderOpenArticleAsync(entry);
    }

    private async Task RenderOpenArticleAsync(string paperId)
    {
        if (_app.UserId is not { } userId) return;
        var entry = await _offline.Library.GetArticleAsync(userId, paperId);
        if (entry is not null)
            await RenderOpenArticleAsync(entry);
    }

    private Task RenderOpenArticleAsync(OfflineArticleEntry entry)
    {
        var backAction = _articleBackTool == "offline" ? "offline-back" : "discover-back";
        var html = DesktopOfflinePages.ArticleReader(
            entry,
            IsOnlineNow,
            _offline.IsDownloadingArticle(entry.Paper.Id),
            backAction);
        return ToolView.ShowToolAsync(html);
    }

    private async Task SaveArticleOfflineAsync(string paperId)
    {
        if (_app.UserId is not { } userId) return;
        var paper = FindKnownPaper(paperId) ?? (await _offline.Library.GetArticleAsync(userId, paperId))?.Paper;
        if (paper is null) return;

        string? reason = null;
        _discoverResult?.Reasons.TryGetValue(paper.Id, out reason);
        await _offline.OpenOrSaveArticleAsync(userId, paper, reason, savedByUser: true, downloadPdf: true);

        if (IsOnlineNow)
        {
            _ = _recommendations.RecordInteractionAsync(new RecordRecommendationInteractionRequest(
                RecommendationCatalog.Arxiv, paper.Id, RecommendationAction.Saved, null, true));
        }

        await RenderDiscoverAsync("Article mis en téléchargement hors connexion (fiche, figure et PDF).");
    }

    private async Task MarkArticleRelevantAsync(string paperId)
    {
        if (!IsOnlineNow) return;
        await _recommendations.RecordInteractionAsync(new RecordRecommendationInteractionRequest(
            RecommendationCatalog.Arxiv, paperId, RecommendationAction.Feedback, RecommendationFeedback.Relevant, true));
        await RenderDiscoverAsync("Préférence enregistrée pour affiner vos prochaines découvertes.");
    }

    private async Task ImportArticleAsCourseAsync(string paperId, string? initialQuestion = null)
    {
        if (_app.UserId is not { } userId) return;
        var paper = FindKnownPaper(paperId) ?? (await _offline.Library.GetArticleAsync(userId, paperId))?.Paper;
        if (paper is null) return;

        // Si l'article a déjà été importé dans Mes cours, on le rouvre directement (marche même hors connexion !)
        var existing = _courses.FirstOrDefault(c =>
            string.Equals(c.Title, paper.Title, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(c.Description) && c.Description.Contains(paper.Id, StringComparison.OrdinalIgnoreCase)));
        if (existing is not null)
        {
            await CloseStageAsync();
            if (SelectCourse(existing.Id))
                await OpenTutorAsync(initialQuestion);
            return;
        }

        if (!IsOnlineNow)
        {
            await OpenTutorAsync(initialQuestion);
            return;
        }

        await ToolView.ShowToolAsync(ToolPages.Loading($"Import de « {paper.Title} » en cours pour discuter avec l'agent…"));
        var res = await _courseApi.ImportLinkAsync(paper.Url);
        if (!res.Ok || res.Value is null)
        {
            await RenderDiscoverAsync(res.Error ?? "Impossible d'importer cet article en cours.");
            return;
        }

        await RefreshCoursesAsync();
        await CloseStageAsync();
        if (SelectCourse(res.Value.Id))
            await OpenTutorAsync(initialQuestion);
    }

    // ══════════════════════════ Bibliothèque hors connexion & suppression ══════════════════════════

    private async Task ShowOfflineLibraryAsync()
    {
        _openArticleId = null;
        if (_app.UserId is not { } userId) return;
        var summary = await _offline.Library.GetSummaryAsync(userId);
        await ToolView.ShowToolAsync(DesktopOfflinePages.OfflineLibrary(summary, IsOnlineNow, _offlineActivity));
    }

    private async Task<bool> HandleOfflineToolActionAsync(ToolAction action)
    {
        if (_app.UserId is not { } userId) return false;

        switch (action.Name)
        {
            case "discover-search":
                await ShowDiscoverAsync(action.Values.GetValueOrDefault("query") ?? action.Value ?? "", _discoverMode == "saved" ? "for-you" : _discoverMode, forceRefresh: true);
                return true;

            case "discover-mode" when action.Value is { Length: > 0 } mode:
                await ShowDiscoverAsync(_discoverQuery, mode, forceRefresh: mode != "saved");
                return true;

            case "discover-back":
                _openArticleId = null;
                await RenderDiscoverAsync();
                return true;

            case "offline-back":
                _openArticleId = null;
                await ShowOfflineLibraryAsync();
                return true;

            case "article-open" when action.Value is { Length: > 0 } paperId:
                await OpenArticleAsync(paperId, "discover");
                return true;

            case "article-open-offline" when action.Value is { Length: > 0 } paperId:
                _tool = "discover";
                StageTitle.Text = "Article hors connexion";
                StageSubtitle.Text = "";
                await OpenArticleAsync(paperId, "offline");
                return true;

            case "article-save" when action.Value is { Length: > 0 } paperId:
                await SaveArticleOfflineAsync(paperId);
                return true;

            case "article-download-pdf" when action.Value is { Length: > 0 } paperId:
                await OpenArticleAsync(paperId, _articleBackTool);
                return true;

            case "article-relevant" when action.Value is { Length: > 0 } paperId:
                await MarkArticleRelevantAsync(paperId);
                return true;

            case "article-import" when action.Value is { Length: > 0 } paperId:
                await ImportArticleAsCourseAsync(paperId);
                return true;

            case "article-ask-agent" when action.Value is { Length: > 0 } payload:
                var sep = payload.IndexOf('|');
                if (sep > 0)
                    await ImportArticleAsCourseAsync(payload[..sep], payload[(sep + 1)..]);
                return true;

            case "offline-delete-article" when action.Value is { Length: > 0 } paperId:
                await _offline.Library.DeleteArticleAsync(userId, paperId);
                _offline.NotifyLibraryChanged();
                if (_openArticleId == paperId)
                {
                    _openArticleId = null;
                    if (_articleBackTool == "offline")
                    {
                        _tool = "offline";
                        StageTitle.Text = "Bibliothèque hors connexion";
                        await ShowOfflineLibraryAsync();
                    }
                    else
                    {
                        await RenderDiscoverAsync("Article supprimé de ce poste.");
                    }
                }
                else if (_tool == "offline")
                {
                    await ShowOfflineLibraryAsync();
                }
                else
                {
                    await RenderDiscoverAsync("Article supprimé de ce poste.");
                }
                return true;

            case "offline-delete-agent" when Guid.TryParse(action.Value, out var courseId):
                await ConfirmAndDeleteAgentExplanationsAsync(userId, courseId);
                return true;

            case "offline-delete-course-only" when Guid.TryParse(action.Value, out var courseId):
                await _offline.Library.DeleteCourseDocumentAsync(userId, courseId, alsoDeleteAgentExplanations: false);
                _offline.NotifyLibraryChanged();
                await ShowOfflineLibraryAsync();
                return true;

            case "offline-delete-course-all" when Guid.TryParse(action.Value, out var courseId):
                await ConfirmAndDeleteCourseAllAsync(userId, courseId);
                return true;

            case "offline-clear-all":
                await ConfirmAndClearAllOfflineAsync(userId);
                return true;

            default:
                return false;
        }
    }

    private async Task ConfirmAndDeleteAgentExplanationsAsync(Guid userId, Guid courseId)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "Supprimer les explications de l'agent ?",
            Content = IsOnlineNow
                ? "Choisissez si vous souhaitez supprimer uniquement la copie hors connexion sur ce poste, ou effacer aussi la discussion sur le serveur."
                : "La copie locale des explications et échanges de l'agent pour ce document sera supprimée de ce poste (le document reste disponible hors connexion).",
            PrimaryButtonText = "Supprimer sur ce poste",
            SecondaryButtonText = IsOnlineNow ? "Supprimer ici et sur le serveur" : "",
            CloseButtonText = "Annuler",
            DefaultButton = ContentDialogButton.Close
        };

        var choice = await dialog.ShowAsync();
        if (choice == ContentDialogResult.None) return;

        if (choice == ContentDialogResult.Secondary && IsOnlineNow)
            await _tutor.ClearAsync(courseId);

        await _offline.Library.DeleteAgentExplanationsAsync(userId, courseId);
        if (_current?.Id == courseId)
        {
            _conversation = new TutorConversation(null, courseId, _current.Title, []);
            await RenderConversationAsync();
        }
        _offline.NotifyLibraryChanged();
        await ShowOfflineLibraryAsync();
    }

    private async Task ConfirmAndDeleteCourseAllAsync(Guid userId, Guid courseId)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "Supprimer cette copie hors connexion ?",
            Content = "Le document, ses fichiers PDF locaux et les explications de l'agent enregistrés sur ce poste seront supprimés pour libérer de l'espace. Votre document reste conservé sur votre compte en ligne.",
            PrimaryButtonText = "Supprimer du poste",
            CloseButtonText = "Annuler",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        await _offline.Library.DeleteCourseDocumentAsync(userId, courseId, alsoDeleteAgentExplanations: true);
        if (_current?.Id == courseId)
        {
            _conversation = new TutorConversation(null, courseId, _current.Title, []);
            await RenderConversationAsync();
        }
        _offline.NotifyLibraryChanged();
        await ShowOfflineLibraryAsync();
    }

    private async Task ConfirmAndClearAllOfflineAsync(Guid userId)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "Vider toute la bibliothèque hors connexion ?",
            Content = "Tous les articles, PDF, documents et explications d'agent enregistrés sur ce poste seront supprimés. Vos données en ligne ne sont pas affectées.",
            PrimaryButtonText = "Tout nettoyer",
            CloseButtonText = "Annuler",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        await _offline.Library.ClearAllOfflineDataAsync(userId);
        _discoverResult = null;
        _discoverCachedAt = null;
        _offline.NotifyLibraryChanged();
        await ShowOfflineLibraryAsync();
    }

    /// <summary>Précharge silencieusement la découverte arXiv lors de la synchronisation globale en arrière-plan.</summary>
    private async Task PrefetchDiscoveryOnSyncAsync()
    {
        if (!IsOnlineNow || _app.UserId is not { } userId) return;
        var res = await _explorer.SearchAsync(new ExplorerSearchRequest(
            Query: "",
            Mode: "for-you",
            Level: _app.Profile?.Level,
            Goal: null,
            Subjects: null,
            UseHistory: true,
            History: null,
            Limit: 12));
        if (res.Ok && res.Value is not null)
            _offline.PrefetchDiscoveryFeed(userId, "", "for-you", res.Value);
    }
}
