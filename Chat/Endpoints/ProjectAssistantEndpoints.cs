using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Chat.Service;
using GPOE26.ServiceDefaults.Llm;

namespace Chat.Endpoints;

public sealed record ProjectStepContextDto(int Order, string Title, string Status, string? Description = null);
public sealed record ProjectNoteContextDto(string Title, string Content, string? SourceRef = null);
public sealed record ProjectSourceContextDto(string Title, string Kind, string? Reference = null);

public sealed record ProjectAssistRequest(
    string ProjectId,
    string ProjectTitle,
    string Domain,
    string Kind,
    string Goal,
    string CurrentMilestone,
    string Prompt,
    IReadOnlyList<ProjectStepContextDto>? Steps = null,
    IReadOnlyList<ProjectNoteContextDto>? LinkedNotes = null,
    IReadOnlyList<ProjectSourceContextDto>? Sources = null,
    string? Model = null);

public sealed record ProposedPlanDto(
    string TargetStepTitle,
    string Title,
    List<string> Items,
    string? SourceNoteTitle = null,
    bool IsNewStep = false,
    string? NewStepDescription = null);

public sealed record ProposedStudyNoteDto(
    string Title,
    string Content,
    string Status,
    string? SourceRef = null);

public sealed record ProposedDeliverableDto(
    string Title,
    string Kind,
    string Content);

public sealed record ProjectAssistResponse(
    string Reply,
    ProposedPlanDto? Proposal,
    ProposedStudyNoteDto? ProposedNote,
    ProposedDeliverableDto? ProposedDeliverable,
    string? Model,
    bool UsedFallback);

public sealed record ProposeStudyNoteRequest(
    string DocumentTitle,
    string? DocumentRef = null,
    string? ContextExcerpt = null,
    string? Instruction = null,
    string? Model = null);

public sealed record ProposeStudyNoteResponse(
    ProposedStudyNoteDto Note,
    string? Model,
    bool UsedFallback);

/// <summary>
/// Endpoints dédiés à l'Atelier Projet (planification, checklists vérifiables, ébauches de documentation/livrables)
/// et à la synthèse structurée de notes d'étude par l'agent IA.
/// </summary>
public static class ProjectAssistantEndpoints
{
    public static void MapProjectAssistantEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/tutor")
            .WithTags("Studio Agent")
            .RequireAuthorization();

        group.MapPost("/projects/assist", async Task<IResult> (
            ProjectAssistRequest req,
            ClaimsPrincipal principal,
            LlmClient llm,
            AiQuota quota,
            CancellationToken ct) =>
        {
            var prompt = req.Prompt?.Trim() ?? "";
            if (prompt.Length == 0)
                return Results.BadRequest(new { message = "Saisissez une demande pour l'agent de projet." });
            if (prompt.Length > 4000)
                return Results.BadRequest(new { message = "La demande est trop longue (4 000 caractères max)." });

            var userId = TryUserId(principal);
            if (userId is not null)
            {
                var check = await quota.CheckAsync(userId.Value, AiFeatures.Tutor, ct);
                if (check.Refusal is { } refusal)
                    return Results.Json(new { message = refusal }, statusCode: StatusCodes.Status403Forbidden);
            }

            var systemPrompt = """
                Tu es l'agent d'ingénierie et d'étude de GPOE26. Tu aides l'apprenant à comprendre rapidement les notions utiles
                et à construire un produit complexe réel (article scientifique, site web, prototype robot/circuit, documentation technique).
                Tu dois répondre UNIQUEMENT avec un objet JSON valide (sans texte hors JSON) respectant exactement ce schéma :
                {
                  "reply": "Réponse concise et actionnable en français (2 à 4 phrases)",
                  "proposal": {
                    "targetStepTitle": "Étape ciblée (ex. Étape 02 ou titre d'étape)",
                    "title": "Titre court de la checklist ou de l'étape proposée",
                    "items": ["Action concrète et vérifiable 1", "Action concrète et vérifiable 2", "Action concrète et vérifiable 3"],
                    "sourceNoteTitle": "Titre de la note liée ou null",
                    "isNewStep": false,
                    "newStepDescription": "Description courte si isNewStep vaut true, sinon null"
                  },
                  "proposedNote": {
                    "title": "Titre court d'une note d'étude utile (ou null si non demandé)",
                    "content": "Synthèse Markdown structurée (points clés, formule ou test de vérification)",
                    "status": "Synthèse",
                    "sourceRef": "Référence courte ou null"
                  },
                  "proposedDeliverable": {
                    "title": "Titre du livrable Markdown si la demande porte sur la documentation, le manuscrit, le code ou le schéma (sinon null)",
                    "kind": "Documentation | Manuscrit | Code | Schéma",
                    "content": "Contenu Markdown complet et structuré du livrable"
                  }
                }
                Règles :
                - Si la demande ne porte pas sur un livrable, mets "proposedDeliverable": null.
                - Propose toujours entre 3 et 6 éléments concrets et vérifiables dans "proposal.items".
                - N'invente jamais des résultats de mesures non réalisés : écris des critères de test clairs.
                - Réponds dans la langue de la demande (français par défaut).
                """;

            var userContext = BuildProjectContextPrompt(req);
            var messages = new List<LlmMessage>
            {
                new("system", systemPrompt),
                new("user", userContext)
            };

            var info = new LlmCallInfo { Preferred = string.IsNullOrWhiteSpace(req.Model) ? null : req.Model };
            try
            {
                var raw = await llm.CompleteAsync(messages, maxTokens: 2400, temperature: 0.3, ct: ct, reasoning: false, info: info);
                var cleaned = LlmClient.StripThinking(raw) ?? raw;
                var parsed = ProjectAssistantParser.ParseProjectAssist(cleaned, req, info.Model);

                if (userId is not null)
                    await quota.RecordAsync(userId.Value, AiFeatures.Tutor, ct);

                return Results.Ok(parsed);
            }
            catch (Exception ex) when (ex is LlmNotConfiguredException or LlmUnavailableException)
            {
                return Results.Ok(ProjectAssistantParser.BuildFallbackProjectAssist(req));
            }
        }).WithSummary("Générer un plan, une checklist, une note ou une ébauche de livrable dans l'atelier projet");

