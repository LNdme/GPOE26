using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GPOE26.UI.Services;

namespace GPOE26.UI.Models;

/// <summary>Résumé d'un document personnel importé sur le serveur (/api/studio/documents).</summary>
public sealed record StudyDocumentSummary(
    Guid Id,
    string Title,
    string FileName,
    string Kind,
    string Collection,
    string MimeType,
    long SizeBytes,
    int PageCount,
    string Excerpt,
    string? LinkedProjectId,
    DateTime CreatedAt);

/// <summary>Détail complet d'un document personnel importé, incluant son texte extrait paginé [p. N].</summary>
public sealed record StudyDocumentDetail(
    Guid Id,
    string Title,
    string FileName,
    string Kind,
    string Collection,
    string MimeType,
    long SizeBytes,
    int PageCount,
    string ExtractedText,
    string? LinkedProjectId,
    DateTime CreatedAt);

/// <summary>
/// Modèles de démarrage et exportateurs multi-formats (Markdown, LaTeX .tex, HTML autonome, dossier projet complet)
/// pour les livrables de projets complexes (articles scientifiques, sites web, prototypes robot/circuit, documentation).
/// </summary>
public static partial class DeliverableExporter
{
    public static ProjectDeliverable CreateTemplate(StudyProject project, string kind)
    {
        var cleanKind = string.IsNullOrWhiteSpace(kind) ? "Documentation" : kind.Trim();
        var refsBlock = project.Sources.Count == 0
            ? "- Ajouter vos articles, livres ou datasheets dans l'onglet Sources."
            : string.Join("\n", project.Sources.Select((s, i) => $"{i + 1}. **{s.Title}** ({s.Kind}{(string.IsNullOrWhiteSpace(s.Reference) ? "" : $" · {s.Reference}")})"));

        var (title, body) = cleanKind.ToLowerInvariant() switch
        {
            "manuscrit" => (
                $"Manuscrit — {project.Title}",
                $$$"""
                # {{{project.Title}}}

                ## Résumé
                {{{project.Goal}}}

                ## 1. Introduction et problématique
                - Contexte scientifique ({{{project.Domain}}}) et question centrale.
                - Limites des approches existantes identifiées dans les lectures.

                ## 2. Méthode et formulation
                Décrivez le modèle, les hypothèses et les équations principales :

                $$
                \mathcal{L}(\theta) = \mathcal{L}_{\text{mesure}}(\theta) + \lambda \, \mathcal{R}(\theta)
                $$

                ## 3. Protocole expérimental et résultats
                - Jeu de données / banc d'essai : jalon « {{{project.CurrentMilestone}}} ».
                - Métriques d'évaluation, ablations et comparaison aux références.

                ## 4. Limites et perspectives
                - Hypothèses pouvant céder hors conditions nominales.

                ## Références
                {{{refsBlock}}}
                """),

            "code" => (
                $"Spécification & Code — {project.Title}",
                $"""
                # Architecture technique — {project.Title}

                ## 1. Objectif fonctionnel
                {project.Goal}

                ## 2. Structure des modules / endpoints
                - **Interface / Front-end** : écrans principaux et flux utilisateur.
                - **Logique / API / Firmware** : contrats de données, validation et gestion d'erreurs.
                - **Persistance** : stockage local / base de données et sauvegarde.

                ## 3. Extrait de référence
                ```python
                # Prototype minimal vérifiable — {project.Title}
                def verify_milestone(measured: float, target: float, tolerance: float = 0.05) -> bool:
                    return abs(measured - target) <= tolerance
                ```

                ## 4. Plan de tests et déploiement
                - Tests unitaires des règles critiques.
                - Vérification bout-en-bout avant livraison.

                ## Sources liées
                {refsBlock}
                """),

            "schéma" or "schema" => (
                $"Schéma & Simulation — {project.Title}",
                $$"""
                # Schéma système & validation — {{project.Title}}

                ## 1. Synoptique fonctionnel
                ```text
                [Capteurs / Entrées] ──▶ [Traitement / Contrôle] ──▶ [Actionneurs / Sorties]
                                                 │
                                                 ▼
                                       [Journal & Télémétrie]
                ```

                ## 2. Nomenclature (BOM) & contraintes
                | Élément | Référence / Valeur | Rôle | Contrainte clé |
                | --- | --- | --- | --- |
                | Alimentation | 5 V / 3.3 V | Rail logique & capteurs | Ondulation < 50 mV |
                | Contrôleur | MCU / SoC | Acquisition & commande | Fréquence d'échantillonnage stable |
                | Capteur principal | À préciser | Mesure physique | Calibration préalable |

                ## 3. Vérification de circuit / modèle (simulation interactive GPOE26)
                ```simulation
                {"type":"dc-circuit","topology":"series","branches":2,"title":"Vérification pont diviseur 5 V","voltage":5,"R1":220,"R2":330,"caption":"Ajustez la tension U et les résistances R1 / R2 pour vérifier le courant I et les chutes de tension."}
                ```

                ## Sources techniques
                {{refsBlock}}
                """),

            _ => (
                $"Documentation — {project.Title}",
                $"""
                # Documentation technique — {project.Title}

                ## 1. Cahier des charges
                - **Domaine** : {project.Domain} ({project.Kind})
                - **Objectif** : {project.Goal}
                - **Jalon actif** : {project.CurrentMilestone}

                ## 2. Architecture et composants
                - Décrire l'organisation matérielle ou logicielle, les interfaces et les choix retenus.

                ## 3. Procédure de construction et tests
                1. Préparer l'environnement et vérifier les prérequis.
                2. Exécuter un essai minimal reproductible et consigner les mesures.
                3. Valider les critères d'acceptation étape par étape.

                ## 4. Sources et notes de référence
                {refsBlock}
                """)
        };

        return new ProjectDeliverable(
            $"del-{Guid.NewGuid():N}"[..10],
            title,
            cleanKind,
            "Brouillon",
            body.Trim(),
            DateTime.UtcNow);
    }

