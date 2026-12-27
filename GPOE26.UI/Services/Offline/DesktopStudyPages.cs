using System.Net;
using System.Text;
using GPOE26.UI.Models;

namespace GPOE26.UI.Services.Offline;

/// <summary>
/// Rendu HTML sobre et compact (thème OpenCode Sombre noir/marron/blanc et mode Clair QM)
/// pour les vues de l'application Windows : Accueil, Notes, Projets, Atelier projet, Sessions,
/// Paramètres, Palette Ctrl+K et panneau latéral Notes d'étude.
/// Tout texte utilisateur ou distant est systématiquement échappé via <see cref="WebUtility.HtmlEncode"/>.
/// </summary>
public static class DesktopStudyPages
{
    private static string E(string? text) => WebUtility.HtmlEncode(text ?? "");
    private static string Md(string? markdown) => MarkdownRenderer.Render(markdown ?? "").Html;

    public static string Home(StudyStudioSnapshot snap, int courseCount, int offlineCount)
    {
        var sb = new StringBuilder();
        sb.Append("""<div class="dw-page">""");
        sb.Append("""
            <header class="dw-head">
              <div>
                <h1>Accueil</h1>
                <p>Retrouvez vos lectures, vos notes et la prochaine étape de vos projets.</p>
              </div>
            </header>
            """);

        sb.Append("""<div class="dw-grid-2">""");

        // Colonne principale : Reprendre + À faire ensuite
        sb.Append("""<div class="dw-col">""");
        sb.Append("""<div class="dw-sec-head"><span>Reprendre</span></div>""");
        sb.Append("""<div class="dw-list">""");

        if (snap.LibraryItems.FirstOrDefault() is { } doc)
        {
            sb.Append($"""
                <button type="button" class="dw-row" data-action="studio-nav" data-value="offline">
                  <span class="dw-badge">{E(doc.Kind)}</span>
                  <span class="dw-row-main"><strong>{E(doc.Title)}</strong><small>{E(doc.Meta ?? doc.Collection)}</small></span>
                  <span class="dw-row-cta">Reprendre ›</span>
                </button>
                """);
        }
        if (snap.Notes.FirstOrDefault() is { } note)
        {
            sb.Append($"""
                <button type="button" class="dw-row" data-action="note-select" data-value="{E(note.Id)}">
                  <span class="dw-badge">NOTE</span>
                  <span class="dw-row-main"><strong>{E(note.Title)}</strong><small>{E(note.SourceRef ?? note.Status)}</small></span>
                  <span class="dw-row-cta">Ouvrir ›</span>
                </button>
                """);
        }
        if (snap.Sessions.FirstOrDefault() is { } sess)
        {
            sb.Append($"""
                <button type="button" class="dw-row" data-action="session-select" data-value="{E(sess.Id)}">
                  <span class="dw-badge">CHAT</span>
                  <span class="dw-row-main"><strong>{E(sess.Title)}</strong><small>{E(sess.ContextKind)} · {E(sess.ContextLabel)}</small></span>
                  <span class="dw-row-cta">Ouvrir ›</span>
                </button>
                """);
        }
        sb.Append("</div>");

        var activeProject = snap.Projects.FirstOrDefault(p => p.NextStep is not null) ?? snap.Projects.FirstOrDefault();
        sb.Append("""
            <div class="dw-sec-head" style="margin-top:18px">
              <span>À faire ensuite</span>
              <button type="button" class="dw-link" data-action="studio-nav" data-value="projects">Tous les projets ›</button>
            </div>
            """);
        if (activeProject is not null)
        {
            var next = activeProject.NextStep;
            sb.Append($"""
                <div class="dw-list">
                  <button type="button" class="dw-row" data-action="project-open" data-value="{E(activeProject.Id)}">
                    <span class="dw-row-main">
                      <strong>{E(next?.Title ?? activeProject.Title)}</strong>
                      <small>{E(activeProject.Title)} · {(next is not null ? $"Étape {next.Order} sur {activeProject.TotalSteps}" : activeProject.Status)}</small>
                    </span>
                    <span class="dw-row-cta">Voir le plan ›</span>
                  </button>
                </div>
                """);
        }
        sb.Append("</div>");

        // Colonne droite : Démarrer + Projet actif
        sb.Append("""<div class="dw-col">""");
        sb.Append("""<div class="dw-sec-head"><span>Démarrer</span></div>""");
        sb.Append("""
            <div class="dw-list">
              <button type="button" class="dw-row" data-action="studio-new-session">
                <span class="dw-row-main"><strong>Nouvelle session</strong><small>Poser une question ou étudier un sujet</small></span>
                <span class="dw-plus">+</span>
              </button>
              <button type="button" class="dw-row" data-action="studio-nav" data-value="discover">
                <span class="dw-row-main"><strong>Explorer des articles</strong><small>Rechercher sur arXiv et lire hors connexion</small></span>
                <span class="dw-plus">+</span>
              </button>
              <button type="button" class="dw-row" data-action="studio-nav" data-value="projects">
                <span class="dw-row-main"><strong>Nouveau projet</strong><small>Prototype, article scientifique, site web ou circuit</small></span>
                <span class="dw-plus">+</span>
              </button>
            </div>
            """);

        if (activeProject is not null)
        {
            sb.Append($"""
                <div class="dw-card" style="margin-top:12px">
                  <div class="dw-card-title">{E(activeProject.Title)}</div>
                  <div class="dw-muted">{activeProject.CompletedSteps} étape{(activeProject.CompletedSteps > 1 ? "s" : "")} sur {activeProject.TotalSteps} terminée{(activeProject.CompletedSteps > 1 ? "s" : "")}</div>
                  <div class="dw-bar"><i style="width:{activeProject.ProgressPercent}%"></i></div>
                  <div class="dw-muted" style="margin-top:8px">{snap.Notes.Count} note(s) · {courseCount} cours · {offlineCount} hors connexion</div>
                </div>
                """);
        }

        sb.Append("</div></div></div>");
        return sb.ToString();
    }

