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

public sealed record AskStudyDocumentTurnDto(string Role, string Content);

public sealed record AskStudyDocumentRequest(
    string DocumentTitle,
    string? FileName = null,
    string? Collection = null,
    int PageCount = 1,
    string? ExtractedText = null,
    string Question = "",
    int? ActivePage = null,
    string? QuotedExcerpt = null,
    string? LinkedProjectTitle = null,
    IReadOnlyList<AskStudyDocumentTurnDto>? History = null,
    string? Model = null);

public sealed record AskStudyDocumentResponse(
    string Reply,
    List<int> CitedPages,
    ProposedStudyNoteDto? ProposedNote,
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

        group.MapPost("/studio/ask-document", async Task<IResult> (
            AskStudyDocumentRequest req,
            ClaimsPrincipal principal,
            LlmClient llm,
            AiQuota quota,
            CancellationToken ct) =>
        {
            var question = req.Question?.Trim() ?? "";
            if (question.Length == 0)
                return Results.BadRequest(new { message = "Saisissez une question sur le document." });
            if (question.Length > 4000)
                return Results.BadRequest(new { message = "La question est trop longue (4 000 caractères max)." });

            var userId = TryUserId(principal);
            if (userId is not null)
            {
                var check = await quota.CheckAsync(userId.Value, AiFeatures.Tutor, ct);
                if (check.Refusal is { } refusal)
                    return Results.Json(new { message = refusal }, statusCode: StatusCodes.Status403Forbidden);
            }

            var systemPrompt = """
                Tu es l'agent de lecture et d'étude de GPOE26. Tu réponds aux questions de l'apprenant en t'appuyant
                strictement sur le texte extrait du document (balisé par [p. 1], [p. 2], etc.).
                Réponds UNIQUEMENT avec un objet JSON valide (sans texte hors JSON) respectant exactement ce schéma :
                {
                  "reply": "Réponse claire en Markdown français citant les pages exactes avec [p. N] (ex. [p. 2]).",
                  "citedPages": [1, 2],
                  "proposedNote": {
                    "title": "Titre court d'une fiche d'étude réutilisable (<= 75 caractères)",
                    "content": "Synthèse Markdown concise (points clés, valeurs/formules exactes et 1 vérification pratique).",
                    "status": "Synthèse",
                    "sourceRef": "Nom du fichier · p. N"
                  }
                }
                Règles :
                - Cite uniquement des pages présentes dans le texte fourni.
                - N'invente jamais une valeur ou une formule absente du document ; si l'information manque, indique-le clairement.
                - Réponds dans la langue de la question (français par défaut).
                """;

            var sb = new StringBuilder();
            sb.AppendLine($"Document : {req.DocumentTitle?.Trim()}");
            if (!string.IsNullOrWhiteSpace(req.FileName))
                sb.AppendLine($"Fichier : {req.FileName.Trim()} ({Math.Max(1, req.PageCount)} pages)");
            if (!string.IsNullOrWhiteSpace(req.Collection))
                sb.AppendLine($"Collection : {req.Collection.Trim()}");
            if (!string.IsNullOrWhiteSpace(req.LinkedProjectTitle))
                sb.AppendLine($"Projet lié : {req.LinkedProjectTitle.Trim()}");
            if (req.ActivePage is > 0)
                sb.AppendLine($"Page actuellement lue : [p. {req.ActivePage}]");
            if (!string.IsNullOrWhiteSpace(req.QuotedExcerpt))
                sb.AppendLine($"Passage cité par l'utilisateur : « {req.QuotedExcerpt.Trim()} »");

            var text = req.ExtractedText?.Trim() ?? "";
            if (text.Length > 14000)
                text = ProjectAssistantParser.SelectRelevantWindow(text, question, req.ActivePage, 14000);
            sb.AppendLine("\nContenu extrait du document :");
            sb.AppendLine(string.IsNullOrWhiteSpace(text) ? "(Aucun texte extractible)" : text);

            var messages = new List<LlmMessage> { new("system", systemPrompt) };
            if (req.History is { Count: > 0 })
            {
                foreach (var turn in req.History.TakeLast(6))
                {
                    var role = string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? "assistant" : "user";
                    if (!string.IsNullOrWhiteSpace(turn.Content))
                        messages.Add(new(role, turn.Content.Trim()));
                }
            }
            messages.Add(new("user", $"{sb}\nQuestion de l'apprenant : {question}"));

            var info = new LlmCallInfo { Preferred = string.IsNullOrWhiteSpace(req.Model) ? null : req.Model };
            try
            {
                var raw = await llm.CompleteAsync(messages, maxTokens: 1600, temperature: 0.25, ct: ct, reasoning: false, info: info);
                var cleaned = LlmClient.StripThinking(raw) ?? raw;
                var parsed = ProjectAssistantParser.ParseDocumentAnswer(cleaned, req, info.Model);

                if (userId is not null)
                    await quota.RecordAsync(userId.Value, AiFeatures.Tutor, ct);

                return Results.Ok(parsed);
            }
            catch (Exception ex) when (ex is LlmNotConfiguredException or LlmUnavailableException)
            {
                return Results.Ok(ProjectAssistantParser.BuildFallbackDocumentAnswer(req));
            }
        }).WithSummary("Questionner un document personnel paginé [p. N] avec citations cliquables et proposition de note");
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

    private static readonly Regex PageHeaderRegex =
        new(@"(?:^|\n)\s*\[p\.\s*(\d+)\]\s*(?:\r?\n|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex PageCiteRegex =
        new(@"\[p\.?\s*(\d+)\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex QueryTokenRegex =
        new(@"[\p{L}\p{N}]{2,}", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> DocStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "le", "la", "les", "un", "une", "des", "du", "de", "et", "ou", "en", "au", "aux", "ce", "cette", "ces",
        "dans", "sur", "avec", "sans", "pour", "par", "pas", "plus", "est", "sont", "que", "qui", "quoi",
        "comment", "pourquoi", "quel", "quelle", "quels", "quelles", "explique", "expliquer", "resume", "résume",
        "page", "document", "the", "and", "for", "with", "what", "how", "why"
    };

    public static AskStudyDocumentResponse ParseDocumentAnswer(string? raw, AskStudyDocumentRequest req, string? model)
    {
        var maxPage = Math.Max(1, req.PageCount);
        var json = ExtractJsonObject(raw);
        if (json is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var reply = ReadString(root, "reply");
                if (!string.IsNullOrWhiteSpace(reply))
                {
                    var cited = new SortedSet<int>();
                    if (root.TryGetProperty("citedPages", out var cp) && cp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in cp.EnumerateArray())
                        {
                            if (el.TryGetInt32(out var p) && p >= 1 && p <= maxPage)
                                cited.Add(p);
                        }
                    }
                    foreach (Match m in PageCiteRegex.Matches(reply))
                    {
                        if (int.TryParse(m.Groups[1].Value, out var p) && p >= 1 && p <= maxPage)
                            cited.Add(p);
                    }

                    ProposedStudyNoteDto? note = null;
                    if (root.TryGetProperty("proposedNote", out var nEl) && nEl.ValueKind == JsonValueKind.Object)
                    {
                        var nTitle = ReadString(nEl, "title");
                        var nContent = ReadString(nEl, "content");
                        if (!string.IsNullOrWhiteSpace(nTitle) && !string.IsNullOrWhiteSpace(nContent))
                        {
                            var nStatus = ReadOptionalString(nEl, "status") ?? "Synthèse";
                            var nRef = ReadOptionalString(nEl, "sourceRef") ?? BuildDocRef(req, [.. cited]);
                            note = new ProposedStudyNoteDto(nTitle, nContent, nStatus, nRef);
                        }
                    }

                    return new AskStudyDocumentResponse(reply, [.. cited], note, model, UsedFallback: false);
                }
            }
            catch (JsonException) { }
        }

        if (!string.IsNullOrWhiteSpace(raw))
        {
            var trimmed = raw.Trim();
            var cited = new SortedSet<int>();
            foreach (Match m in PageCiteRegex.Matches(trimmed))
            {
                if (int.TryParse(m.Groups[1].Value, out var p) && p >= 1 && p <= maxPage)
                    cited.Add(p);
            }
            return new AskStudyDocumentResponse(trimmed, [.. cited], null, model, UsedFallback: false);
        }

        return BuildFallbackDocumentAnswer(req);
    }

    public static AskStudyDocumentResponse BuildFallbackDocumentAnswer(AskStudyDocumentRequest req)
    {
        var pages = SplitExtractedPages(req.ExtractedText);
        var matches = RankPages(pages, $"{req.Question} {req.QuotedExcerpt}", req.ActivePage, maxResults: 2);
        var cited = matches.Select(p => p.Number).Distinct().Order().ToList();
        var docTitle = string.IsNullOrWhiteSpace(req.DocumentTitle) ? "Document en cours" : req.DocumentTitle.Trim();

        if (matches.Count == 0)
        {
            return new AskStudyDocumentResponse(
                Reply: $"Aucun texte extractible n'est disponible dans « {docTitle} ». Essayez d'ouvrir la vue **PDF original** ou de rédiger directement vos observations dans l'onglet **Notes**.",
                CitedPages: [],
                ProposedNote: null,
                Model: null,
                UsedFallback: true);
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Voici les passages les plus pertinents repérés localement dans **« {docTitle} »** pour votre question :");
        sb.AppendLine();
        foreach (var page in matches)
        {
            var snippet = page.Text.Length > 340 ? page.Text[..340].TrimEnd() + "…" : page.Text;
            sb.AppendLine($"- **[p. {page.Number}]** {snippet}");
        }
        sb.AppendLine();
        sb.Append("Cliquez sur une pastille `[p. N]` ci-dessous pour sauter directement à la page correspondante ou enregistrez la synthèse dans vos notes.");

        var refLabel = BuildDocRef(req, cited);
        var first = matches[0];
        var firstSnippet = first.Text.Length > 280 ? first.Text[..280].TrimEnd() + "…" : first.Text;
        var noteTitle = $"Note [p. {first.Number}] — {docTitle}";
        if (noteTitle.Length > 75) noteTitle = noteTitle[..74] + "…";
        var noteContent = $"""
            ## Question étudiée
            {req.Question.Trim()}

            ## Passage clé ([p. {first.Number}])
            {firstSnippet}

            ## Point à vérifier
            - Reformuler l'idée principale avec vos propres mots et tester l'application sur le projet lié.
            """;

        return new AskStudyDocumentResponse(
            Reply: sb.ToString(),
            CitedPages: cited,
            ProposedNote: new ProposedStudyNoteDto(noteTitle, noteContent, "Synthèse", refLabel),
            Model: null,
            UsedFallback: true);
    }

    public static string SelectRelevantWindow(string extractedText, string question, int? activePage, int maxChars)
    {
        if (extractedText.Length <= maxChars) return extractedText;
        var pages = SplitExtractedPages(extractedText);
        if (pages.Count <= 1) return extractedText[..maxChars] + "\n…";

        var ranked = RankPages(pages, question, activePage, maxResults: 8)
            .OrderBy(p => p.Number)
            .ToList();

        var sb = new StringBuilder();
        foreach (var p in ranked)
        {
            var block = $"[p. {p.Number}]\n{p.Text}\n\n";
            if (sb.Length + block.Length > maxChars)
            {
                var remaining = maxChars - sb.Length;
                if (remaining > 80) sb.Append(block[..remaining]).Append("…");
                break;
            }
            sb.Append(block);
        }
        return sb.ToString().Trim();
    }

    private sealed record ExtractedPage(int Number, string Text);

    private static List<ExtractedPage> SplitExtractedPages(string? extractedText)
    {
        if (string.IsNullOrWhiteSpace(extractedText)) return [];
        var normalized = extractedText.Replace("\r\n", "\n").Trim();
        var matches = PageHeaderRegex.Matches(normalized);
        if (matches.Count == 0) return [new ExtractedPage(1, normalized)];

        var list = new List<ExtractedPage>(matches.Count);
        for (var i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            if (!int.TryParse(m.Groups[1].Value, out var pageNum) || pageNum <= 0)
                pageNum = i + 1;
            var start = m.Index + m.Length;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : normalized.Length;
            var body = end > start ? normalized[start..end].Trim() : "";
            list.Add(new ExtractedPage(pageNum, body));
        }
        return list;
    }

    private static List<ExtractedPage> RankPages(List<ExtractedPage> pages, string? query, int? activePage, int maxResults)
    {
        if (pages.Count == 0) return [];
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(query))
        {
            foreach (Match m in QueryTokenRegex.Matches(query))
            {
                if (!DocStopWords.Contains(m.Value))
                    tokens.Add(m.Value);
            }
        }

        if (tokens.Count == 0)
        {
            var res = new List<ExtractedPage>();
            if (activePage is { } ap && pages.FirstOrDefault(p => p.Number == ap) is { } active)
                res.Add(active);
            foreach (var p in pages)
            {
                if (res.Count >= maxResults) break;
                if (res.All(x => x.Number != p.Number)) res.Add(p);
            }
            return res;
        }

        var scored = pages
            .Select(p =>
            {
                var score = 0;
                foreach (var t in tokens)
                {
                    if (p.Text.Contains(t, StringComparison.OrdinalIgnoreCase))
                        score += t.Length >= 5 ? 3 : 2;
                }
                if (activePage is { } ap && p.Number == ap) score += 1;
                return (Page: p, Score: score);
            })
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Page.Number)
            .Take(maxResults)
            .Select(x => x.Page)
            .ToList();

        if (scored.Count > 0) return scored;
        if (activePage is { } fallback && pages.FirstOrDefault(p => p.Number == fallback) is { } current)
            return [current];
        return pages.Take(maxResults).ToList();
    }

    private static string BuildDocRef(AskStudyDocumentRequest req, List<int> citedPages)
    {
        var baseName = !string.IsNullOrWhiteSpace(req.FileName) ? req.FileName.Trim() : req.DocumentTitle.Trim();
        if (citedPages.Count == 0)
            return req.ActivePage is > 0 ? $"{baseName} · p. {req.ActivePage}" : baseName;
        var pagesText = string.Join(", ", citedPages.Take(3).Select(p => $"p. {p}"));
        return $"{baseName} · {pagesText}";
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