    public static string ToMarkdown(StudyProject project, ProjectDeliverable deliverable)
    {
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine($"title: \"{EscapeYaml(deliverable.Title)}\"");
        sb.AppendLine($"project: \"{EscapeYaml(project.Title)}\"");
        sb.AppendLine($"domain: \"{EscapeYaml(project.Domain)}\"");
        sb.AppendLine($"kind: \"{EscapeYaml(deliverable.Kind)}\"");
        sb.AppendLine($"status: \"{EscapeYaml(deliverable.Status)}\"");
        sb.AppendLine($"updated: \"{deliverable.UpdatedAt:yyyy-MM-dd}\"");
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine(deliverable.Content.Trim());
        sb.AppendLine();
        return sb.ToString();
    }

    /// <summary>Convertit un livrable Markdown + LaTeX math en document LaTeX (.tex) compilable.</summary>
    public static string ToLatex(StudyProject project, ProjectDeliverable deliverable)
    {
        var sb = new StringBuilder();
        sb.AppendLine(@"\documentclass[11pt,a4paper]{article}");
        sb.AppendLine(@"\usepackage[utf8]{inputenc}");
        sb.AppendLine(@"\usepackage[T1]{fontenc}");
        sb.AppendLine(@"\usepackage[french]{babel}");
        sb.AppendLine(@"\usepackage{amsmath,amssymb,hyperref,geometry}");
        sb.AppendLine(@"\geometry{margin=2.4cm}");
        sb.AppendLine();
        sb.AppendLine($@"\title{{{EscapeLatexText(deliverable.Title)}}}");
        sb.AppendLine($@"\author{{{EscapeLatexText(project.Title)} — {EscapeLatexText(project.Domain)}}}");
        sb.AppendLine($@"\date{{{deliverable.UpdatedAt:dd/MM/yyyy}}}");
        sb.AppendLine();
        sb.AppendLine(@"\begin{document}");
        sb.AppendLine(@"\maketitle");
        sb.AppendLine();

        var lines = deliverable.Content.Replace("\r\n", "\n").Split('\n');
        var inCode = false;
        var inList = false;
        var inDisplayMath = false;

        foreach (var raw in lines)
        {
            var trimmed = raw.Trim();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (inList) { sb.AppendLine(@"\end{itemize}"); inList = false; }
                sb.AppendLine(inCode ? @"\end{verbatim}" : @"\begin{verbatim}");
                inCode = !inCode;
                continue;
            }
            if (inCode)
            {
                sb.AppendLine(raw);
                continue;
            }
            if (trimmed == "$$")
            {
                if (inList) { sb.AppendLine(@"\end{itemize}"); inList = false; }
                sb.AppendLine(inDisplayMath ? @"\]" : @"\[");
                inDisplayMath = !inDisplayMath;
                continue;
            }
            if (inDisplayMath)
            {
                sb.AppendLine(raw);
                continue;
            }

            if (trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                if (inList) { sb.AppendLine(@"\end{itemize}"); inList = false; }
                sb.AppendLine($@"\subsubsection{{{FormatLatexInline(trimmed[4..])}}}");
            }
            else if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                if (inList) { sb.AppendLine(@"\end{itemize}"); inList = false; }
                sb.AppendLine($@"\section{{{FormatLatexInline(trimmed[3..])}}}");
            }
            else if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                if (inList) { sb.AppendLine(@"\end{itemize}"); inList = false; }
                sb.AppendLine($@"\section*{{{FormatLatexInline(trimmed[2..])}}}");
            }
            else if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                if (!inList) { sb.AppendLine(@"\begin{itemize}"); inList = true; }
                sb.AppendLine($@"  \item {FormatLatexInline(trimmed[2..])}");
            }
            else if (trimmed.Length == 0)
            {
                if (inList) { sb.AppendLine(@"\end{itemize}"); inList = false; }
                sb.AppendLine();
            }
            else
            {
                if (inList) { sb.AppendLine(@"\end{itemize}"); inList = false; }
                sb.AppendLine(FormatLatexInline(trimmed));
            }
        }

        if (inList) sb.AppendLine(@"\end{itemize}");
        if (inCode) sb.AppendLine(@"\end{verbatim}");
        if (inDisplayMath) sb.AppendLine(@"\]");

        if (project.Sources.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(@"\begin{thebibliography}{9}");
            for (var i = 0; i < project.Sources.Count; i++)
            {
                var s = project.Sources[i];
                var refPart = string.IsNullOrWhiteSpace(s.Reference) ? "" : $", {EscapeLatexText(s.Reference)}";
                sb.AppendLine($@"\bibitem{{src{i + 1}}} {EscapeLatexText(s.Title)} ({EscapeLatexText(s.Kind)}{refPart}).");
            }
            sb.AppendLine(@"\end{thebibliography}");
        }

        sb.AppendLine(@"\end{document}");
        return sb.ToString();
    }

    private static readonly Regex HtmlSimulationBlockRegex = new(
        @"<pre><code class=""language-simulation"">(.*?)</code></pre>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Exporte un livrable en page HTML autonome prête à partager ou imprimer en PDF.</summary>
    public static string ToStandaloneHtml(StudyProject project, ProjectDeliverable deliverable)
    {
        static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
        var renderedBody = FormatSimulationsForStandaloneHtml(MarkdownRenderer.Render(deliverable.Content).Html);
        var sourcesHtml = new StringBuilder();
        if (project.Sources.Count > 0)
        {
            sourcesHtml.Append("<section class=\"sources\"><h2>Sources liées au projet</h2><ul>");
            foreach (var s in project.Sources)
                sourcesHtml.Append($"<li><strong>{E(s.Title)}</strong> — {E(s.Kind)}{(string.IsNullOrWhiteSpace(s.Reference) ? "" : $" ({E(s.Reference)})")}</li>");
            sourcesHtml.Append("</ul></section>");
        }

        return $$"""
            <!DOCTYPE html>
            <html lang="fr">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1.0" />
              <title>{{E(deliverable.Title)}} — {{E(project.Title)}}</title>
              <style>
                :root { color-scheme: light; }
                body { font-family: system-ui, -apple-system, "Segoe UI", sans-serif; color: #141413; background: #ffffff; margin: 0; padding: 40px 24px 72px; line-height: 1.65; }
                main { max-width: 780px; margin: 0 auto; }
                .meta { font-size: 13px; color: #595957; border-bottom: 1px solid #e6e5e2; padding-bottom: 14px; margin-bottom: 24px; }
                .badge { display: inline-block; padding: 2px 8px; border-radius: 4px; background: #eef3fd; color: #0e2350; font-weight: 600; font-size: 12px; margin-right: 6px; }
                h1, h2, h3 { color: #0e2350; line-height: 1.28; }
                pre { background: #f6f5f1; border: 1px solid #e6e5e2; border-radius: 8px; padding: 12px 14px; overflow-x: auto; font-size: 13px; }
                code { font-family: ui-monospace, SFMono-Regular, Consolas, monospace; font-size: 0.9em; }
                table { border-collapse: collapse; width: 100%; margin: 16px 0; }
                th, td { border: 1px solid #d9dce4; padding: 7px 10px; text-align: left; }
                th { background: #f6f5f1; }
                .sim-card { border: 1px solid #c9cfdd; border-radius: 10px; background: #f8faff; padding: 14px 16px; margin: 16px 0; }
                .sim-head { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; margin-bottom: 8px; }
                .sim-params { display: flex; flex-wrap: wrap; gap: 6px; margin: 8px 0; }
                .sim-param { display: inline-block; padding: 2px 8px; border-radius: 999px; background: #ffffff; border: 1px solid #d9dce4; font-family: ui-monospace, Consolas, monospace; font-size: 12px; color: #0e2350; }
                .sim-caption { margin: 6px 0 0; font-size: 13px; color: #4a5068; }
                .sources { margin-top: 32px; padding-top: 16px; border-top: 1px solid #e6e5e2; font-size: 14px; }
                @media print { body { padding: 0; } }
              </style>
            </head>
            <body>
              <main>
                <header class="meta">
                  <span class="badge">{{E(deliverable.Kind.ToUpperInvariant())}}</span>
                  <span class="badge">{{E(deliverable.Status)}}</span>
                  <span>{{E(project.Title)}} · {{E(project.Domain)}} · Mis à jour le {{deliverable.UpdatedAt:dd/MM/yyyy}}</span>
                </header>
                <article>{{renderedBody}}</article>
                {{sourcesHtml}}
              </main>
            </body>
            </html>
            """;
    }

    private static string FormatSimulationsForStandaloneHtml(string html)
    {
        static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
        return HtmlSimulationBlockRegex.Replace(html, match =>
        {
            var rawJson = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
            try
            {
                using var doc = JsonDocument.Parse(rawJson);
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? "simulation" : "simulation";
                var title = root.TryGetProperty("title", out var tiEl) && tiEl.ValueKind == JsonValueKind.String ? tiEl.GetString() ?? "Simulation GPOE26" : "Simulation GPOE26";
                var caption = root.TryGetProperty("caption", out var cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString() : null;
                var typeLabel = SimulationCatalog.Types.FirstOrDefault(x => string.Equals(x.Id, type, StringComparison.OrdinalIgnoreCase))?.Name ?? type;

                var paramsSb = new StringBuilder();
                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.Name is "type" or "title" or "caption" or "predict" or "check") continue;
                    if (prop.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                        paramsSb.Append($"<span class=\"sim-param\">{E(prop.Name)} = {E(prop.Value.ToString())}</span>");
                }

                var captionHtml = string.IsNullOrWhiteSpace(caption) ? "" : $"<p class=\"sim-caption\">{E(caption)}</p>";
                return $"<figure class=\"sim-card\"><div class=\"sim-head\"><span class=\"badge\">SIMULATION · {E(typeLabel.ToUpperInvariant())}</span><strong>{E(title)}</strong></div><div class=\"sim-params\">{paramsSb}</div>{captionHtml}</figure>";
            }
            catch (JsonException)
            {
                return match.Value;
            }
        });
    }

    /// <summary>Exporte l'intégralité du dossier projet (plan, checklists, sources, notes liées, journal et livrables).</summary>
    public static string ExportProjectBundleMarkdown(StudyProject project, IReadOnlyList<StudyNote> linkedNotes)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Dossier projet — {project.Title}");
        sb.AppendLine();
        sb.AppendLine($"- **Domaine** : {project.Domain} ({project.Kind})");
        sb.AppendLine($"- **Statut** : {project.Status} · {project.CompletedSteps}/{project.TotalSteps} étapes terminées ({project.ProgressPercent} %)");
        sb.AppendLine($"- **Objectif** : {project.Goal}");
        sb.AppendLine($"- **Jalon actuel** : {project.CurrentMilestone}");
        sb.AppendLine();

        sb.AppendLine("## Plan de travail");
        foreach (var step in project.Steps.OrderBy(s => s.Order))
        {
            sb.AppendLine($"### {step.Order:00}. {step.Title} ({step.Status})");
            if (!string.IsNullOrWhiteSpace(step.Description)) sb.AppendLine(step.Description);
            foreach (var c in step.Checklist)
                sb.AppendLine($"- [{(c.Done ? "x" : " ")}] {c.Label}");
            sb.AppendLine();
        }

        if (project.Sources.Count > 0)
        {
            sb.AppendLine("## Sources liées");
            foreach (var src in project.Sources)
                sb.AppendLine($"- **{src.Title}** ({src.Kind}{(string.IsNullOrWhiteSpace(src.Reference) ? "" : $" · {src.Reference}")})");
            sb.AppendLine();
        }

        if (linkedNotes.Count > 0)
        {
            sb.AppendLine("## Notes d'étude reliées");
            foreach (var n in linkedNotes.OrderByDescending(x => x.UpdatedAt))
            {
                sb.AppendLine($"### {n.Title}");
                if (!string.IsNullOrWhiteSpace(n.SourceRef)) sb.AppendLine($"_Source : {n.SourceRef}_");
                sb.AppendLine(n.Content.Trim());
                sb.AppendLine();
            }
        }

        if (project.Journal.Count > 0)
        {
            sb.AppendLine("## Journal d'essais et décisions");
            foreach (var j in project.Journal.OrderByDescending(x => x.CreatedAt))
            {
                sb.AppendLine($"### {j.Title} ({j.Author} · {j.CreatedAt:dd/MM/yyyy HH:mm})");
                sb.AppendLine(j.Content.Trim());
                sb.AppendLine();
            }
        }

        if (project.Deliverables.Count > 0)
        {
            sb.AppendLine("## Livrables");
            foreach (var d in project.Deliverables.OrderByDescending(x => x.UpdatedAt))
            {
                sb.AppendLine($"### {d.Title} [{d.Kind} · {d.Status}]");
                sb.AppendLine(d.Content.Trim());
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    public static string Slugify(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "livrable";
        var normalized = value.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        var prevDash = false;
        foreach (var ch in normalized)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(ch);
                prevDash = false;
            }
            else if ((ch is ' ' or '-' or '_' or '/') && !prevDash && sb.Length > 0)
            {
                sb.Append('-');
                prevDash = true;
            }
        }
        var slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? "livrable" : slug.Length <= 48 ? slug : slug[..48].TrimEnd('-');
    }

    private static string EscapeYaml(string value) =>
        (value ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ");

    private static string FormatLatexInline(string text)
    {
        // Conserve les segments mathématiques $...$ tels quels et échappe le texte hors formules
        var parts = text.Split('$');
        var sb = new StringBuilder();
        for (var i = 0; i < parts.Length; i++)
        {
            if (i % 2 == 1 && i < parts.Length - 1)
            {
                sb.Append('$').Append(parts[i]).Append('$');
            }
            else
            {
                var chunk = EscapeLatexText(parts[i]);
                chunk = BoldRegex().Replace(chunk, @"\textbf{$1}");
                sb.Append(chunk);
            }
        }
        return sb.ToString();
    }

    private static string EscapeLatexText(string text) =>
        (text ?? "")
            .Replace(@"\", @"\textbackslash{}")
            .Replace("{", @"\{")
            .Replace("}", @"\}")
            .Replace("#", @"\#")
            .Replace("%", @"\%")
            .Replace("&", @"\&")
            .Replace("_", @"\_")
            .Replace("^", @"\^{}")
            .Replace("~", @"\~{}");

    [GeneratedRegex(@"\*\*(.+?)\*\*")]
    private static partial Regex BoldRegex();
}