    public static string Notes(StudyStudioSnapshot snap, string? notebookId, string? selectedNoteId, string query = "", string? toast = null)
    {
        var activeNb = string.IsNullOrWhiteSpace(notebookId) ? null : snap.Notebooks.FirstOrDefault(n => n.Id == notebookId);
        var filtered = snap.Notes
            .Where(n => activeNb is null || string.Equals(n.NotebookId, activeNb.Id, StringComparison.OrdinalIgnoreCase))
            .Where(n => string.IsNullOrWhiteSpace(query)
                || n.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || n.Content.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (n.SourceRef?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            .OrderByDescending(n => n.UpdatedAt)
            .ToList();

        var selected = filtered.FirstOrDefault(n => string.Equals(n.Id, selectedNoteId, StringComparison.OrdinalIgnoreCase))
            ?? filtered.FirstOrDefault();

        var sb = new StringBuilder();
        sb.Append("""<div class="dw-page">""");
        sb.Append("""
            <header class="dw-head">
              <div>
                <h1>Notes</h1>
                <p>Reliez vos idées à un passage, une lecture ou un projet.</p>
              </div>
              <div class="dw-head-actions">
                <button type="button" class="btn compact" data-action="note-export">Exporter .md</button>
                <button type="button" class="btn compact primary" data-action="note-new">+ Nouvelle note</button>
              </div>
            </header>
            """);

        if (!string.IsNullOrWhiteSpace(toast))
            sb.Append($"""<div class="dw-toast">{E(toast)}</div>""");

        sb.Append($"""
            <div class="dw-search-row" data-form>
              <input class="search-input" name="q" value="{E(query)}" placeholder="Rechercher dans les notes…" data-submit-action="note-search" />
              <select name="notebookId" class="dw-select">
                <option value="">Tous les carnets ({snap.Notes.Count})</option>
            """);
        foreach (var nb in snap.Notebooks)
        {
            var sel = activeNb?.Id == nb.Id ? " selected" : "";
            sb.Append($"""<option value="{E(nb.Id)}"{sel}>{E(nb.Title)}</option>""");
        }
        sb.Append("""
              </select>
              <button type="button" class="btn compact" data-action="note-search">Filtrer</button>
            </div>
            """);

        sb.Append("""<div class="dw-split-notes">""");

        // Liste gauche
        sb.Append("""<div class="dw-col">""");
        sb.Append($"""<div class="dw-sec-head"><span>{E(activeNb?.Title ?? "Tous les carnets")}</span><small>{filtered.Count}</small></div>""");
        if (filtered.Count == 0)
        {
            sb.Append("""<div class="hint">Aucune note pour ce filtre. Cliquez sur « + Nouvelle note ».</div>""");
        }
        else
        {
            sb.Append("""<div class="dw-list">""");
            foreach (var n in filtered)
            {
                var on = selected?.Id == n.Id ? " on" : "";
                sb.Append($"""
                    <button type="button" class="dw-row{on}" data-action="note-select" data-value="{E(n.Id)}">
                      <span class="dw-row-main">
                        <strong>{E(n.Title)}</strong>
                        <small>{E(n.SourceRef ?? n.Status)}{(n.CreatedByAgent ? " · Agent" : "")}</small>
                      </span>
                      <span class="dw-row-cta">›</span>
                    </button>
                    """);
            }
            sb.Append("</div>");
        }
        sb.Append("</div>");

        // Éditeur droite
        sb.Append("""<div class="dw-col">""");
        if (selected is null)
        {
            sb.Append("""<div class="dw-card"><div class="dw-muted">Sélectionnez ou créez une note pour l'éditer.</div></div>""");
        }
        else
        {
            var nbName = snap.Notebooks.FirstOrDefault(nb => nb.Id == selected.NotebookId)?.Title ?? "Carnet";
            sb.Append($"""
                <div class="dw-card dw-editor" data-form>
                  <input type="hidden" name="noteId" value="{E(selected.Id)}" />
                  <div class="dw-editor-meta">
                    <span class="dw-muted">{E(nbName)} / {E(selected.Status)}</span>
                    <div class="dw-inline-btns">
                      <select name="status" class="dw-select compact">
                        <option value="Enregistrée"{(selected.Status == "Enregistrée" ? " selected" : "")}>Enregistrée</option>
                        <option value="À tester"{(selected.Status == "À tester" ? " selected" : "")}>À tester</option>
                        <option value="Synthèse"{(selected.Status == "Synthèse" ? " selected" : "")}>Synthèse</option>
                        <option value="Idée"{(selected.Status == "Idée" ? " selected" : "")}>Idée</option>
                      </select>
                      <button type="button" class="btn compact danger" data-action="note-delete" data-value="{E(selected.Id)}">Supprimer</button>
                    </div>
                  </div>
                  <input class="dw-title-input" name="title" value="{E(selected.Title)}" placeholder="Titre de la note…" />
                  <textarea class="dw-textarea" name="content" rows="9" placeholder="Vos notes d'étude en Markdown…">{E(selected.Content)}</textarea>
                  <div class="dw-source-panel">
                    <span class="dw-kicker">Source liée</span>
                    <input class="search-input" name="sourceRef" value="{E(selected.SourceRef)}" placeholder="Ex. SSUP3R · § Méthode" />
                  </div>
                  <div class="dw-editor-foot">
                    <label class="dw-inline-field">
                      <span class="dw-muted">Projet :</span>
                      <select name="projectId" class="dw-select compact">
                        <option value="">Aucun</option>
                """);
            foreach (var p in snap.Projects)
            {
                var pSel = string.Equals(selected.LinkedProjectId, p.Id, StringComparison.OrdinalIgnoreCase) ? " selected" : "";
                sb.Append($"""<option value="{E(p.Id)}"{pSel}>{E(p.Title)}</option>""");
            }
            sb.Append("""
                      </select>
                    </label>
                    <button type="button" class="btn compact primary" data-action="note-save">Enregistrer</button>
                  </div>
                </div>
                """);
        }
        sb.Append("</div></div></div>");
        return sb.ToString();
    }

    public static string Projects(StudyStudioSnapshot snap, string? selectedProjectId, string query = "", string statusFilter = "Tous", bool showCreator = false)
    {
        var filtered = snap.Projects
            .Where(p => statusFilter == "Tous" || string.Equals(p.Status, statusFilter, StringComparison.OrdinalIgnoreCase))
            .Where(p => string.IsNullOrWhiteSpace(query)
                || p.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || p.Goal.Contains(query, StringComparison.OrdinalIgnoreCase)
                || p.Domain.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.UpdatedAt)
            .ToList();

        var selected = filtered.FirstOrDefault(p => string.Equals(p.Id, selectedProjectId, StringComparison.OrdinalIgnoreCase))
            ?? filtered.FirstOrDefault();

        var sb = new StringBuilder();
        sb.Append("""<div class="dw-page">""");
        sb.Append("""
            <header class="dw-head">
              <div>
                <h1>Projets</h1>
                <p>Transformez vos lectures et vos notes en livrables concrets.</p>
              </div>
              <button type="button" class="btn compact primary" data-action="project-toggle-new">+ Nouveau projet</button>
            </header>
            """);

        if (showCreator)
        {
            sb.Append("""
                <div class="dw-card" data-form style="margin-bottom:14px">
                  <div class="dw-kicker">CRÉER UN PROJET COMPLEXE</div>
                  <div class="dw-form-row" style="margin-top:8px">
                    <input class="search-input" name="title" placeholder="Nom du projet (ex. Robot suiveur, Article 3D, Site docs…)" />
                    <select name="kind" class="dw-select">
                      <option value="Prototype">Prototype / Robot / Circuit</option>
                      <option value="Article">Article scientifique</option>
                      <option value="Web">Site web / App</option>
                      <option value="Documentation">Documentation</option>
                    </select>
                    <input class="search-input" name="domain" placeholder="Domaine (ex. Robotique, IA…)" />
                  </div>
                  <textarea class="dw-textarea" name="goal" rows="2" style="margin-top:8px" placeholder="Objectif vérifiable du projet…"></textarea>
                  <div class="dw-editor-foot" style="margin-top:8px">
                    <button type="button" class="btn compact" data-action="project-toggle-new">Annuler</button>
                    <button type="button" class="btn compact primary" data-action="project-create">Créer et ouvrir</button>
                  </div>
                </div>
                """);
        }

        sb.Append($"""
            <div class="dw-search-row" data-form>
              <input class="search-input" name="q" value="{E(query)}" placeholder="Filtrer les projets…" data-submit-action="project-search" />
              <button type="button" class="btn compact" data-action="project-search">Filtrer</button>
            </div>
            <div class="pill-tabs" style="margin-bottom:14px">
            """);
        foreach (var tab in new[] { "Tous", "En cours", "Brouillon", "Terminé", "Archivé" })
        {
            var on = statusFilter == tab ? " on" : "";
            sb.Append($"""<button type="button" class="pill-tab{on}" data-action="project-filter" data-value="{E(tab)}">{E(tab)}</button>""");
        }
        sb.Append("</div>");

        sb.Append("""<div class="dw-grid-2">""");
        sb.Append("""<div class="dw-col">""");
        sb.Append($"""<div class="dw-sec-head"><span>Vos projets</span><small>{filtered.Count}</small></div>""");
        sb.Append("""<div class="dw-list">""");
        foreach (var p in filtered)
        {
            var on = selected?.Id == p.Id ? " on" : "";
            var badge = p.Kind.ToUpperInvariant() switch { "PROTOTYPE" => "PROTO", "ARTICLE" => "ARTICLE", "WEB" => "WEB", _ => "DOC" };
            sb.Append($"""
                <div class="dw-row{on}" data-action="project-select" data-value="{E(p.Id)}">
                  <span class="dw-badge">{badge}</span>
                  <span class="dw-row-main">
                    <strong>{E(p.Title)}</strong>
                    <small>{E(p.Kind)} · {E(p.Status)} · {p.CompletedSteps} étape{(p.CompletedSteps > 1 ? "s" : "")} sur {p.TotalSteps}</small>
                  </span>
                  <button type="button" class="btn compact" data-action="project-open" data-value="{E(p.Id)}">Ouvrir ›</button>
                </div>
                """);
        }
        sb.Append("</div></div>");

        // Aperçu droite
        sb.Append("""<div class="dw-col">""");
        if (selected is not null)
        {
            sb.Append($"""
                <div class="dw-card">
                  <div class="dw-card-title">{E(selected.Title)}</div>
                  <p class="dw-muted" style="margin:6px 0 10px">{E(selected.Goal)}</p>
                  <div class="dw-bar"><i style="width:{selected.ProgressPercent}%"></i></div>
                  <div class="dw-divider"></div>
                  <div class="dw-kicker">PROCHAINE ÉTAPE</div>
                  <strong style="display:block;margin-top:4px">{E(selected.NextStep?.Title ?? "Toutes les étapes sont terminées")}</strong>
                  <p class="dw-muted" style="margin:3px 0 10px">{E(selected.NextStep?.Description ?? "")}</p>
                  <button type="button" class="btn compact primary" data-action="project-open" data-value="{E(selected.Id)}">Ouvrir l'atelier projet →</button>
                </div>
                """);
        }
        sb.Append("</div></div></div>");
        return sb.ToString();
    }

    public static string ProjectWorkshop(StudyStudioSnapshot snap, StudyProject project, string tab = "Plan", string? toast = null)
    {
        var sb = new StringBuilder();
        sb.Append("""<div class="dw-page">""");
        sb.Append("""<div class="dw-top-tabs">""");
        foreach (var t in new[] { "Plan", "Sources", "Journal", "Livrables" })
        {
            var on = string.Equals(tab, t, StringComparison.OrdinalIgnoreCase) ? " on" : "";
            sb.Append($"""<button type="button" class="pill-tab{on}" data-action="project-tab" data-value="{E(project.Id)}|{E(t)}">{E(t)}</button>""");
        }
        sb.Append($"""<button type="button" class="btn compact" style="margin-left:auto" data-action="project-export" data-value="{E(project.Id)}">↓ Dossier .md</button>""");
        sb.Append("""<button type="button" class="btn compact" data-action="studio-nav" data-value="projects">← Projets</button></div>""");

        if (!string.IsNullOrWhiteSpace(toast))
            sb.Append($"""<div class="dw-toast" style="margin-top:8px">{E(toast)}</div>""");

        sb.Append($"""
            <header class="dw-head" style="margin-top:10px">
              <div>
                <div class="dw-kicker">PROJET / {E(project.Domain.ToUpperInvariant())} · {E(project.Kind.ToUpperInvariant())}</div>
                <h1>{E(project.Title)}</h1>
                <p>{E(project.Goal)}</p>
              </div>
              <button type="button" class="btn compact primary" data-action="project-ask-agent" data-value="{E(project.Id)}">✦ Demander à l'agent</button>
            </header>
            <div class="dw-card" style="margin-bottom:14px">
              <div class="dw-sec-head" style="margin:0"><strong>{E(project.CurrentMilestone)}</strong><small>{project.CompletedSteps} / {project.TotalSteps} étapes terminées</small></div>
              <div class="dw-bar"><i style="width:{project.ProgressPercent}%"></i></div>
            </div>
            """);

        if (string.Equals(tab, "Plan", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append($"""
                <div class="dw-sec-head"><span>Plan de travail</span></div>
                <div class="dw-steps">
                """);
            foreach (var step in project.Steps.OrderBy(s => s.Order))
            {
                var done = string.Equals(step.Status, "Terminé", StringComparison.OrdinalIgnoreCase);
                var active = string.Equals(step.Status, "En cours", StringComparison.OrdinalIgnoreCase);
                var cls = done ? " done" : active ? " active" : "";
                sb.Append($"""
                    <div class="dw-step{cls}">
                      <div class="dw-step-head">
                        <button type="button" class="dw-step-num" data-action="step-cycle" data-value="{E(project.Id)}|{E(step.Id)}">{(done ? "✓" : step.Order.ToString("00"))}</button>
                        <div class="dw-row-main">
                          <strong>{E(step.Title)}</strong>
                          <small>{E(step.Description)}</small>
                        </div>
                        <button type="button" class="btn compact" data-action="step-cycle" data-value="{E(project.Id)}|{E(step.Id)}">{E(step.Status)}</button>
                      </div>
                    """);
                if (step.Checklist.Count > 0)
                {
                    sb.Append("""<div class="dw-checks">""");
                    foreach (var c in step.Checklist)
                    {
                        sb.Append($"""
                            <button type="button" class="dw-check{(c.Done ? " done" : "")}" data-action="check-toggle" data-value="{E(project.Id)}|{E(step.Id)}|{E(c.Id)}">
                              <span>{(c.Done ? "☑" : "☐")}</span><span>{E(c.Label)}</span>
                            </button>
                            """);
                    }
                    sb.Append("</div>");
                }
                sb.Append("</div>");
            }
            sb.Append("</div>");

            sb.Append($"""
                <div class="dw-card" data-form style="margin-top:12px">
                  <div class="dw-form-row">
                    <input type="hidden" name="projectId" value="{E(project.Id)}" />
                    <input class="search-input" name="stepTitle" placeholder="+ Ajouter une étape au plan…" />
                    <input class="search-input" name="stepDesc" placeholder="Description courte" />
                    <button type="button" class="btn compact primary" data-action="step-add">Ajouter</button>
                  </div>
                </div>
                """);
        }
        else if (string.Equals(tab, "Sources", StringComparison.OrdinalIgnoreCase))
        {
            var notes = snap.Notes.Where(n => string.Equals(n.LinkedProjectId, project.Id, StringComparison.OrdinalIgnoreCase)).ToList();
            sb.Append($"""<div class="dw-sec-head"><span>Notes liées ({notes.Count})</span></div><div class="dw-list">""");
            foreach (var n in notes)
            {
                sb.Append($"""
                    <button type="button" class="dw-row" data-action="note-select" data-value="{E(n.Id)}">
                      <span class="dw-badge">NOTE</span>
                      <span class="dw-row-main"><strong>{E(n.Title)}</strong><small>{E(n.SourceRef ?? n.Status)}</small></span>
                      <span class="dw-row-cta">Ouvrir ›</span>
                    </button>
                    """);
            }
            sb.Append("</div>");

            sb.Append($"""
                <div class="dw-sec-head" style="margin-top:14px">
                  <span>Documents &amp; articles ({project.Sources.Count})</span>
                  <button type="button" class="btn compact primary" data-action="project-upload-source" data-value="{E(project.Id)}">+ Importer un PDF / fichier</button>
                </div>
                <div class="dw-list">
                """);
            foreach (var s in project.Sources)
            {
                sb.Append($"""
                    <div class="dw-row">
                      <span class="dw-badge">{E(s.Kind.ToUpperInvariant())}</span>
                      <span class="dw-row-main"><strong>{E(s.Title)}</strong><small>{E(s.Reference ?? "")}</small></span>
                    </div>
                    """);
            }
            sb.Append("</div>");
        }
        else if (string.Equals(tab, "Journal", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append($"""
                <div class="dw-card" data-form style="margin-bottom:12px">
                  <input type="hidden" name="projectId" value="{E(project.Id)}" />
                  <input class="search-input" name="title" placeholder="Titre de l'observation ou de l'essai…" />
                  <textarea class="dw-textarea" name="content" rows="3" style="margin-top:6px" placeholder="Mesures, conditions, résultats…"></textarea>
                  <div class="dw-editor-foot" style="margin-top:6px">
                    <span></span>
                    <button type="button" class="btn compact primary" data-action="journal-add">Ajouter au journal</button>
                  </div>
                </div>
                """);
            foreach (var j in project.Journal.OrderByDescending(x => x.CreatedAt))
            {
                sb.Append($"""
                    <div class="dw-card" style="margin-bottom:8px">
                      <div class="dw-sec-head" style="margin:0 0 4px"><strong>{E(j.Title)}</strong><small>{E(j.Author)} · {j.CreatedAt.ToLocalTime():dd MMM HH:mm}</small></div>
                      <p style="margin:0">{E(j.Content)}</p>
                    </div>
                    """);
            }
        }
        else
        {
            sb.Append($"""
                <div class="dw-card" style="margin-bottom:10px">
                  <div class="dw-kicker" style="margin-bottom:6px">MODÈLES RAPIDES &amp; EXPORT (.MD / .TEX / .HTML)</div>
                  <div class="dw-inline-btns">
                    <button type="button" class="btn compact" data-action="deliverable-template" data-value="{E(project.Id)}|Manuscrit">+ Manuscrit</button>
                    <button type="button" class="btn compact" data-action="deliverable-template" data-value="{E(project.Id)}|Documentation">+ Documentation</button>
                    <button type="button" class="btn compact" data-action="deliverable-template" data-value="{E(project.Id)}|Code">+ Code</button>
                    <button type="button" class="btn compact" data-action="deliverable-template" data-value="{E(project.Id)}|Schéma">+ Schéma &amp; Simu</button>
                  </div>
                </div>
                <div class="dw-card" data-form style="margin-bottom:12px">
                  <input type="hidden" name="projectId" value="{E(project.Id)}" />
                  <div class="dw-form-row">
                    <input class="search-input" name="title" placeholder="Nouveau livrable (ex. Protocole, Schéma PCB…)" />
                    <select name="kind" class="dw-select compact">
                      <option value="Documentation">Documentation</option>
                      <option value="Manuscrit">Manuscrit</option>
                      <option value="Code">Code</option>
                      <option value="Schéma">Schéma</option>
                    </select>
                  </div>
                  <textarea class="dw-textarea" name="content" rows="3" style="margin-top:6px" placeholder="Contenu Markdown du livrable…"></textarea>
                  <div class="dw-editor-foot" style="margin-top:6px">
                    <span></span>
                    <button type="button" class="btn compact primary" data-action="deliverable-add">Ajouter le livrable</button>
                  </div>
                </div>
                """);

            if (project.Deliverables.Count == 0)
            {
                sb.Append("""<div class="hint">Aucun livrable rédigé pour l'instant. Utilisez un modèle ci-dessus ou demandez à l'agent de structurer votre documentation.</div>""");
            }
            else
            {
                foreach (var d in project.Deliverables.OrderByDescending(x => x.UpdatedAt))
                {
                    sb.Append($"""
                        <div class="dw-card" style="margin-bottom:10px">
                          <div class="dw-sec-head" style="margin:0 0 8px">
                            <strong>{E(d.Title)} <small style="font-weight:400">· {E(d.Kind)} · {E(d.Status)}</small></strong>
                            <div class="dw-inline-btns">
                              <button type="button" class="btn compact" data-action="deliverable-export" data-value="{E(project.Id)}|{E(d.Id)}|md">.md</button>
                              <button type="button" class="btn compact" data-action="deliverable-export" data-value="{E(project.Id)}|{E(d.Id)}|tex">.tex</button>
                              <button type="button" class="btn compact" data-action="deliverable-export" data-value="{E(project.Id)}|{E(d.Id)}|html">.html</button>
                            </div>
                          </div>
                          <div class="axw-prose">{Md(d.Content)}</div>
                        </div>
                        """);
                }
            }
        }

        sb.Append("</div>");
        return sb.ToString();
    }

    public static string Sessions(StudyStudioSnapshot snap, string? selectedSessionId)
    {
        var selected = snap.Sessions.FirstOrDefault(s => string.Equals(s.Id, selectedSessionId, StringComparison.OrdinalIgnoreCase))
            ?? snap.Sessions.FirstOrDefault();

        var sb = new StringBuilder();
        sb.Append("""
            <div class="dw-page">
              <header class="dw-head">
                <div>
                  <h1>Sessions</h1>
                  <p>Reprenez une conversation avec l'agent en gardant ses sources sous la main.</p>
                </div>
                <button type="button" class="btn compact primary" data-action="studio-new-session">+ Nouvelle session</button>
              </header>
              <div class="dw-split-notes">
                <div class="dw-col">
                  <div class="dw-list">
            """);
        foreach (var s in snap.Sessions)
        {
            var on = selected?.Id == s.Id ? " on" : "";
            sb.Append($"""
                <button type="button" class="dw-row{on}" data-action="session-select" data-value="{E(s.Id)}">
                  <span class="dw-row-main">
                    <strong>{E(s.Title)}</strong>
                    <small>{E(s.ContextKind)} · {E(s.ContextLabel)}</small>
                  </span>
                  <span class="dw-row-cta">›</span>
                </button>
                """);
        }
        sb.Append("</div></div><div class=\"dw-col\">");
        if (selected is not null)
        {
            sb.Append($"""
                <div class="dw-card">
                  <div class="dw-card-title">{E(selected.Title)}</div>
                  <div class="dw-divider"></div>
                  <div class="dw-msg-box">
                    <div class="dw-kicker">VOUS</div>
                    <p style="margin:4px 0 0">{E(selected.LastPrompt)}</p>
                  </div>
                  <div style="margin-top:12px">
                    <div class="dw-kicker">ASSISTANT</div>
                    <p style="margin:4px 0 10px;line-height:1.6">{E(selected.LastReply)}</p>
                  </div>
                  <div class="dw-inline-btns">
                    {(string.IsNullOrWhiteSpace(selected.SourceRef) ? "" : $"""<span class="pill">{E(selected.SourceRef)} ↗</span>""")}
                    <button type="button" class="btn compact" data-action="session-save-note" data-value="{E(selected.Id)}">+ Ajouter une note</button>
                    <button type="button" class="btn compact primary" data-action="studio-new-session">Continuer dans l'assistant →</button>
                  </div>
                </div>
                """);
        }
        sb.Append("</div></div></div>");
        return sb.ToString();
    }

    public static string Settings(UiPreferences prefs, int noteCount, int projectCount, string? toast = null)
    {
        var sb = new StringBuilder();
        sb.Append("""<div class="dw-page">""");
        sb.Append("""
            <header class="dw-head">
              <div>
                <h1>Paramètres</h1>
                <p>Personnalisez le thème (OpenCode Sombre ou Clair QM), la police, la densité des boutons et les préférences de l'agent.</p>
              </div>
            </header>
            """);

        if (!string.IsNullOrWhiteSpace(toast))
            sb.Append($"""<div class="dw-toast">{E(toast)}</div>""");

        sb.Append("""<div class="dw-grid-2">""");
        sb.Append("""<div class="dw-col">""");

        sb.Append($"""
            <div class="dw-sec-head"><span>Apparence</span></div>
            <div class="dw-list">
              <div class="dw-set-row">
                <div class="dw-row-main"><strong>Thème</strong><small>OpenCode Sombre (noir, marron, blanc), Clair QM (blanc, texte noir) ou Windows.</small></div>
                <div class="dw-inline-btns">
                  <button type="button" class="btn compact{(prefs.Theme == "dark" ? " primary" : "")}" data-action="pref-theme" data-value="dark">OpenCode Sombre</button>
                  <button type="button" class="btn compact{(prefs.Theme == "light" ? " primary" : "")}" data-action="pref-theme" data-value="light">Clair QM</button>
                  <button type="button" class="btn compact{(prefs.Theme == "system" ? " primary" : "")}" data-action="pref-theme" data-value="system">Système</button>
                </div>
              </div>
              <div class="dw-set-row">
                <div class="dw-row-main"><strong>Police de l'interface</strong><small>Geist par défaut, Cascadia Mono (terminal OpenCode), Inter ou police système.</small></div>
                <div class="dw-inline-btns">
                  <button type="button" class="btn compact{(prefs.Font == "geist" ? " primary" : "")}" data-action="pref-font" data-value="geist">Geist</button>
                  <button type="button" class="btn compact{(prefs.Font == "mono" ? " primary" : "")}" data-action="pref-font" data-value="mono">Cascadia Mono</button>
                  <button type="button" class="btn compact{(prefs.Font == "inter" ? " primary" : "")}" data-action="pref-font" data-value="inter">Inter</button>
                  <button type="button" class="btn compact{(prefs.Font == "system" ? " primary" : "")}" data-action="pref-font" data-value="system">Système</button>
                </div>
              </div>
              <div class="dw-set-row">
                <div class="dw-row-main"><strong>Densité</strong><small>Ajuster la taille des boutons, lignes et commandes.</small></div>
                <div class="dw-inline-btns">
                  <button type="button" class="btn compact{(prefs.Density == "compact" ? " primary" : "")}" data-action="pref-density" data-value="compact">Compacte</button>
                  <button type="button" class="btn compact{(prefs.Density == "comfortable" ? " primary" : "")}" data-action="pref-density" data-value="comfortable">Normale</button>
                </div>
              </div>
            </div>

            <div class="dw-sec-head" style="margin-top:16px"><span>Lecture</span></div>
            <div class="dw-list">
              <div class="dw-set-row">
                <div class="dw-row-main"><strong>Taille du texte</strong><small>S'applique au texte de lecture et aux notes, pas aux PDF.</small></div>
                <div class="dw-inline-btns">
                  <button type="button" class="btn compact{(prefs.ReadingScale <= 95 ? " primary" : "")}" data-action="pref-scale" data-value="90">90 %</button>
                  <button type="button" class="btn compact{(prefs.ReadingScale is > 95 and <= 105 ? " primary" : "")}" data-action="pref-scale" data-value="100">100 %</button>
                  <button type="button" class="btn compact{(prefs.ReadingScale is > 105 and <= 115 ? " primary" : "")}" data-action="pref-scale" data-value="110">110 %</button>
                  <button type="button" class="btn compact{(prefs.ReadingScale > 115 ? " primary" : "")}" data-action="pref-scale" data-value="120">120 %</button>
                </div>
              </div>
            </div>

            <div class="dw-sec-head" style="margin-top:16px"><span>Agent et données</span></div>
            <div class="dw-list">
              <div class="dw-set-row">
                <div class="dw-row-main"><strong>Propositions de notes</strong><small>Valider les notes proposées par l'agent avant leur ajout au carnet.</small></div>
                <div class="dw-inline-btns">
                  <button type="button" class="btn compact{(prefs.AgentNoteProposals == "ask" ? " primary" : "")}" data-action="pref-proposals" data-value="ask">Demander</button>
                  <button type="button" class="btn compact{(prefs.AgentNoteProposals == "auto" ? " primary" : "")}" data-action="pref-proposals" data-value="auto">Auto</button>
                </div>
              </div>
              <div class="dw-set-row">
                <div class="dw-row-main"><strong>Exporter mes notes</strong><small>{noteCount} note(s) et {projectCount} projet(s) enregistrés localement sur ce poste.</small></div>
                <button type="button" class="btn compact" data-action="note-export">Exporter .md</button>
              </div>
            </div>
            """);

        sb.Append("</div>");

        // Colonne Aperçu
        var fontName = prefs.Font switch { "mono" => "Cascadia Mono", "inter" => "Inter", "system" => "Segoe UI", _ => "Geist" };
        sb.Append($"""
            <div class="dw-col">
              <div class="dw-card">
                <div class="dw-card-title">Aperçu</div>
                <div class="dw-thumbs">
                  <button type="button" class="dw-thumb{(prefs.Theme == "dark" ? " on" : "")}" data-action="pref-theme" data-value="dark">
                    <span class="dw-thumb-box dark"><i></i></span>
                    <span>OpenCode Sombre</span>
                  </button>
                  <button type="button" class="dw-thumb{(prefs.Theme == "light" ? " on" : "")}" data-action="pref-theme" data-value="light">
                    <span class="dw-thumb-box light"><i></i></span>
                    <span>Clair QM</span>
                  </button>
                </div>
                <div class="dw-divider"></div>
                <div class="dw-kicker">{E(fontName.ToUpperInvariant())} · INTERFACE ({E(prefs.Density.ToUpperInvariant())})</div>
                <p style="margin:6px 0 12px">Retrouver la prochaine étape du projet et interroger un document sans encombrement.</p>
                <div class="dw-kicker">TYPOGRAPHIE DU DOCUMENT</div>
                <p class="axw-prose" style="margin:6px 0 0">La police de lecture reste confortable ; la mise en page et les équations du PDF ne changent pas.</p>
              </div>
            </div>
            """);

        sb.Append("</div></div>");
        return sb.ToString();
    }

    public static string SideNotes(StudyStudioSnapshot snap, string? openDocTitle, string? openDocRef)
    {
        var sb = new StringBuilder();
        sb.Append($"""
            <div class="dw-side-notes">
              <div class="dw-kicker">CARNET D'ÉTUDE</div>
              <div class="dw-card-title" style="margin-top:2px">{E(string.IsNullOrWhiteSpace(openDocTitle) ? "Notes rapides" : openDocTitle)}</div>
              <div class="dw-muted" style="margin:2px 0 10px">{snap.Notes.Count} note(s) dans vos carnets</div>
              <div class="dw-inline-btns" style="margin-bottom:10px">
                <button type="button" class="btn compact primary" data-action="side-note-ask-agent">✦ Demander à l'agent</button>
                <button type="button" class="btn compact" data-action="studio-nav" data-value="notes">Tous les carnets</button>
              </div>
              <div class="dw-card" data-form style="margin-bottom:12px">
                <input class="search-input" name="title" placeholder="Titre de la note…" />
                <textarea class="dw-textarea" name="content" rows="3" style="margin-top:6px" placeholder="Noter une idée, formule ou hypothèse…"></textarea>
                <input type="hidden" name="sourceRef" value="{E(openDocRef ?? openDocTitle ?? "Lecture en cours")}" />
                <div class="dw-editor-foot" style="margin-top:6px">
                  <span class="dw-muted">{E(openDocRef ?? "Source courante")}</span>
                  <button type="button" class="btn compact primary" data-action="side-note-add">+ Ajouter</button>
                </div>
              </div>
            """);

        foreach (var note in snap.Notes.OrderByDescending(n => n.UpdatedAt).Take(6))
        {
            sb.Append($"""
                <div class="dw-card" style="margin-bottom:8px">
                  <div class="dw-kicker">{E(note.Status.ToUpperInvariant())}{(note.CreatedByAgent ? " · AGENT" : "")}</div>
                  <strong style="display:block;margin:3px 0">{E(note.Title)}</strong>
                  <p class="dw-muted" style="margin:0 0 8px;line-height:1.5">{E(note.Content.Length > 180 ? note.Content[..180] + "…" : note.Content)}</p>
                  <div class="dw-inline-btns">
                    {(string.IsNullOrWhiteSpace(note.SourceRef) ? "" : $"""<span class="pill">↗ {E(note.SourceRef)}</span>""")}
                    <button type="button" class="btn compact" data-action="note-select" data-value="{E(note.Id)}">Éditer</button>
                  </div>
                </div>
                """);
        }
        sb.Append("</div>");
        return sb.ToString();
    }
}