        group.MapPost("/studio/propose-note", async Task<IResult> (
            ProposeStudyNoteRequest req,
            ClaimsPrincipal principal,
            LlmClient llm,
            AiQuota quota,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.DocumentTitle) && string.IsNullOrWhiteSpace(req.ContextExcerpt))
                return Results.BadRequest(new { message = "Un document ou un extrait est requis pour synthétiser une note." });

            var userId = TryUserId(principal);
            if (userId is not null)
            {
                var check = await quota.CheckAsync(userId.Value, AiFeatures.Tutor, ct);
                if (check.Refusal is { } refusal)
                    return Results.Json(new { message = refusal }, statusCode: StatusCodes.Status403Forbidden);
            }

            var systemPrompt = """
                Tu es l'assistant de prise de notes d'étude de GPOE26.
                Produis UNIQUEMENT un objet JSON valide (sans texte hors JSON) pour créer une fiche d'étude concise et mémorisable :
                {
                  "title": "Titre précis et court (<= 75 caractères)",
                  "content": "Note Markdown : 3 à 5 points essentiels, limites/hypothèses éventuelles et 1 vérification pratique courte.",
                  "status": "Synthèse",
                  "sourceRef": "Référence exacte du document si disponible"
                }
                Ne fabrique aucun chiffre absent du texte fourni. Réponds en français (ou dans la langue de la consigne).
                """;

            var sb = new StringBuilder();
            sb.AppendLine($"Document : {req.DocumentTitle?.Trim()}");
            if (!string.IsNullOrWhiteSpace(req.DocumentRef))
                sb.AppendLine($"Référence : {req.DocumentRef.Trim()}");
            if (!string.IsNullOrWhiteSpace(req.Instruction))
                sb.AppendLine($"Consigne : {req.Instruction.Trim()}");
            if (!string.IsNullOrWhiteSpace(req.ContextExcerpt))
            {
                var excerpt = req.ContextExcerpt.Trim();
                if (excerpt.Length > 8000) excerpt = excerpt[..8000] + "…";
                sb.AppendLine("\nExtrait du document / discussion :");
                sb.AppendLine(excerpt);
            }

