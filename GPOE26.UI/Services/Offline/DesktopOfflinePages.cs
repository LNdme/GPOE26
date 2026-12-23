using System.Globalization;
using System.Net;
using System.Text;
using GPOE26.UI.Models;

namespace GPOE26.UI.Services.Offline;

/// <summary>
/// Vues HTML éditoriales (WebView2) pour la découverte d'articles, la lecture hors connexion
/// et la gestion/suppression sélective du cache local dans GPOE26.Windows.
/// Tout texte externe est systématiquement encodé via <see cref="WebUtility.HtmlEncode"/>.
/// </summary>
public static class DesktopOfflinePages
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    private static string E(string? text) => WebUtility.HtmlEncode(text ?? "");

    private static string FormatDate(DateTime utc) =>
        utc.ToLocalTime().ToString("d MMM yyyy 'à' HH:mm", Fr);

    private static string FormatDay(DateTimeOffset date) =>
        date.ToLocalTime().ToString("d MMM yyyy", Fr);

    public static string Discover(
        string query,
        string mode,
        ExplorerSearchResult? result,
        IReadOnlyDictionary<string, OfflineArticleEntry> offlineById,
        bool isOnline,
        DateTime? cachedAt = null,
        string? statusBanner = null)
    {
        var sb = new StringBuilder();
        sb.Append("""<header class="tool-head"><h2>Découvrir des articles</h2><p>Articles scientifiques arXiv. Chaque article ouvert ou enregistré se télécharge automatiquement en arrière-plan pour la lecture hors connexion.</p></header>""");

        if (!isOnline || cachedAt is not null)
        {
            var when = cachedAt is not null ? $" · copie du {E(FormatDate(cachedAt.Value))}" : "";
            sb.Append($"""<p class="stale">Mode hors connexion{when} — vous consultez les articles déjà mis en cache sur ce poste.</p>""");
        }
        if (!string.IsNullOrWhiteSpace(statusBanner))
            sb.Append($"""<p class="warn">{E(statusBanner)}</p>""");

        // Barre de recherche + onglets de tri
        sb.Append("""<div class="discover-bar" data-form>""");
        sb.Append($"""<div class="search-row"><input class="search-input" type="text" name="query" value="{E(query)}" placeholder="Rechercher un sujet, un auteur ou un identifiant arXiv…" data-submit-action="discover-search" /><button class="btn primary" data-action="discover-search">Rechercher</button></div>""");
        sb.Append("""<div class="pill-tabs" role="tablist">""");
        AppendTab(sb, "for-you", "Pour vous", mode);
        AppendTab(sb, "latest", "Plus récents", mode);
        AppendTab(sb, "saved", $"Enregistrés ({offlineById.Count})", mode);
        sb.Append("</div></div>");

        if (mode == "saved")
        {
            var savedList = offlineById.Values.OrderByDescending(a => a.LastOpenedAt).ToList();
            if (savedList.Count == 0)
            {
                sb.Append("""<div class="hint">Aucun article enregistré hors connexion pour l'instant. Ouvrez ou enregistrez un article depuis « Pour vous » ou « Plus récents » : sa fiche, sa figure et son PDF se téléchargeront automatiquement en arrière-plan.</div>""");
                return sb.ToString();
            }

            foreach (var entry in savedList)
                AppendPaperCard(sb, entry.Paper, entry.Reason, entry, isOnline);
            return sb.ToString();
        }

        if (result is null || result.Papers.Count == 0)
        {
            sb.Append("""<div class="hint">Aucun article à afficher. Essayez un autre mot-clé ou ouvrez l'onglet « Enregistrés » pour relire vos articles hors connexion.</div>""");
            return sb.ToString();
        }

        foreach (var paper in result.Papers)
        {
            result.Reasons.TryGetValue(paper.Id, out var reason);
            offlineById.TryGetValue(paper.Id, out var offline);
            AppendPaperCard(sb, paper, reason, offline, isOnline);
        }

        return sb.ToString();
    }

    public static string ArticleReader(
        OfflineArticleEntry entry,
        bool isOnline,
        bool downloadingPdf,
        string backAction = "discover-back")
    {
        var paper = entry.Paper;
        var sb = new StringBuilder();
        sb.Append("""<div class="article-nav">""");
        sb.Append($"""<button class="btn small" data-action="{E(backAction)}">← Retour</button>""");
        sb.Append("""<div class="actions" style="margin:0">""");
        if (isOnline)
        {
            sb.Append($"""<button class="btn small primary" data-action="article-import" data-value="{E(paper.Id)}">+ Importer en cours (Agent IA)</button>""");
        }
        sb.Append($"""<button class="btn small danger" data-action="offline-delete-article" data-value="{E(paper.Id)}">Supprimer du poste</button>""");
        sb.Append("</div></div>");

        sb.Append("""<article class="paper-detail">""");
        sb.Append($"""<div class="paper-kicker"><span>arXiv:{E(paper.Id)}</span> · <span>Publié le {E(FormatDay(paper.PublishedAt))}</span>""");
        if (entry.HasLocalPdf)
            sb.Append($""" · <span class="badge-ok">Hors connexion ({E(OfflineLibraryManager.FormatBytes(entry.TotalBytes))})</span>""");
        else if (downloadingPdf)
            sb.Append(""" · <span class="badge-sync">Téléchargement du PDF en arrière-plan…</span>""");
        else
            sb.Append(""" · <span class="badge-local">Fiche enregistrée hors connexion</span>""");
        sb.Append("</div>");

        sb.Append($"""<h1>{E(paper.Title)}</h1>""");
        if (paper.Authors.Count > 0)
            sb.Append($"""<p class="paper-authors">{E(string.Join(" · ", paper.Authors.Take(8)))}{(paper.Authors.Count > 8 ? $" +{paper.Authors.Count - 8} autres" : "")}</p>""");

        var figureUrl = OfflineLibraryManager.ToOfflineUrl(entry.LocalFigureRelativePath)
            ?? (isOnline ? paper.ThumbnailUrl : null);
        if (!string.IsNullOrWhiteSpace(figureUrl))
        {
            sb.Append($"""<figure class="paper-figure"><img src="{E(figureUrl)}" alt="Figure principale de l'article" /></figure>""");
        }

        sb.Append("""<section class="paper-section"><div class="group">RÉSUMÉ</div>""");
        sb.Append($"""<p class="paper-abstract">{E(paper.Abstract)}</p></section>""");

        // Raccourcis pour interroger l'agent directement sur cet article
        sb.Append("""<section class="paper-section"><div class="group">INTERROGER L'AGENT SUR CET ARTICLE</div>""");
        sb.Append("""<div class="actions" style="margin-top:6px">""");
        sb.Append($"""<button class="btn small primary" data-action="article-ask-agent" data-value="{E($"{paper.Id}|Résume l'article « {paper.Title} » (arXiv:{paper.Id}) en 5 points essentiels.")}">Résumer en 5 points</button>""");
        sb.Append($"""<button class="btn small" data-action="article-ask-agent" data-value="{E($"{paper.Id}|Explique la méthode principale et les équations clés de l'article « {paper.Title} ».")}">Expliquer la méthode</button>""");
        sb.Append($"""<button class="btn small" data-action="article-ask-agent" data-value="{E($"{paper.Id}|Quelles sont les limites et applications concrètes de « {paper.Title} » ?")}">Limites &amp; applications</button>""");
        sb.Append("</div></section>");

        // Visionneuse PDF locale hors connexion (ou lien vers téléchargement)
        var pdfUrl = OfflineLibraryManager.ToOfflineUrl(entry.LocalPdfRelativePath);
        sb.Append("""<section class="paper-section"><div class="pdf-head"><div class="group" style="margin:0">DOCUMENT ORIGINAL (PDF)</div>""");
        if (pdfUrl is not null)
        {
            sb.Append("""<button class="btn small" data-action="toggle-pdf-dark">Lecture sombre PDF</button>""");
        }
        else if (isOnline && !downloadingPdf)
        {
            sb.Append($"""<button class="btn small" data-action="article-download-pdf" data-value="{E(paper.Id)}">Télécharger le PDF hors connexion</button>""");
        }
        sb.Append("</div>");

        if (pdfUrl is not null)
        {
            sb.Append($"""<iframe class="pdf-frame" src="{E(pdfUrl)}" title="{E(paper.Title)}"></iframe>""");
        }
        else if (downloadingPdf)
        {
            sb.Append("""<div class="loading"><span class="spinner"></span>Téléchargement du PDF en arrière-plan… Vous pouvez continuer à lire le résumé.</div>""");
        }
        else
        {
            sb.Append("""<div class="hint">Le PDF complet n'est pas encore téléchargé sur ce poste. Il se téléchargera automatiquement dès que la connexion sera disponible.</div>""");
        }
        sb.Append("</section></article>");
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
            sb.Append("""<div class="hint">Aucun document ni article n'est encore stocké hors connexion. Ouvrez un cours ou un article dans « Découvrir » : il se téléchargera automatiquement en arrière-plan.</div>""");
            return sb.ToString();
        }

        // Section 1 : Articles scientifiques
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

        // Section 2 : Documents / cours & explications de l'agent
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
                {
                    parts.Add($"{c.AgentMessageCount} échange{(c.AgentMessageCount > 1 ? "s" : "")} IA ({OfflineLibraryManager.FormatBytes(c.AgentBytes)})");
                }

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
            sb.Append($""" · <span class="badge-ok">PDF hors connexion</span>""");
        else if (offline is not null)
            sb.Append(""" · <span class="badge-local">Enregistré hors connexion</span>""");
        sb.Append("</div>");

        sb.Append($"""<a class="paper-title" data-action="article-open" data-value="{E(paper.Id)}">{E(paper.Title)}</a>""");
        if (paper.Authors.Count > 0)
            sb.Append($"""<p class="paper-authors">{E(string.Join(" · ", paper.Authors.Take(4)))}{(paper.Authors.Count > 4 ? $" +{paper.Authors.Count - 4} autres" : "")}</p>""");

        var snippet = paper.Abstract.Length > 260 ? paper.Abstract[..257] + "…" : paper.Abstract;
        sb.Append($"""<p class="paper-snippet">{E(snippet)}</p>""");

        var figUrl = OfflineLibraryManager.ToOfflineUrl(offline?.LocalFigureRelativePath)
            ?? (isOnline ? paper.ThumbnailUrl : null);
        if (!string.IsNullOrWhiteSpace(figUrl))
        {
            sb.Append($"""<a class="paper-thumb" data-action="article-open" data-value="{E(paper.Id)}"><img src="{E(figUrl)}" alt="Figure publiée de {E(paper.Title)}" loading="lazy" /></a>""");
        }

        sb.Append("""<div class="actions">""");
        sb.Append($"""<button class="btn small primary" data-action="article-open" data-value="{E(paper.Id)}">Lire l'article</button>""");
        if (offline is null)
            sb.Append($"""<button class="btn small" data-action="article-save" data-value="{E(paper.Id)}">Enregistrer hors connexion</button>""");
        else
            sb.Append($"""<button class="btn small danger" data-action="offline-delete-article" data-value="{E(paper.Id)}">Supprimer du poste</button>""");
        if (isOnline)
        {
            sb.Append($"""<button class="btn small" data-action="article-relevant" data-value="{E(paper.Id)}">Pertinent</button>""");
            sb.Append($"""<button class="btn small" data-action="article-import" data-value="{E(paper.Id)}">+ Importer en cours</button>""");
        }
        sb.Append("</div></section>");
    }
}
