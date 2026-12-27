using System.Text.RegularExpressions;
using GPOE26.Desktop.Controls;
using GPOE26.Desktop.Services;
using GPOE26.UI.Models;
using GPOE26.UI.Services;
using GPOE26.UI.Services.Offline;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;

namespace GPOE26.Desktop;

/// <summary>
/// Explorer arXiv façon alphaXiv, profils chercheurs (OpenAlex + Google Scholar),
/// lecteur article Résumé/AI Overview/PDF avec sommaire cliquable, Assistant sur texte intégral
/// et bibliothèque hors connexion dans GPOE26.Windows.
/// </summary>
public sealed partial class MainWindow
{
    private static readonly Regex PaperPageCiteRegex = new(@"\[p\.?\s*(\d+)\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ExplorerApi _explorer = App.Services.GetRequiredService<ExplorerApi>();
    private readonly PaperAssistantApi _paperAssistant = App.Services.GetRequiredService<PaperAssistantApi>();
    private readonly RecommendationApi _recommendations = App.Services.GetRequiredService<RecommendationApi>();
    private readonly ICourseApi _courseApi = App.Services.GetRequiredService<ICourseApi>();
    private readonly DesktopOfflineSync _offline = App.Services.GetRequiredService<DesktopOfflineSync>();

    private string _discoverQuery = "";
    private string _discoverMode = "for-you";
    private ExplorerSearchResult? _discoverResult;
    private DateTime? _discoverCachedAt;
    private string? _openArticleId;
    private string? _openArticleTitle;
    private string _openArticleTab = "abstract";
    private string _openArticleLang = "fr";
    private int _openArticlePdfPage = 1;
    private bool _loadingArticleOverview;
    private List<ExplorerPaper> _openArticleRelated = [];
    private string _articleBackTool = "discover";
    private string? _offlineActivity;

    private string _researcherQuery = "";
    private List<ResearcherSummary> _suggestedResearchers = [];
    private List<ResearcherSummary> _followingResearchers = [];
    private readonly Dictionary<string, List<PaperChatTurn>> _paperChats = new(StringComparer.OrdinalIgnoreCase);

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

    // ══════════════════════════ Explorer arXiv & Chercheurs à suivre ══════════════════════════

    private async Task ShowDiscoverAsync(string? query = null, string? mode = null, bool forceRefresh = false)
    {
        _openArticleId = null;
        _openArticleTitle = null;
        if (query is not null) _discoverQuery = query.Trim();
        if (mode is not null) _discoverMode = mode;

        if (_app.UserId is not { } userId) return;

        if (IsOnlineNow && _suggestedResearchers.Count == 0)
            _ = LoadResearchersRailAsync();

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
            var apiMode = _discoverMode switch
            {
                "for-you" => "recommended",
                "trending" => "trending",
                _ => "latest"
            };
            var effectiveQuery = string.IsNullOrWhiteSpace(_discoverQuery) ? "vision language models" : _discoverQuery;
            var request = new ExplorerSearchRequest(
                Query: effectiveQuery,
                Mode: apiMode,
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

        var cached = await _offline.Library.GetDiscoveryFeedAsync(userId, _discoverQuery, _discoverMode);
        if (_tool != "discover") return;
        _discoverResult = cached?.Result;
        _discoverCachedAt = cached?.SavedAt;
        await RenderDiscoverAsync();
    }

    private async Task LoadResearchersRailAsync()
    {
        var suggested = await _explorer.GetSuggestedResearchersAsync();
        var following = await _explorer.GetFollowingResearchersAsync();
        if (suggested.Ok && suggested.Value is not null)
            _suggestedResearchers = suggested.Value;
        if (following.Ok && following.Value is not null)
            _followingResearchers = following.Value;
        if (_tool == "discover" && _openArticleId is null)
            DispatcherQueue.TryEnqueue(async () => await RenderDiscoverAsync());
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
            statusBanner,
            _suggestedResearchers);
        await ToolView.ShowToolAsync(html);
    }

    // ══════════════════════════ Profils Chercheurs ══════════════════════════

    private async Task ShowResearchersAsync(string? query = null)
    {
        if (query is not null) _researcherQuery = query.Trim();
        await ToolView.ShowToolAsync(ToolPages.Loading("Chargement des profils chercheurs…"));

        if (IsOnlineNow)
        {
            var followingTask = _explorer.GetFollowingResearchersAsync();
            var listTask = string.IsNullOrWhiteSpace(_researcherQuery)
                ? _explorer.GetSuggestedResearchersAsync()
                : _explorer.SearchResearchersAsync(_researcherQuery);
            await Task.WhenAll(followingTask, listTask);

            if (followingTask.Result.Ok && followingTask.Result.Value is not null)
                _followingResearchers = followingTask.Result.Value;
            if (listTask.Result.Ok && listTask.Result.Value is not null)
                _suggestedResearchers = listTask.Result.Value;
        }

        await ToolView.ShowToolAsync(DesktopOfflinePages.ResearcherDirectory(
            _researcherQuery, _suggestedResearchers, _followingResearchers, IsOnlineNow));
    }

    private async Task OpenResearcherProfileAsync(string idOrName)
    {
        _tool = "researchers";
        ApplyStage();
        MarkTool();
        StageTitle.Text = "Profil chercheur";
        StageSubtitle.Text = $"  ·  {idOrName}";
        await ToolView.ShowToolAsync(ToolPages.Loading($"Chargement du profil de {idOrName}…"));

        var res = await _explorer.GetResearcherAsync(idOrName);
        if (!res.Ok || res.Value is null)
        {
            await ToolView.ShowToolAsync(ToolPages.Message("Profil introuvable", res.Error ?? "Impossible de charger ce profil chercheur."));
            return;
        }
        StageSubtitle.Text = $"  ·  {res.Value.Name}";
        await ToolView.ShowToolAsync(DesktopOfflinePages.ResearcherProfileView(res.Value));
    }

    private async Task ToggleFollowResearcherAsync(string payload)
    {
        if (!IsOnlineNow) return;
        var parts = payload.Split('|');
        var id = parts[0];
        var name = parts.Length > 1 ? parts[1] : id;
        var aff = parts.Length > 2 && parts[2].Length > 0 ? parts[2] : null;

        var already = _followingResearchers.Any(f => f.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (already)
        {
            await _explorer.UnfollowResearcherAsync(id);
            _followingResearchers.RemoveAll(f => f.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            _suggestedResearchers = _suggestedResearchers.Select(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase) ? r with { IsFollowing = false } : r).ToList();
        }
        else
        {
            await _explorer.FollowResearcherAsync(id, name, aff);
            var added = new ResearcherSummary(id, name, aff, null, 0, 0, 0, true, $"https://scholar.google.com/scholar?q=author%3A%22{Uri.EscapeDataString(name)}%22", IsFollowing: true);
            _followingResearchers.Insert(0, added);
            _suggestedResearchers = _suggestedResearchers.Select(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase) ? r with { IsFollowing = true } : r).ToList();
        }

        if (_tool == "researchers")
            await ShowResearchersAsync(_researcherQuery);
        else if (_tool == "discover" && _openArticleId is null)
            await RenderDiscoverAsync();
    }

    // ══════════════════════════ Lecture d'un article & Assistant plein texte ══════════════════════════

    private ExplorerPaper? FindKnownPaper(string paperId) =>
        _discoverResult?.Papers.FirstOrDefault(p => string.Equals(p.Id, paperId, StringComparison.OrdinalIgnoreCase))
        ?? _openArticleRelated.FirstOrDefault(p => string.Equals(p.Id, paperId, StringComparison.OrdinalIgnoreCase));

    private async Task OpenArticleAsync(string paperId, string backTool, string initialTab = "abstract", int pdfPage = 1)
    {
        if (_app.UserId is not { } userId) return;
        _tool = "discover";
        ApplyStage();
        MarkTool();
        _articleBackTool = backTool;
        _openArticleId = paperId;
        _openArticleTab = initialTab;
        _openArticlePdfPage = Math.Max(1, pdfPage);
        _openArticleRelated = [];

        var existing = await _offline.Library.GetArticleAsync(userId, paperId);
        var paper = existing?.Paper ?? FindKnownPaper(paperId);
        if (paper is null && IsOnlineNow)
        {
            await ToolView.ShowToolAsync(ToolPages.Loading($"Chargement de arXiv:{paperId}…"));
            var fetched = await _explorer.GetPaperAsync(paperId);
            if (fetched.Ok && fetched.Value is { } det)
            {
                paper = new ExplorerPaper(det.Id, det.Title, det.Authors, det.Abstract, det.PublishedAt, det.Url, det.ThumbnailUrl);
            }
        }
        if (paper is null)
        {
            await ToolView.ShowToolAsync(ToolPages.Message("Article introuvable", "Cet article n'est pas disponible hors connexion sur ce poste."));
            return;
        }

        _openArticleTitle = paper.Title;
        StageTitle.Text = "Article";
        StageSubtitle.Text = $"  ·  {paper.Title}";

        string? reason = existing?.Reason;
        if (reason is null && _discoverResult?.Reasons.TryGetValue(paper.Id, out var r) == true)
            reason = r;

        var entry = await _offline.OpenOrSaveArticleAsync(userId, paper, reason, downloadPdf: true);

        // Basculer le panneau droit sur cet article (Agent ou Notes selon l'onglet actif)
        AgentSubtitle.Text = $"  ·  arXiv:{paper.Id}";
        if (!_layout.AgentOpen) SetAgentOpen(true);
        await SwitchRightTabAsync(_rightTab);
        UpdateComposer();

        if (IsOnlineNow)
        {
            _ = _recommendations.RecordInteractionAsync(new RecordRecommendationInteractionRequest(
                RecommendationCatalog.Arxiv, paper.Id, RecommendationAction.Viewed, null, true));
            _ = EnrichOpenArticleAsync(userId, paper.Id, refreshOverview: false);
        }

        await RenderOpenArticleAsync(entry);
    }

    private async Task EnrichOpenArticleAsync(Guid userId, string paperId, bool refreshOverview)
    {
        _loadingArticleOverview = true;
        if (_openArticleId == paperId)
            await RenderOpenArticleAsync(paperId);

        try
        {
            var detailTask = _explorer.GetPaperAsync(paperId);
            var contentTask = _explorer.GetPaperContentAsync(paperId);
            var overviewTask = _explorer.GetPaperOverviewAsync(paperId, _openArticleLang, refreshOverview);
            var relatedTask = _explorer.GetRelatedPapersAsync(paperId);

            await Task.WhenAll(detailTask, contentTask, overviewTask, relatedTask);

            var detail = detailTask.Result.Ok ? detailTask.Result.Value : null;
            var content = contentTask.Result.Ok ? contentTask.Result.Value : null;
            var overview = overviewTask.Result.Ok ? overviewTask.Result.Value : null;
            if (relatedTask.Result.Ok && relatedTask.Result.Value is not null && _openArticleId == paperId)
                _openArticleRelated = relatedTask.Result.Value;

            if (detail is not null || overview is not null || content is not null)
            {
                await _offline.Library.SaveArticleEnrichmentAsync(userId, paperId, detail, overview, content?.FullText);
            }
        }
        finally
        {
            _loadingArticleOverview = false;
            if (_openArticleId == paperId)
                await RenderOpenArticleAsync(paperId);
        }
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
            backAction,
            _openArticleTab,
            _openArticleLang,
            _loadingArticleOverview,
            _openArticleRelated,
            _openArticlePdfPage);
        return ToolView.ShowToolAsync(html);
    }