            var info = new LlmCallInfo { Preferred = string.IsNullOrWhiteSpace(req.Model) ? null : req.Model };
            try
            {
                var raw = await llm.CompleteAsync(
                    [new("system", systemPrompt), new("user", sb.ToString())],
                    maxTokens: 1200,
                    temperature: 0.25,
                    ct: ct,
                    reasoning: false,
                    info: info);
                var cleaned = LlmClient.StripThinking(raw) ?? raw;
                var parsed = ProjectAssistantParser.ParseStudyNote(cleaned, req, info.Model);

                if (userId is not null)
                    await quota.RecordAsync(userId.Value, AiFeatures.Tutor, ct);

                return Results.Ok(parsed);
            }
            catch (Exception ex) when (ex is LlmNotConfiguredException or LlmUnavailableException)
            {
                return Results.Ok(ProjectAssistantParser.BuildFallbackStudyNote(req));
            }
        }).WithSummary("Proposer une note d'étude structurée à partir d'un document ou d'une discussion");
    }

    private static string BuildProjectContextPrompt(ProjectAssistRequest req)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Projet : {req.ProjectTitle}");
        sb.AppendLine($"Domaine : {req.Domain} · Type : {req.Kind}");
        sb.AppendLine($"Objectif : {req.Goal}");
        sb.AppendLine($"Jalon actuel : {req.CurrentMilestone}");

        if (req.Steps is { Count: > 0 })
        {
            sb.AppendLine("\nÉtapes actuelles :");
            foreach (var s in req.Steps.OrderBy(x => x.Order).Take(12))
                sb.AppendLine($"- Étape {s.Order:00} [{s.Status}] : {s.Title}{(string.IsNullOrWhiteSpace(s.Description) ? "" : $" — {s.Description}")}");
        }

        if (req.Sources is { Count: > 0 })
        {
            sb.AppendLine("\nSources liées :");
            foreach (var src in req.Sources.Take(10))
                sb.AppendLine($"- [{src.Kind}] {src.Title}{(string.IsNullOrWhiteSpace(src.Reference) ? "" : $" ({src.Reference})")}");
        }

        if (req.LinkedNotes is { Count: > 0 })
        {
            sb.AppendLine("\nNotes d'étude liées :");
            foreach (var n in req.LinkedNotes.Take(6))
            {
                var snippet = n.Content.Length > 500 ? n.Content[..500] + "…" : n.Content;
                sb.AppendLine($"- {n.Title}{(string.IsNullOrWhiteSpace(n.SourceRef) ? "" : $" [{n.SourceRef}]")} : {snippet}");
            }
        }

        sb.AppendLine($"\nDemande de l'utilisateur :\n{req.Prompt.Trim()}");
        return sb.ToString();
    }

    private static Guid? TryUserId(ClaimsPrincipal user)
    {
        var raw = user.FindFirst("sub")?.Value ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(raw, out var id) ? id : null;
    }
}

