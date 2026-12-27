using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using GPOE26.UI.Models;

namespace GPOE26.UI.Services.Offline;

/// <summary>
/// Vues HTML éditoriales (WebView2) façon alphaXiv pour GPOE26.Windows :
/// découverte 2 colonnes (fil + Chercheurs à suivre), page article Résumé/Papier avec AI Overview,
/// sommaire cliquable et Infos/BibTeX, profils chercheurs, bibliothèque hors connexion et cartes 2×2 de l'Assistant.
/// Tout texte externe est systématiquement encodé via <see cref="WebUtility.HtmlEncode"/> ou assaini via <see cref="MarkdownRenderer"/>.
/// </summary>
public static class DesktopOfflinePages
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");
    private static readonly Regex PageCiteRegex = new(@"\[p\.?\s*(\d+)\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string E(string? text) => WebUtility.HtmlEncode(text ?? "");

    private static string FormatDate(DateTime utc) =>
        utc.ToLocalTime().ToString("d MMM yyyy 'à' HH:mm", Fr);

    private static string FormatDay(DateTimeOffset date) =>
        date.ToLocalTime().ToString("d MMM yyyy", Fr);

    private static string Initial(string? name)
    {
        var t = (name ?? "").Trim();
        return t.Length == 0 ? "?" : char.ToUpperInvariant(t[0]).ToString();
    }

    private static string FormatCount(int count) => count switch
    {
        >= 1_000_000 => $"{count / 1_000_000.0:0.0}M",
        >= 1_000 => $"{count / 1_000.0:0.0}k",
        _ => count.ToString(CultureInfo.InvariantCulture)
    };

    public static string Discover(
        string query,
        string mode,
        ExplorerSearchResult? result,
        IReadOnlyDictionary<string, OfflineArticleEntry> offlineById,
        bool isOnline,
        DateTime? cachedAt = null,
        string? statusBanner = null,
        IReadOnlyList<ResearcherSummary>? suggestedResearchers = null)
    {
        var sb = new StringBuilder();
        sb.Append("""<div class="axw-discover-layout">""");
        sb.Append("""<div class="axw-discover-main">""");

        if (!isOnline || cachedAt is not null)
        {
            var when = cachedAt is not null ? $" · copie du {E(FormatDate(cachedAt.Value))}" : "";
            sb.Append($"""<p class="stale">Mode hors connexion{when} — vous consultez les articles mis en cache sur ce poste.</p>""");
        }
        if (!string.IsNullOrWhiteSpace(statusBanner))
            sb.Append($"""<p class="warn">{E(statusBanner)}</p>""");

        // Barre de recherche pilule + onglets façon alphaXiv
        sb.Append("""<div class="discover-bar" data-form>""");
        sb.Append($"""<div class="search-row"><input class="search-input" type="text" name="query" value="{E(query)}" placeholder="Rechercher un article, un auteur ou un sujet sur arXiv…" data-submit-action="discover-search" /><button class="btn primary" data-action="discover-search">Rechercher</button></div>""");
        sb.Append("""<div class="pill-tabs" role="tablist">""");
        AppendTab(sb, "for-you", "Pour vous", mode);
        AppendTab(sb, "trending", "Tendances", mode);
        AppendTab(sb, "latest", "Plus récents", mode);
        AppendTab(sb, "saved", $"Enregistrés ({offlineById.Count})", mode);
        sb.Append("</div></div>");

        if (mode == "saved")
        {
            var savedList = offlineById.Values.OrderByDescending(a => a.LastOpenedAt).ToList();
            if (savedList.Count == 0)
            {
                sb.Append("""<div class="hint">Aucun article enregistré hors connexion pour l'instant. Ouvrez un article depuis « Pour vous » ou « Tendances » : sa fiche, son texte intégral, sa figure et son PDF se téléchargent automatiquement.</div>""");
            }
            else
            {
                foreach (var entry in savedList)
                    AppendPaperCard(sb, entry.Paper, entry.Reason, entry, isOnline);
            }
        }
        else if (result is null || result.Papers.Count == 0)
        {
            sb.Append("""<div class="hint">Aucun article à afficher. Essayez un autre mot-clé ou ouvrez l'onglet « Enregistrés » pour relire vos articles hors connexion.</div>""");
        }
        else
        {
            foreach (var paper in result.Papers)
            {
                result.Reasons.TryGetValue(paper.Id, out var reason);
                offlineById.TryGetValue(paper.Id, out var offline);
                AppendPaperCard(sb, paper, reason, offline, isOnline);
            }
        }

        sb.Append("</div>"); // .axw-discover-main

        // Colonne droite : Chercheurs à suivre (style alphaXiv)
        if (suggestedResearchers is { Count: > 0 })
        {
            sb.Append("""<aside class="axw-discover-rail"><section class="card axw-rail-box">""");
            sb.Append("""<div class="axw-rail-head"><strong>Chercheurs à suivre</strong><a class="axw-link" data-action="open-researchers">Voir tout</a></div>""");
            foreach (var r in suggestedResearchers.Take(5))
            {
                var btnClass = r.IsFollowing ? "btn small" : "btn small primary";
                var btnLabel = r.IsFollowing ? "Suivi" : "+ Suivre";
                sb.Append("""<div class="axw-res-row">""");
                sb.Append($"""<a class="axw-res-info" data-action="researcher-open" data-value="{E(r.Id)}"><span class="axw-avatar">{E(Initial(r.Name))}</span><span class="axw-res-txt"><strong>{E(r.Name)}</strong><small>{E(r.Affiliation ?? "Chercheur")}</small></span></a>""");
                sb.Append($"""<button class="{btnClass}" data-action="researcher-follow" data-value="{E($"{r.Id}|{r.Name}|{r.Affiliation ?? ""}")}">{btnLabel}</button>""");
                sb.Append("</div>");
            }
            sb.Append("</section></aside>");
        }

        sb.Append("</div>");
        return sb.ToString();
    }

    public static string ArticleReader(
        OfflineArticleEntry entry,
        bool isOnline,
        bool downloadingPdf,
        string backAction = "discover-back",
        string activeTab = "abstract",
        string lang = "fr",
        bool loadingOverview = false,
        IReadOnlyList<ExplorerPaper>? relatedPapers = null,
        int pdfPage = 1)
    {
        var paper = entry.Paper;
        var detail = entry.Detail;
        var overview = entry.Overview;
        var isPaperTab = string.Equals(activeTab, "paper", StringComparison.OrdinalIgnoreCase);

        var sb = new StringBuilder();
        // En-tête alphaXiv : Retour | Pilule Résumé/Papier | Langue + actions
        sb.Append("""<div class="article-nav axw-article-topbar">""");
        sb.Append($"""<button class="btn small" data-action="{E(backAction)}">← Retour</button>""");
        sb.Append("""<div class="pill-tabs" role="tablist">""");
        sb.Append($"""<button class="pill-tab{(!isPaperTab ? " on" : "")}" data-action="article-tab" data-value="{E($"{paper.Id}|abstract")}">Résumé &amp; Aperçu IA</button>""");
        sb.Append($"""<button class="pill-tab{(isPaperTab ? " on" : "")}" data-action="article-tab" data-value="{E($"{paper.Id}|paper")}">Papier (PDF)</button>""");
        sb.Append("</div>");
        sb.Append("""<div class="actions" style="margin:0">""");
        sb.Append($"""<button class="btn small{(lang == "fr" ? " primary" : "")}" data-action="article-lang" data-value="{E($"{paper.Id}|{(lang == "fr" ? "en" : "fr")}")}">{(lang == "fr" ? "FR" : "EN")}</button>""");
        if (isOnline)
            sb.Append($"""<button class="btn small" data-action="article-import" data-value="{E(paper.Id)}">+ Cours</button>""");
        sb.Append($"""<button class="btn small danger" data-action="offline-delete-article" data-value="{E(paper.Id)}">Supprimer</button>""");
        sb.Append("</div></div>");

        if (isPaperTab)
        {
            // Vue Papier : Sommaire cliquable à gauche + visionneuse PDF au centre
            var pdfUrl = OfflineLibraryManager.ToOfflineUrl(entry.LocalPdfRelativePath)
                ?? (isOnline ? $"https://arxiv.org/pdf/{Uri.EscapeDataString(paper.Id)}.pdf" : null);
            var pdfSrc = pdfUrl is null ? null : $"{pdfUrl}#page={Math.Max(1, pdfPage)}";

            sb.Append("""<div class="axw-pdf-split">""");
            if (detail?.Sections is { Count: > 0 } sections)
            {
                sb.Append("""<aside class="axw-toc"><div class="group" style="margin-top:0">SOMMAIRE</div>""");
                foreach (var sec in sections.Take(35))
                {
                    var label = string.IsNullOrWhiteSpace(sec.Number) ? sec.Title : $"{sec.Number} {sec.Title}";
                    sb.Append($"""<button class="axw-toc-btn lvl-{sec.Level}{(sec.StartPage == pdfPage ? " on" : "")}" data-action="article-pdf-page" data-value="{E($"{paper.Id}|{sec.StartPage}")}"><span>{E(label)}</span><small>p.{sec.StartPage}</small></button>""");
                }
                sb.Append("</aside>");
            }

            sb.Append("""<div class="axw-pdf-stage">""");
            sb.Append("""<div class="pdf-head"><div class="actions" style="margin:0">""");
            sb.Append($"""<span class="muted small">arXiv:{E(paper.Id)}{(detail is { PageCount: > 0 } ? $" · {detail.PageCount} pages" : "")} · p.{Math.Max(1, pdfPage)}</span>""");
            sb.Append("</div><div class=\"actions\" style=\"margin:0\">");
            sb.Append("""<button class="btn small" data-action="quote-selection">Citer la sélection</button>""");
            if (pdfSrc is not null)
                sb.Append("""<button class="btn small" data-action="toggle-pdf-dark">Mode sombre PDF</button>""");
            sb.Append("</div></div>");

            if (pdfSrc is not null)
                sb.Append($"""<iframe class="pdf-frame axw-pdf-tall" src="{E(pdfSrc)}" title="{E(paper.Title)}"></iframe>""");
            else if (downloadingPdf)
                sb.Append("""<div class="loading"><span class="spinner"></span>Téléchargement du PDF en arrière-plan…</div>""");
            else
                sb.Append("""<div class="hint">Le PDF complet n'est pas encore téléchargé sur ce poste.</div>""");

            sb.Append("</div></div>");
            return sb.ToString();
        }

        // Vue Résumé + AI Overview + Infos article (BibTeX, articles liés)
        sb.Append("""<div class="axw-abs-layout"><article class="paper-detail">""");
        sb.Append($"""<div class="paper-kicker"><span>Soumis le {E(FormatDay(paper.PublishedAt))}</span> · <span>arXiv:{E(paper.Id)}</span>""");
        if (entry.HasLocalPdf)
            sb.Append($""" · <span class="badge-ok">Hors connexion ({E(OfflineLibraryManager.FormatBytes(entry.TotalBytes))})</span>""");
        else if (downloadingPdf)
            sb.Append(""" · <span class="badge-sync">Téléchargement du PDF…</span>""");
        if (entry.HasExtractedFullText || detail?.HasFullText == true)
            sb.Append(""" · <span class="badge-ok">Texte intégral prêt pour l'Assistant</span>""");
        sb.Append("</div>");

        sb.Append($"""<h1>{E(paper.Title)}</h1>""");

        // Auteurs cliquables (profil chercheur)
        var enriched = detail?.EnrichedAuthors;
        if (enriched is { Count: > 0 })
        {
            sb.Append("""<div class="axw-author-chips">""");
            foreach (var a in enriched)
            {
                var target = string.IsNullOrWhiteSpace(a.ResearcherId) ? a.Name : a.ResearcherId;
                var titleAttr = string.IsNullOrWhiteSpace(a.Affiliation) ? a.Name : $"{a.Name} · {a.Affiliation}";
                sb.Append($"""<button class="axw-author-chip" title="{E(titleAttr)}" data-action="researcher-open" data-value="{E(target)}"><span class="axw-dot">{E(Initial(a.Name))}</span><span>{E(a.Name)}</span></button>""");
            }
            sb.Append("</div>");
        }
        else if (paper.Authors.Count > 0)
        {
            sb.Append("""<div class="axw-author-chips">""");
            foreach (var a in paper.Authors.Take(10))
                sb.Append($"""<button class="axw-author-chip" data-action="researcher-open" data-value="{E(a)}"><span class="axw-dot">{E(Initial(a))}</span><span>{E(a)}</span></button>""");
            sb.Append("</div>");
        }

        sb.Append("""<section class="paper-section"><div class="group">ABSTRACT</div>""");
        sb.Append($"""<div class="paper-abstract">{MarkdownRenderer.Render(paper.Abstract).Html}</div></section>""");

        // Barre d'action principale
        sb.Append("""<div class="actions" style="margin:6px 0 12px">""");
        sb.Append($"""<button class="btn primary" data-action="article-tab" data-value="{E($"{paper.Id}|paper")}">Lire le papier (PDF)</button>""");
        sb.Append($"""<button class="btn" data-action="article-add-note" data-value="{E(paper.Id)}">+ Ajouter aux notes</button>""");
        sb.Append($"""<button class="btn" data-action="article-ask-agent" data-value="{E($"{paper.Id}|Transforme cet article en liste de contrôle complète pour la reproduction avec citations de pages.")}">Checklist reproduction</button>""");
        sb.Append($"""<button class="btn" data-action="article-ask-agent" data-value="{E($"{paper.Id}|Explique la méthode principale, les équations clés et les résultats expérimentaux de cet article avec citations de pages.")}">Expliquer la méthode</button>""");
        sb.Append($"""<button class="btn" data-action="article-ask-agent" data-value="{E($"{paper.Id}|Quelles hypothèses pourraient ne plus tenir hors de ces benchmarks et quelles sont les limites ?")}">Hypothèses &amp; limites</button>""");
        sb.Append("</div>");

        // AI OVERVIEW (texte intégral)
        sb.Append("""<section class="paper-section axw-overview">""");
        sb.Append("""<div class="pdf-head"><div class="group" style="margin:0">AI OVERVIEW</div>""");
        if (isOnline && !loadingOverview)
            sb.Append($"""<button class="btn small" data-action="article-refresh-overview" data-value="{E(paper.Id)}">Régénérer</button>""");
        sb.Append("</div>");

        if (loadingOverview)
        {
            sb.Append("""<div class="loading"><span class="spinner"></span>Rédaction de l'aperçu approfondi à partir du texte intégral…</div>""");
        }
        else if (overview is not null)
        {
            if (!string.IsNullOrWhiteSpace(overview.Notice))
                sb.Append($"""<p class="muted small">{E(overview.Notice)}</p>""");
            sb.Append($"""<div class="axw-prose">{RenderMarkdownWithPageButtons(overview.Markdown, paper.Id)}</div>""");
        }
        else
        {
            sb.Append("""<p class="muted small">Utilisez le panneau Assistant à droite pour analyser le texte intégral de cet article, ou cliquez sur « Régénérer » pour créer l'AI Overview.</p>""");
        }

        // Figures
        var figureUrl = OfflineLibraryManager.ToOfflineUrl(entry.LocalFigureRelativePath) ?? (isOnline ? paper.ThumbnailUrl : null);
        if (overview?.Figures is { Count: > 0 } figs)
        {
            foreach (var f in figs.Take(2))
            {
                sb.Append($"""<figure class="paper-figure"><img src="{E(f.Url)}" alt="{E(f.Caption ?? paper.Title)}" />""");
                if (!string.IsNullOrWhiteSpace(f.Caption))
                    sb.Append($"""<figcaption class="muted small">{E(f.Caption)}</figcaption>""");
                sb.Append("</figure>");
            }
        }
        else if (!string.IsNullOrWhiteSpace(figureUrl))
        {
            sb.Append($"""<figure class="paper-figure"><img src="{E(figureUrl)}" alt="Figure principale de l'article" /></figure>""");
        }
        sb.Append("</section></article>");

        // Panneau droit Infos de l'article (BibTeX, Sommaire, Articles liés)
        sb.Append("""<aside class="axw-info-panel"><div class="group" style="margin-top:0">INFOS DE L'ARTICLE</div>""");
        var localOfflinePdf = OfflineLibraryManager.ToOfflineUrl(entry.LocalPdfRelativePath);
        if (localOfflinePdf is not null)
        {
            sb.Append($"""<a class="btn small" href="{E(localOfflinePdf)}" data-action="article-tab" data-value="{E($"{paper.Id}|paper")}">PDF local prêt ({E(OfflineLibraryManager.FormatBytes(entry.TotalBytes))})</a>""");
        }
        if (detail is not null)
        {
            sb.Append($"""<div class="muted small">{detail.Views} vue{(detail.Views > 1 ? "s" : "")} · {E(detail.Version)}{(detail.PageCount > 0 ? $" · {detail.PageCount} p." : "")}</div>""");
            sb.Append("""<div class="group">BIBTEX</div>""");
            sb.Append($"""<pre class="axw-bibtex"><code>{E(detail.BibTeX)}</code></pre>""");
            sb.Append($"""<button class="btn small" data-action="copy-text" data-value="{E(detail.BibTeX)}">Copier BibTeX</button>""");

            if (detail.Sections.Count > 0)
            {
                sb.Append("""<div class="group">SOMMAIRE</div><div class="axw-toc-mini">""");
                foreach (var sec in detail.Sections.Where(s => s.Level <= 2).Take(8))
                {
                    var label = string.IsNullOrWhiteSpace(sec.Number) ? sec.Title : $"{sec.Number} {sec.Title}";
                    sb.Append($"""<button class="axw-toc-btn" data-action="article-pdf-page" data-value="{E($"{paper.Id}|{sec.StartPage}")}"><span>{E(label)}</span><small>p.{sec.StartPage}</small></button>""");
                }
                sb.Append("</div>");
            }
        }

        if (relatedPapers is { Count: > 0 })
        {
            sb.Append("""<div class="group">ARTICLES LIÉS</div>""");
            foreach (var rel in relatedPapers.Take(4))
            {
                sb.Append($"""<a class="row" data-action="article-open" data-value="{E(rel.Id)}"><span class="row-main"><strong>{E(rel.Title)}</strong><span>{E(FormatDay(rel.PublishedAt))}</span></span></a>""");
            }
        }
        sb.Append("</aside></div>");
        return sb.ToString();
    }

    /// <summary>État vide de l'Assistant dans le panneau droit Windows — fidèle à la capture alphaXiv (grille 2×2).</summary>
    public static string AssistantEmptyCards(string? paperId, string? paperTitle)
    {
        var hasPaper = !string.IsNullOrWhiteSpace(paperId);
        var heading = hasPaper
            ? "Comprendre, remettre au défi ou développer ce document"
            : "Comprendre, remettre au défi ou développer un document";

        (string Icon, string Title, string Prompt)[] cards = hasPaper
            ?
            [
                ("☑", "Transformez ce document en liste de contrôle pour la reproduction",
                    "Transforme cet article en liste de contrôle complète pour la reproduction (architecture, hyperparamètres, données, métriques) avec citations de pages."),
                ("⚠", "Quelles hypothèses pourraient sortir de ces benchmarks ?",
                    "Quelles hypothèses de cet article risquent de ne plus tenir en dehors des benchmarks évalués ? Cite les pages concernées."),
                ("⚖", "Comparez cela avec l'approche concurrente la plus forte",
                    "Compare cette approche avec la concurrence la plus forte mentionnée dans l'article (résultats, coût, limites), avec citations de pages."),
                ("▤", "Construis un parcours de lecture en cinq articles autour de ce travail",
                    "Construis un parcours de lecture en 5 articles autour de ce travail (prérequis, fondations et prolongements).")
            ]
            :
            [
                ("☑", "Liste de contrôle pour reproduire un article",
                    "Aide-moi à construire une liste de contrôle rigoureuse pour reproduire un article scientifique."),
                ("⚠", "Auditer les hypothèses d'une étude",
                    "Quelles questions critiques poser pour vérifier les hypothèses et limites d'une étude expérimentale ?"),
                ("⚖", "Comparer deux méthodes scientifiques (@)",
                    "Comment comparer deux approches scientifiques concurrentes ? Tu peux mentionner un article avec @arXivId."),
                ("▤", "Construire un parcours de lecture en 5 articles",
                    "Propose un parcours de lecture progressif en 5 articles autour d'un sujet scientifique.")
            ];

        var sb = new StringBuilder();
        sb.Append("""<div class="axw-asst-empty">""");
        if (hasPaper)
            sb.Append($"""<div class="axw-asst-badge">arXiv:{E(paperId)} · Texte intégral</div>""");
        sb.Append($"""<h3>{E(heading)}</h3>""");
        sb.Append("""<div class="axw-starter-grid">""");
        foreach (var (icon, title, prompt) in cards)
        {
            var payload = hasPaper ? $"{paperId}|{prompt}" : prompt;
            sb.Append($"""<button class="axw-starter-card" data-action="assistant-starter" data-value="{E(payload)}"><span class="axw-starter-top"><span class="axw-starter-ico">{icon}</span><span class="muted">›</span></span><span class="axw-starter-lbl">{E(title)}</span></button>""");
        }
        sb.Append("</div></div>");
        return sb.ToString();
    }

    public static string ResearcherDirectory(
        string query,
        IReadOnlyList<ResearcherSummary> researchers,
        IReadOnlyList<ResearcherSummary> following,
        bool isOnline)
    {
        var sb = new StringBuilder();
        sb.Append("""<header class="tool-head"><h2>Chercheurs</h2><p>Profils d'auteurs (OpenAlex), métriques h-index/citations, abonnements et accès direct Google Scholar.</p></header>""");
        sb.Append("""<div class="discover-bar" data-form>""");
        sb.Append($"""<div class="search-row"><input class="search-input" type="text" name="query" value="{E(query)}" placeholder="Rechercher un chercheur (ex. Yoshua Bengio, Demis Hassabis)…" data-submit-action="researcher-search" /><button class="btn primary" data-action="researcher-search">Rechercher</button></div></div>""");

        if (following.Count > 0)
        {
            sb.Append($"""<div class="group">CHERCHEURS SUIVIS ({following.Count})</div>""");
            foreach (var f in following)
                AppendResearcherCard(sb, f);
        }

        sb.Append($"""<div class="group">{(string.IsNullOrWhiteSpace(query) ? "CHERCHEURS SUGGÉRÉS" : $"RÉSULTATS POUR « {E(query)} »")}</div>""");
        if (researchers.Count == 0)
        {
            sb.Append("""<div class="hint">Aucun chercheur trouvé pour cette recherche.</div>""");
        }
        else
        {
            foreach (var r in researchers)
                AppendResearcherCard(sb, r);
        }

        return sb.ToString();
    }

    public static string ResearcherProfileView(ResearcherProfile profile)
    {
        var sb = new StringBuilder();
        sb.Append("""<div class="article-nav"><button class="btn small" data-action="open-researchers">← Tous les chercheurs</button>""");
        var followClass = profile.IsFollowing ? "btn small" : "btn small primary";
        sb.Append($"""<div class="actions" style="margin:0"><button class="{followClass}" data-action="researcher-follow" data-value="{E($"{profile.Id}|{profile.Name}|{profile.Affiliation ?? ""}")}">{(profile.IsFollowing ? "Suivi" : "+ Suivre")}</button><a class="btn small" href="{E(profile.GoogleScholarUrl)}">Voir sur Google Scholar ↗</a></div></div>""");

        sb.Append("""<section class="card">""");
        sb.Append($"""<h2 style="margin:0 0 4px">{E(profile.Name)}</h2>""");
        sb.Append($"""<p class="muted" style="margin:0 0 10px">{E(profile.Affiliation ?? "Affiliation non renseignée")}{(!string.IsNullOrWhiteSpace(profile.CountryCode) ? $" · {E(profile.CountryCode)}" : "")}</p>""");
        sb.Append("""<div class="offline-stats">""");
        sb.Append($"""<div class="stat-pill"><strong>{(profile.HIndex > 0 ? profile.HIndex.ToString() : "—")}</strong><span>h-index</span></div>""");
        sb.Append($"""<div class="stat-pill"><strong>{(profile.CitationsCount > 0 ? FormatCount(profile.CitationsCount) : "—")}</strong><span>citations</span></div>""");
        sb.Append($"""<div class="stat-pill"><strong>{(profile.WorksCount > 0 ? FormatCount(profile.WorksCount) : "—")}</strong><span>travaux</span></div>""");
        sb.Append("</div>");
        if (profile.Topics.Count > 0)
            sb.Append($"""<p class="muted small" style="margin:6px 0 0">Domaines : {E(string.Join(" · ", profile.Topics))}</p>""");
        sb.Append("</section>");

        sb.Append($"""<div class="group">PUBLICATIONS RÉCENTES ({profile.RecentWorks.Count})</div>""");
        if (profile.RecentWorks.Count == 0)
        {
            sb.Append($"""<div class="hint">Consultez la liste complète sur <a href="{E(profile.GoogleScholarUrl)}">Google Scholar</a>.</div>""");
        }
        else
        {
            foreach (var w in profile.RecentWorks)
            {
                sb.Append("""<section class="card">""");
                sb.Append($"""<div class="q-num">{(w.Year is { } y ? y.ToString() : "")}{(!string.IsNullOrWhiteSpace(w.Venue) ? $" · {E(w.Venue)}" : "")}{(w.CitationsCount > 0 ? $" · {w.CitationsCount} citations" : "")}</div>""");
                if (!string.IsNullOrWhiteSpace(w.ArxivId))
                    sb.Append($"""<a class="paper-title" data-action="article-open" data-value="{E(w.ArxivId)}">{E(w.Title)}</a>""");
                else if (!string.IsNullOrWhiteSpace(w.Url))
                    sb.Append($"""<a class="paper-title" href="{E(w.Url)}">{E(w.Title)}</a>""");
                else
                    sb.Append($"""<strong>{E(w.Title)}</strong>""");
                if (w.CoAuthors.Count > 0)
                    sb.Append($"""<p class="paper-authors">{E(string.Join(" · ", w.CoAuthors))}</p>""");
                sb.Append("</section>");
            }
        }
        return sb.ToString();
    }

    public static string OfflineLibrary(OfflineLibrarySummary summary, bool isOnline, string? syncStatus = null)
    {
        var sb = new StringBuilder();
        sb.Append("""<header class="tool-head"><h2>Bibliothèque hors connexion</h2><p>Tout ce qui a été téléchargé en arrière-plan sur ce poste. Vous pouvez relire sans Internet et supprimer les documents ou les explications de l'agent dont vous n'avez plus besoin.</p></header>""");

        if (!string.IsNullOrWhiteSpace(syncStatus))
            sb.Append($"""<p class="muted small">{E(syncStatus)}</p>""");

        sb.Append("""<div class="offline-stats">""");
        sb.Append($"""<div class="stat-pill"><strong>{summary.Articles.Count}</strong><span>article{(summary.Articles.Count > 1 ? "s" : "")}</span></div>""");
        sb.Append($"""<div class="stat-pill"><strong>{summary.Courses.Count(c => c.HasLocalDocument)}</strong><span>document{(summary.Courses.Count(c => c.HasLocalDocument) > 1 ? "s" : "")}</span></div>""");
        sb.Append($"""<div class="stat-pill"><strong>{summary.Courses.Count(c => c.HasAgentExplanations)}</strong><span>discussion{(summary.Courses.Count(c => c.HasAgentExplanations) > 1 ? "s" : "")} IA</span></div>""");
        sb.Append($"""<div class="stat-pill"><strong>{E(OfflineLibraryManager.FormatBytes(summary.TotalBytes))}</strong><span>sur ce poste</span></div>""");
        if (summary.TotalItems > 0)
            sb.Append("""<button class="btn small danger" data-action="offline-clear-all">Tout nettoyer</button>""");
        sb.Append("</div>");

        if (summary.TotalItems == 0)
        {
            sb.Append("""<div class="hint">Aucun document ni article n'est encore stocké hors connexion. Ouvrez un cours ou un article dans « Explorer » : il se téléchargera automatiquement en arrière-plan.</div>""");
            return sb.ToString();
        }

        sb.Append("""<div class="group">ARTICLES DÉCOUVERTS &amp; ENREGISTRÉS</div>""");
        if (summary.Articles.Count == 0)
        {
            sb.Append("""<p class="muted small">Aucun article scientifique enregistré localement.</p>""");
        }
        else
        {
            foreach (var a in summary.Articles)
            {
                var status = a.HasLocalPdf ? "PDF + fiche hors connexion" : "Fiche + résumé hors connexion";
                sb.Append("""<section class="card offline-card">""");
                sb.Append($"""<div class="q-num">arXiv:{E(a.Paper.Id)} · {E(status)} · {E(OfflineLibraryManager.FormatBytes(a.TotalBytes))}</div>""");
                sb.Append($"""<strong class="offline-title">{E(a.Paper.Title)}</strong>""");
                sb.Append($"""<p class="muted small">Enregistré le {E(FormatDate(a.SavedAt))}</p>""");
                sb.Append("""<div class="actions">""");
                sb.Append($"""<button class="btn small primary" data-action="article-open-offline" data-value="{E(a.Paper.Id)}">Lire hors connexion</button>""");
                if (isOnline)
                    sb.Append($"""<button class="btn small" data-action="article-import" data-value="{E(a.Paper.Id)}">Importer en cours</button>""");
                sb.Append($"""<button class="btn small danger" data-action="offline-delete-article" data-value="{E(a.Paper.Id)}">Supprimer l'article</button>""");
                sb.Append("</div></section>");
            }
        }

        sb.Append("""<div class="group">DOCUMENTS &amp; EXPLICATIONS DE L'AGENT</div>""");
        if (summary.Courses.Count == 0)
        {
            sb.Append("""<p class="muted small">Aucun document ni explication d'agent enregistré localement.</p>""");
        }
        else
        {
            foreach (var c in summary.Courses)
            {
                var parts = new List<string>();
                if (c.HasLocalDocument)
                {
                    var pdfTag = c.LocalPdfRelativePaths.Count > 0 ? $" + {c.LocalPdfRelativePaths.Count} PDF" : "";
                    parts.Add($"Document{pdfTag} ({OfflineLibraryManager.FormatBytes(c.DocumentBytes)})");
                }
                if (c.HasAgentExplanations)
                    parts.Add($"{c.AgentMessageCount} échange{(c.AgentMessageCount > 1 ? "s" : "")} IA ({OfflineLibraryManager.FormatBytes(c.AgentBytes)})");

                sb.Append("""<section class="card offline-card">""");
                sb.Append($"""<div class="q-num">{E(string.IsNullOrWhiteSpace(c.Subject) ? "Document" : c.Subject)} · {E(string.Join(" · ", parts))}</div>""");
                sb.Append($"""<strong class="offline-title">{E(c.Title)}</strong>""");
                sb.Append($"""<p class="muted small">Dernière lecture : {E(FormatDate(c.LastOpenedAt))}</p>""");
                sb.Append("""<div class="actions">""");
                if (c.HasLocalDocument)
                    sb.Append($"""<button class="btn small primary" data-action="open-course" data-value="{c.CourseId}">Ouvrir le document</button>""");
                if (c.HasAgentExplanations)
                    sb.Append($"""<button class="btn small danger" data-action="offline-delete-agent" data-value="{c.CourseId}">Supprimer les explications IA</button>""");
                if (c.HasLocalDocument && c.HasAgentExplanations)
                {
                    sb.Append($"""<button class="btn small danger" data-action="offline-delete-course-only" data-value="{c.CourseId}">Supprimer le document seul</button>""");
                    sb.Append($"""<button class="btn small danger" data-action="offline-delete-course-all" data-value="{c.CourseId}">Supprimer document + IA</button>""");
                }
                else if (c.HasLocalDocument)
                {
                    sb.Append($"""<button class="btn small danger" data-action="offline-delete-course-all" data-value="{c.CourseId}">Supprimer du poste</button>""");
                }
                sb.Append("</div></section>");
            }
        }

        return sb.ToString();
    }

    private static string RenderMarkdownWithPageButtons(string markdown, string paperId)
    {
        var html = MarkdownRenderer.Render(markdown).Html;
        return PageCiteRegex.Replace(html, m =>
            $"<button class=\"axw-page-cite\" data-action=\"article-pdf-page\" data-value=\"{E($"{paperId}|{m.Groups[1].Value}")}\">[p{m.Groups[1].Value}]</button>");
    }

    private static void AppendResearcherCard(StringBuilder sb, ResearcherSummary r)
    {
        var followClass = r.IsFollowing ? "btn small" : "btn small primary";
        sb.Append("""<section class="card axw-res-card">""");
        sb.Append("""<div class="axw-res-row">""");
        sb.Append($"""<a class="axw-res-info" data-action="researcher-open" data-value="{E(r.Id)}"><span class="axw-avatar">{E(Initial(r.Name))}</span><span class="axw-res-txt"><strong>{E(r.Name)}</strong><small>{E(r.Affiliation ?? "Affiliation non renseignée")}</small></span></a>""");
        sb.Append($"""<button class="{followClass}" data-action="researcher-follow" data-value="{E($"{r.Id}|{r.Name}|{r.Affiliation ?? ""}")}">{(r.IsFollowing ? "Suivi" : "+ Suivre")}</button>""");
        sb.Append("</div>");
        if (r.HIndex > 0 || r.CitationsCount > 0)
            sb.Append($"""<div class="muted small" style="margin-top:6px">h-index {r.HIndex} · {E(FormatCount(r.CitationsCount))} citations</div>""");
        sb.Append($"""<div class="actions"><button class="btn small" data-action="researcher-open" data-value="{E(r.Id)}">Voir le profil</button><a class="btn small" href="{E(r.GoogleScholarUrl)}">Google Scholar ↗</a></div>""");
        sb.Append("</section>");
    }

    private static void AppendTab(StringBuilder sb, string value, string label, string activeMode)
    {
        var active = string.Equals(value, activeMode, StringComparison.OrdinalIgnoreCase) ? " on" : "";
        sb.Append($"""<button class="pill-tab{active}" data-action="discover-mode" data-value="{E(value)}">{E(label)}</button>""");
    }

    private static void AppendPaperCard(
        StringBuilder sb,
        ExplorerPaper paper,
        string? reason,
        OfflineArticleEntry? offline,
        bool isOnline)
    {
        sb.Append("""<section class="card paper-card">""");
        sb.Append($"""<div class="paper-kicker"><span>arXiv:{E(paper.Id)}</span> · <span>{E(FormatDay(paper.PublishedAt))}</span>""");
        if (!string.IsNullOrWhiteSpace(reason))
            sb.Append($""" · <span>{E(reason)}</span>""");
        if (offline?.HasLocalPdf == true)
            sb.Append(""" · <span class="badge-ok">PDF hors connexion</span>""");
        else if (offline is not null)
            sb.Append(""" · <span class="badge-local">Enregistré hors connexion</span>""");
        sb.Append("</div>");

        sb.Append($"""<a class="paper-title" data-action="article-open" data-value="{E(paper.Id)}">{E(paper.Title)}</a>""");
        if (paper.Authors.Count > 0)
        {
            sb.Append("""<div class="axw-author-chips">""");
            foreach (var author in paper.Authors.Take(4))
                sb.Append($"""<button class="axw-author-chip" data-action="researcher-open" data-value="{E(author)}"><span class="axw-dot">{E(Initial(author))}</span><span>{E(author)}</span></button>""");
            if (paper.Authors.Count > 4)
                sb.Append($"""<span class="muted small">+{paper.Authors.Count - 4}</span>""");
            sb.Append("</div>");
        }

        var snippet = paper.Abstract.Length > 260 ? paper.Abstract[..257] + "…" : paper.Abstract;
        sb.Append($"""<p class="paper-snippet">{E(snippet)}</p>""");

        var figUrl = OfflineLibraryManager.ToOfflineUrl(offline?.LocalFigureRelativePath)
            ?? (isOnline ? paper.ThumbnailUrl : null);
        if (!string.IsNullOrWhiteSpace(figUrl))
            sb.Append($"""<a class="paper-thumb" data-action="article-open" data-value="{E(paper.Id)}"><img src="{E(figUrl)}" alt="Figure publiée de {E(paper.Title)}" loading="lazy" /></a>""");

        sb.Append("""<div class="actions">""");
        sb.Append($"""<button class="btn small primary" data-action="article-open" data-value="{E(paper.Id)}">Aperçu IA &amp; Résumé</button>""");
        sb.Append($"""<button class="btn small" data-action="article-open-pdf" data-value="{E(paper.Id)}">PDF &amp; Assistant</button>""");
        if (offline is null)
            sb.Append($"""<button class="btn small" data-action="article-save" data-value="{E(paper.Id)}">Enregistrer</button>""");
        else
            sb.Append($"""<button class="btn small danger" data-action="offline-delete-article" data-value="{E(paper.Id)}">Supprimer</button>""");
        if (isOnline)
        {
            sb.Append($"""<button class="btn small" data-action="article-relevant" data-value="{E(paper.Id)}">Pertinent</button>""");
            sb.Append($"""<button class="btn small" data-action="article-import" data-value="{E(paper.Id)}">+ Cours</button>""");
        }
        sb.Append("</div></section>");
    }
}