    private string CurrentPaperChatKey => string.IsNullOrWhiteSpace(_openArticleId) ? "_standalone" : _openArticleId;

    private async Task RenderPaperChatAsync(ChatLine? pending = null)
    {
        var history = _paperChats.GetValueOrDefault(CurrentPaperChatKey) ?? [];
        if (history.Count == 0 && pending is null)
        {
            await ChatView.ShowAssistantEmptyAsync(DesktopOfflinePages.AssistantEmptyCards(_openArticleId, _openArticleTitle));
            return;
        }

        var lines = history.Select(t => t.Role == "user"
            ? new ChatLine("user", t.Content, null, null)
            : new ChatLine("assistant", null, FormatPaperAnswerHtml(t.Content), null)).ToList();
        if (pending is not null) lines.Add(pending);
        await ChatView.SetMessagesAsync(lines);
    }

    private async Task ClearPaperChatAsync()
    {
        _paperChats.Remove(CurrentPaperChatKey);
        SetQuote(null);
        await RenderPaperChatAsync();
    }

    private async Task SendPaperAssistantAsync(string question)
    {
        if (_asking is not null || _app.IsReadOnly || !_net.IsOnline) return;
        var quote = _quotedText;
        if (string.IsNullOrWhiteSpace(question) && string.IsNullOrWhiteSpace(quote)) return;

        var key = CurrentPaperChatKey;
        if (!_paperChats.TryGetValue(key, out var history))
            _paperChats[key] = history = [];

        string? localFullText = null;
        if (!string.IsNullOrWhiteSpace(_openArticleId) && _app.UserId is { } uid)
        {
            var cachedEntry = await _offline.Library.GetArticleAsync(uid, _openArticleId);
            localFullText = cachedEntry?.ExtractedFullText;
        }

        var priorTurns = history.ToList();
        var userDisplay = string.IsNullOrWhiteSpace(quote)
            ? question
            : $"« {quote} »\n\n{(string.IsNullOrWhiteSpace(question) ? "Explique cet extrait dans son contexte." : question)}";

        if (_rightTab != "agent")
            await SwitchRightTabAsync("agent");
        SetQuote(null);
        AgentNotice.IsOpen = false;
        _asking = new CancellationTokenSource();
        SetBusy(true, "Lecture du texte intégral…");

        var userLine = new ChatLine("user", userDisplay, null, null);
        await RenderPaperChatAsync(userLine);

        var answer = new System.Text.StringBuilder();
        var lastPaint = DateTime.MinValue;

        try
        {
            var res = await _paperAssistant.AskStreamAsync(
                paperId: _openArticleId,
                message: question,
                quotedText: quote,
                mentionedPaperIds: null,
                history: priorTurns,
                mode: "intelligent",
                model: _model,
                paperTitle: _openArticleTitle,
                localExtractedText: localFullText,
                onDelta: async piece =>
                {
                    answer.Append(piece);
                    if (DateTime.UtcNow - lastPaint < TimeSpan.FromMilliseconds(110)) return;
                    lastPaint = DateTime.UtcNow;
                    SetBusy(true, "L'assistant rédige…");
                    await ChatView.UpdateLastAsync(new ChatLine("assistant", null, FormatPaperAnswerHtml(answer.ToString()), null, Typing: true));
                },
                onStatus: status =>
                {
                    SetBusy(true, status);
                    return Task.CompletedTask;
                },
                ct: _asking.Token);

            if (!res.Ok || res.Value is null)
            {
                await RenderPaperChatAsync();
                Fail(res.Error, question);
                if (Connectivity.IsNetworkFailure(res.Status)) _net.Report(false);
                return;
            }

            _net.Report(true);
            history.Add(new PaperChatTurn("user", userDisplay));
            history.Add(new PaperChatTurn("assistant", res.Value.Answer));
            await RenderPaperChatAsync();
        }
        finally
        {
            _asking?.Dispose();
            _asking = null;
            SetBusy(false, null);
        }
    }