/// <summary>
/// Analyseur robuste des réponses JSON structurées de l'agent de projet et de prise de notes,
/// avec extraction de bloc JSON (même entouré de ```json) et repli hors ligne déterministe.
/// </summary>
public static class ProjectAssistantParser
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };
    private static readonly Regex JsonFenceRegex = new(@"```(?:json)?\s*(\{[\s\S]*?\})\s*```", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static ProjectAssistResponse ParseProjectAssist(string raw, ProjectAssistRequest req, string? model)
    {
        var json = ExtractJsonObject(raw);
        if (json is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var reply = ReadString(root, "reply");

                ProposedPlanDto? proposal = null;
                if (root.TryGetProperty("proposal", out var propEl) && propEl.ValueKind == JsonValueKind.Object)
                {
                    var items = ReadStringList(propEl, "items");
                    var title = ReadString(propEl, "title");
                    if (items.Count > 0 || !string.IsNullOrWhiteSpace(title))
                    {
                        proposal = new ProposedPlanDto(
                            TargetStepTitle: ReadString(propEl, "targetStepTitle") is { Length: > 0 } ts ? ts : DefaultStepLabel(req),
                            Title: string.IsNullOrWhiteSpace(title) ? "Plan d'action proposé" : title,
                            Items: items,
                            SourceNoteTitle: ReadOptionalString(propEl, "sourceNoteTitle") ?? req.LinkedNotes?.FirstOrDefault()?.Title,
                            IsNewStep: propEl.TryGetProperty("isNewStep", out var ns) && ns.ValueKind == JsonValueKind.True,
                            NewStepDescription: ReadOptionalString(propEl, "newStepDescription"));
                    }
                }

                ProposedStudyNoteDto? note = null;
                if (root.TryGetProperty("proposedNote", out var noteEl) && noteEl.ValueKind == JsonValueKind.Object)
                {
                    var title = ReadString(noteEl, "title");
                    var content = ReadString(noteEl, "content");
                    if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(content))
                    {
                        note = new ProposedStudyNoteDto(
                            Title: title,
                            Content: content,
                            Status: ReadString(noteEl, "status") is { Length: > 0 } st ? st : "Synthèse",
                            SourceRef: ReadOptionalString(noteEl, "sourceRef") ?? $"Projet · {req.ProjectTitle}");
                    }
                }

                ProposedDeliverableDto? deliverable = null;
                if (root.TryGetProperty("proposedDeliverable", out var delEl) && delEl.ValueKind == JsonValueKind.Object)
                {
                    var title = ReadString(delEl, "title");
                    var content = ReadString(delEl, "content");
                    if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(content))
                    {
                        deliverable = new ProposedDeliverableDto(
                            Title: title,
                            Kind: ReadString(delEl, "kind") is { Length: > 0 } k ? k : "Documentation",
                            Content: content);
                    }
                }

                if (!string.IsNullOrWhiteSpace(reply) || proposal is not null || deliverable is not null || note is not null)
                {
                    return new ProjectAssistResponse(
                        Reply: string.IsNullOrWhiteSpace(reply) ? "Voici une proposition structurée pour faire avancer le projet." : reply,
                        Proposal: proposal,
                        ProposedNote: note,
                        ProposedDeliverable: deliverable,
                        Model: model,
                        UsedFallback: false);
                }
            }
            catch (JsonException) { }
        }

        // Si le modèle a répondu en Markdown libre plutôt qu'en JSON, on transforme proprement ses puces en checklist
        var bullets = ExtractBulletLines(raw);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var fallbackItems = bullets.Count > 0 ? bullets : ["Appliquer les recommandations de l'agent", "Consigner les résultats dans le journal du projet"];
            return new ProjectAssistResponse(
                Reply: raw.Trim(),
                Proposal: new ProposedPlanDto(DefaultStepLabel(req), "Actions proposées", fallbackItems, req.LinkedNotes?.FirstOrDefault()?.Title),
                ProposedNote: null,
                ProposedDeliverable: null,
                Model: model,
                UsedFallback: false);
        }

        return BuildFallbackProjectAssist(req);
    }

    public static ProposeStudyNoteResponse ParseStudyNote(string raw, ProposeStudyNoteRequest req, string? model)
    {
        var json = ExtractJsonObject(raw);
        if (json is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var title = ReadString(root, "title");
                var content = ReadString(root, "content");
                if (!string.IsNullOrWhiteSpace(content))
                {
                    return new ProposeStudyNoteResponse(
                        new ProposedStudyNoteDto(
                            Title: string.IsNullOrWhiteSpace(title) ? $"Synthèse — {req.DocumentTitle}" : title,
                            Content: content,
                            Status: ReadString(root, "status") is { Length: > 0 } st ? st : "Synthèse",
                            SourceRef: ReadOptionalString(root, "sourceRef") ?? req.DocumentRef),
                        Model: model,
                        UsedFallback: false);
                }
            }
            catch (JsonException) { }
        }

        if (!string.IsNullOrWhiteSpace(raw))
        {
            return new ProposeStudyNoteResponse(
                new ProposedStudyNoteDto(
                    Title: $"Synthèse — {req.DocumentTitle}",
                    Content: raw.Trim(),
                    Status: "Synthèse",
                    SourceRef: req.DocumentRef),
                Model: model,
                UsedFallback: false);
        }

        return BuildFallbackStudyNote(req);
    }

    public static ProjectAssistResponse BuildFallbackProjectAssist(ProjectAssistRequest req)
    {
        var prompt = req.Prompt ?? "";
        var stepLabel = DefaultStepLabel(req);
        var linkedNote = req.LinkedNotes?.FirstOrDefault()?.Title;
        var wantsDoc = prompt.Contains("documentation", StringComparison.OrdinalIgnoreCase)
            || prompt.Contains("livrable", StringComparison.OrdinalIgnoreCase)
            || prompt.Contains("manuscrit", StringComparison.OrdinalIgnoreCase)
            || prompt.Contains("schéma", StringComparison.OrdinalIgnoreCase);

        if (wantsDoc)
        {
            var docContent = $"""
                # {req.ProjectTitle} — Documentation technique

                ## 1. Objectif et périmètre
                {req.Goal}

                ## 2. Architecture / composants ({req.Kind})
                - Lister les modules, bibliothèques ou composants matériels retenus.
                - Préciser les interfaces et contraintes d'entrée/sortie.

                ## 3. Protocole de vérification
                - Définir 2 à 3 tests reproductibles mesurables pour le jalon « {req.CurrentMilestone} ».
                - Consigner les résultats et écarts dans le journal d'essais.

                ## 4. Limites connues et prochaines itérations
                - Identifier les hypothèses critiques à valider avant la version finale.
                """;

            return new ProjectAssistResponse(
                Reply: "Le modèle distant n'est pas joignable pour l'instant : voici une structure de documentation prête à enrichir et à ajouter directement dans vos livrables.",
                Proposal: new ProposedPlanDto(
                    stepLabel,
                    "Structure de documentation recommandée",
                    [
                        "Compléter les objectifs, hypothèses et références liées",
                        "Détailler les composants, schémas et paramètres clés",
                        "Documenter un protocole reproductible avec résultats mesurés",
                        "Lister les limites et décisions d'architecture"
                    ],
                    linkedNote),
                ProposedNote: null,
                ProposedDeliverable: new ProposedDeliverableDto($"Documentation — {req.ProjectTitle}", "Documentation", docContent),
                Model: null,
                UsedFallback: true);
        }

        var wantsPrereq = prompt.Contains("prérequis", StringComparison.OrdinalIgnoreCase)
            || prompt.Contains("apprendre", StringComparison.OrdinalIgnoreCase);

        var items = wantsPrereq
            ? new List<string>
            {
                $"Revoir les notions fondamentales clés en {req.Domain}",
                $"Vérifier les hypothèses de la source « {req.Sources?.FirstOrDefault()?.Title ?? req.ProjectTitle} »",
                "Rédiger une note d'étude de 5 lignes + 1 test pratique avant de passer à la construction"
            }
            : new List<string>
            {
                "Fixer les conditions de référence et critères mesurables avant le premier essai",
                $"Réaliser un test minimal ciblant « {req.CurrentMilestone} »",
                "Consigner les mesures, erreurs et ajustements dans le journal du projet"
            };

        return new ProjectAssistResponse(
            Reply: "Le modèle distant n'est pas joignable pour l'instant : voici une proposition locale actionnable que vous pouvez déjà intégrer au plan.",
            Proposal: new ProposedPlanDto(
                stepLabel,
                wantsPrereq ? "Prérequis à maîtriser rapidement" : $"Checklist — {req.CurrentMilestone}",
                items,
                linkedNote),
            ProposedNote: null,
            ProposedDeliverable: null,
            Model: null,
            UsedFallback: true);
    }

    public static ProposeStudyNoteResponse BuildFallbackStudyNote(ProposeStudyNoteRequest req)
    {
        var excerpt = string.IsNullOrWhiteSpace(req.ContextExcerpt)
            ? "Résumez ici l'idée centrale, les hypothèses et la méthode observée."
            : req.ContextExcerpt.Trim();
        if (excerpt.Length > 450) excerpt = excerpt[..450] + "…";

        var content = $"""
            - **Idée centrale** : {excerpt}
            - **Hypothèses & limites** : à vérifier sur un cas concret hors exemple du document.
            - **Vérification pratique** : réexpliquer le mécanisme en 3 lignes ou l'appliquer dans un projet lié.
            """;

        return new ProposeStudyNoteResponse(
            new ProposedStudyNoteDto(
                Title: $"Synthèse — {(string.IsNullOrWhiteSpace(req.DocumentTitle) ? "Lecture en cours" : req.DocumentTitle.Trim())}",
                Content: content,
                Status: "Synthèse",
                SourceRef: req.DocumentRef),
            Model: null,
            UsedFallback: true);
    }

    private static string DefaultStepLabel(ProjectAssistRequest req)
    {
        var next = req.Steps?.OrderBy(s => s.Order)
            .FirstOrDefault(s => string.Equals(s.Status, "En cours", StringComparison.OrdinalIgnoreCase))
            ?? req.Steps?.OrderBy(s => s.Order)
                .FirstOrDefault(s => !string.Equals(s.Status, "Terminé", StringComparison.OrdinalIgnoreCase));
        return next is not null ? $"Étape {next.Order:00}" : "Plan";
    }

    public static string? ExtractJsonObject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var fence = JsonFenceRegex.Match(raw);
        if (fence.Success) return fence.Groups[1].Value.Trim();

        var start = raw.IndexOf('{');
        var end = raw.LastIndexOf('}');
        if (start >= 0 && end > start)
            return raw[start..(end + 1)].Trim();
        return null;
    }

    private static List<string> ExtractBulletLines(string raw)
    {
        var result = new List<string>();
        foreach (var line in raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("- ") || trimmed.StartsWith("* ") || trimmed.StartsWith("• "))
            {
                var item = trimmed[2..].Trim();
                if (item.Length > 4) result.Add(item);
            }
            if (result.Count >= 6) break;
        }
        return result;
    }

    private static string ReadString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() ?? "" : "";

    private static string? ReadOptionalString(JsonElement el, string prop)
    {
        var s = ReadString(el, prop);
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static List<string> ReadStringList(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];
        return arr.EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.String)
            .Select(x => x.GetString()?.Trim() ?? "")
            .Where(s => s.Length > 0)
            .Take(8)
            .ToList();
    }
}