    private string FormatPaperAnswerHtml(string markdown)
    {
        var html = MarkdownRenderer.Render(markdown).Html;
        if (string.IsNullOrWhiteSpace(_openArticleId)) return html;
        var pid = System.Net.WebUtility.HtmlEncode(_openArticleId);
        return PaperPageCiteRegex.Replace(html, m =>
            $"<button class=\"axw-page-cite\" data-action=\"article-pdf-page\" data-value=\"{pid}|{m.Groups[1].Value}\">[p{m.Groups[1].Value}]</button>");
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

        await ToolView.ShowToolAsync(ToolPages.Loading($"Import de « {paper.Title} » dans Mes cours…"));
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

    // ══════════════════════════ Bibliothèque hors connexion & actions ══════════════════════════

    private async Task ShowOfflineLibraryAsync()
    {
        _openArticleId = null;
        _openArticleTitle = null;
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
                _openArticleTitle = null;
                await RenderDiscoverAsync();
                return true;

            case "offline-back":
                _openArticleId = null;
                _openArticleTitle = null;
                await ShowOfflineLibraryAsync();
                return true;

            case "open-researchers":
                await ShowToolAsync("researchers");
                return true;

            case "researcher-search":
                await ShowResearchersAsync(action.Values.GetValueOrDefault("query") ?? action.Value ?? "");
                return true;

            case "researcher-open" when action.Value is { Length: > 0 } researcherId:
                await OpenResearcherProfileAsync(researcherId);
                return true;

            case "researcher-follow" when action.Value is { Length: > 0 } followPayload:
                await ToggleFollowResearcherAsync(followPayload);
                return true;

            case "article-open" when action.Value is { Length: > 0 } paperId:
                await OpenArticleAsync(paperId, "discover", "abstract");
                return true;

            case "article-open-pdf" when action.Value is { Length: > 0 } paperId:
                await OpenArticleAsync(paperId, "discover", "paper");
                return true;

            case "article-open-offline" when action.Value is { Length: > 0 } paperId:
                await OpenArticleAsync(paperId, "offline", "abstract");
                return true;

            case "article-tab" when action.Value is { Length: > 0 } tabPayload:
                var tSep = tabPayload.IndexOf('|');
                if (tSep > 0)
                {
                    _openArticleTab = tabPayload[(tSep + 1)..];
                    await RenderOpenArticleAsync(tabPayload[..tSep]);
                }
                return true;

            case "article-lang" when action.Value is { Length: > 0 } langPayload:
                var lSep = langPayload.IndexOf('|');
                if (lSep > 0)
                {
                    _openArticleLang = langPayload[(lSep + 1)..];
                    if (IsOnlineNow)
                        _ = EnrichOpenArticleAsync(userId, langPayload[..lSep], refreshOverview: false);
                }
                return true;

            case "article-refresh-overview" when action.Value is { Length: > 0 } paperId:
                if (IsOnlineNow)
                    _ = EnrichOpenArticleAsync(userId, paperId, refreshOverview: true);
                return true;

            case "article-pdf-page" when action.Value is { Length: > 0 } pagePayload:
                var pSep = pagePayload.IndexOf('|');
                if (pSep > 0 && int.TryParse(pagePayload[(pSep + 1)..], out var targetPage))
                {
                    _openArticleTab = "paper";
                    _openArticlePdfPage = Math.Max(1, targetPage);
                    await RenderOpenArticleAsync(pagePayload[..pSep]);
                }
                return true;

            case "quote-selection":
                if (!string.IsNullOrWhiteSpace(action.Value))
                    SetQuote(action.Value);
                if (!_layout.AgentOpen) SetAgentOpen(true);
                if (_rightTab != "agent") await SwitchRightTabAsync("agent");
                QuestionBox.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
                return true;

            case "article-save" when action.Value is { Length: > 0 } paperId:
                await SaveArticleOfflineAsync(paperId);
                return true;

            case "article-download-pdf" when action.Value is { Length: > 0 } paperId:
                await OpenArticleAsync(paperId, _articleBackTool, "paper");
                return true;

            case "article-relevant" when action.Value is { Length: > 0 } paperId:
                await MarkArticleRelevantAsync(paperId);
                return true;

            case "article-import" when action.Value is { Length: > 0 } paperId:
                await ImportArticleAsCourseAsync(paperId);
                return true;

            case "article-ask-agent" when action.Value is { Length: > 0 } payload:
            case "assistant-starter" when action.Value is { Length: > 0 } payload:
                var sep = payload.IndexOf('|');
                var prompt = sep > 0 ? payload[(sep + 1)..] : payload;
                if (sep > 0 && string.IsNullOrWhiteSpace(_openArticleId))
                    _openArticleId = payload[..sep];
                if (!_layout.AgentOpen) SetAgentOpen(true);
                await SendPaperAssistantAsync(prompt);
                return true;

            case "offline-delete-article" when action.Value is { Length: > 0 } paperId:
                await _offline.Library.DeleteArticleAsync(userId, paperId);
                _offline.NotifyLibraryChanged();
                if (_openArticleId == paperId)
                {
                    _openArticleId = null;
                    _openArticleTitle = null;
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
            Query: "vision language models",
            Mode: "recommended",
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
