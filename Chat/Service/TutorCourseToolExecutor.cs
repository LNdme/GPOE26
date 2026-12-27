using System.Security.Claims;
using System.Text;
using System.Text.Json;
using GPOE26.Agent.Abstractions;
using Microsoft.Extensions.Logging;

namespace Chat.Service;

public sealed class TutorCourseToolContext
{
    private Guid? _userId;
    private CourseRef? _course;

    public void AuthorizeCourse(Guid userId, CourseRef course)
    {
        if (userId == Guid.Empty)
            throw new ArgumentException("A valid user is required.", nameof(userId));
        if (course.Id == Guid.Empty)
            throw new ArgumentException("A valid course is required.", nameof(course));
        if (_course is not null)
            throw new InvalidOperationException("The current course scope has already been authorized.");

        _userId = userId;
        _course = course;
    }

    internal bool TryGetCourse(Guid userId, out CourseRef? course)
    {
        course = _course;
        return _userId == userId && course is not null;
    }
}

public sealed class TutorCourseToolExecutor : IAgentToolExecutor
{
    private const int MaxMcpToolArgumentsBytes = 256 * 1024;
    private const int MaxToolArgumentsBytes = 64 * 1024;

    private static readonly AgentToolDefinition ReadCurrentCourse = new(
        AgentToolNames.ReadCurrentCourse,
        "Lit le contenu du cours actuel, déjà autorisé pour l'utilisateur.",
        """{"type":"object","properties":{},"additionalProperties":false}""");

    private static readonly AgentToolDefinition ValidateSimulationTool = new(
        AgentToolNames.SimulationValidate,
        "Valide un scénario de simulation GPOE26 (JSON brut ou bloc ```simulation) avant de le proposer à l'utilisateur. Vérifie les 5 types (dc-circuit, transient, young, qubit, plot), les expressions mathématiques, predict et check.",
        """{"type":"object","properties":{"scenario":{"type":"string","description":"Objet JSON du scénario ou bloc Markdown ```simulation à valider."}},"required":["scenario"],"additionalProperties":false}""");

    private static readonly AgentToolDefinition RunPythonTool = new(
        AgentToolNames.CodeRunPython,
        "Exécute un script Python dans un bac à sable Docker isolé (sans réseau, lecture seule, durée et sorties limitées) pour vérifier des calculs, analyses statistiques ou tests unitaires.",
        """{"type":"object","properties":{"code":{"type":"string","description":"Script Python 3 complet à exécuter (utilise print() pour afficher les résultats ou assert pour les tests)."}},"required":["code"],"additionalProperties":false}""");

    private static readonly AgentToolDefinition StudyReadContextTool = new(
        AgentToolNames.StudyReadContext,
        "Lit les carnets, notes d'étude récentes et projets complexes actifs de l'utilisateur authentifié afin d'ancrer les réponses et mises à jour.",
        """{"type":"object","properties":{},"additionalProperties":false}""");

    private static readonly AgentToolDefinition StudySaveNoteTool = new(
        AgentToolNames.StudySaveNote,
        "Enregistre une note d'étude structurée dans le carnet de l'utilisateur authentifié (synchronisée Web & Windows), éventuellement reliée à une source ou un projet.",
        """{"type":"object","properties":{"title":{"type":"string","description":"Titre court et précis de la note."},"content":{"type":"string","description":"Contenu Markdown structuré (points clés, formules, test pratique)."},"notebookId":{"type":"string","description":"Identifiant du carnet cible (optionnel)."},"status":{"type":"string","description":"Statut (Synthèse, À tester, Enregistrée)."},"sourceTitle":{"type":"string","description":"Titre du document ou cours source (optionnel)."},"sourceRef":{"type":"string","description":"Référence courte avec page [pN] (optionnel)."},"linkedProjectId":{"type":"string","description":"Identifiant du projet lié (optionnel)."}},"required":["title","content"],"additionalProperties":false}""");

    private static readonly AgentToolDefinition StudyUpdateProjectTool = new(
        AgentToolNames.StudyUpdateProject,
        "Met à jour un projet complexe de l'utilisateur authentifié : ajoute des éléments de checklist (add_checklist), une nouvelle étape (add_step), une entrée de journal (add_journal) ou un livrable Markdown (upsert_deliverable).",
        """{"type":"object","properties":{"projectId":{"type":"string","description":"Identifiant ou titre du projet."},"action":{"type":"string","enum":["add_checklist","add_step","add_journal","upsert_deliverable"],"description":"Type de mise à jour à appliquer."},"targetStepTitle":{"type":"string","description":"Titre de l'étape ciblée pour add_checklist (optionnel)."},"newStepTitle":{"type":"string","description":"Titre de la nouvelle étape pour add_step."},"newStepDescription":{"type":"string","description":"Description courte pour add_step."},"checklistItems":{"type":"array","items":{"type":"string"},"description":"Éléments de checklist concrets et vérifiables."},"journalTitle":{"type":"string","description":"Titre de l'entrée pour add_journal."},"journalContent":{"type":"string","description":"Contenu détaillé pour add_journal."},"deliverableTitle":{"type":"string","description":"Titre du livrable pour upsert_deliverable."},"deliverableKind":{"type":"string","description":"Type du livrable (Documentation, Manuscrit, Code, Schéma)."},"deliverableContent":{"type":"string","description":"Contenu Markdown complet pour upsert_deliverable."}},"required":["projectId","action"],"additionalProperties":false}""");

    private readonly TutorCourseToolContext context;
    private readonly IHttpContextAccessor httpContextAccessor;
    private readonly IMcpReadOnlyAdapter? mcpAdapter;
    private readonly IAgentExtensionRegistry? extensionRegistry;
    private readonly ILogger<TutorCourseToolExecutor>? logger;
    private readonly IPythonCodeSandbox? pythonSandbox;
    private readonly IStudyStudioAgentBackend? studyStudio;

    private IReadOnlyList<AgentToolDefinition> _tools;
    private IReadOnlyDictionary<string, McpToolBinding> _mcpBindings =
        new Dictionary<string, McpToolBinding>(StringComparer.Ordinal);
    private bool _mcpToolsPrepared;

    public TutorCourseToolExecutor(
        TutorCourseToolContext context,
        IHttpContextAccessor httpContextAccessor,
        IMcpReadOnlyAdapter? mcpAdapter = null,
        IAgentExtensionRegistry? extensionRegistry = null,
        ILogger<TutorCourseToolExecutor>? logger = null,
        IPythonCodeSandbox? pythonSandbox = null,
        IStudyStudioAgentBackend? studyStudio = null)
    {
        this.context = context;
        this.httpContextAccessor = httpContextAccessor;
        this.mcpAdapter = mcpAdapter;
        this.extensionRegistry = extensionRegistry;
        this.logger = logger;
        this.pythonSandbox = pythonSandbox;
        this.studyStudio = studyStudio;
        _tools = BuildBaseTools();
    }

    public IReadOnlyList<AgentToolDefinition> Tools => _tools;

    private IReadOnlyList<AgentToolDefinition> BuildBaseTools(AgentToolDefinition? mcpTool = null)
    {
        var list = new List<AgentToolDefinition> { ReadCurrentCourse, ValidateSimulationTool };
        if (pythonSandbox?.IsAvailable == true)
            list.Add(RunPythonTool);
        if (studyStudio is not null)
        {
            list.Add(StudyReadContextTool);
            list.Add(StudySaveNoteTool);
            list.Add(StudyUpdateProjectTool);
        }
        if (mcpTool is not null)
            list.Add(mcpTool);
        return list;
    }

    public async Task PrepareMcpToolsAsync(CancellationToken cancellationToken)
    {
        if (_mcpToolsPrepared)
            return;

        _mcpToolsPrepared = true;
        if (mcpAdapter is null || extensionRegistry is null)
            return;

        var principal = httpContextAccessor.HttpContext?.User;
        if (principal?.Identity?.IsAuthenticated != true)
            return;

        var bindings = new Dictionary<string, McpToolBinding>(StringComparer.Ordinal);
        foreach (var manifest in extensionRegistry.Manifests.Where(
                     item => item.Kind == AgentExtensionKind.McpServer))
        {
            McpCapabilityListingResult listing;
            try
            {
                listing = await mcpAdapter.ListApprovedCapabilitiesAsync(
                    principal,
                    manifest.Id,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger?.LogWarning(
                    "MCP capability discovery timed out for extension {ExtensionId}; continuing without it",
                    manifest.Id);
                continue;
            }
            catch (HttpRequestException exception)
            {
                logger?.LogWarning(
                    "MCP capability discovery failed for extension {ExtensionId} ({FailureType}); continuing without it",
                    manifest.Id,
                    exception.GetType().Name);
                continue;
            }

            if (!listing.Succeeded)
                continue;

            foreach (var capability in listing.Capabilities)
            {
                var target = $"{manifest.Id}:{capability.Id}";
                bindings.TryAdd(target, new McpToolBinding(manifest.Id, capability));
            }
        }

        if (bindings.Count == 0)
            return;

        _mcpBindings = bindings;
        var approvedCapabilities = string.Join(
            Environment.NewLine,
            bindings.Select(pair => $"{pair.Key}: {pair.Value.Capability.Description}"));
        var mcpTool = new AgentToolDefinition(
            AgentToolNames.McpRead,
            "Lit une capacité MCP en lecture seule explicitement approuvée. " +
            "Cibles autorisées pour cette requête : " + approvedCapabilities,
            BuildMcpInputSchema(bindings.Keys));
        _tools = BuildBaseTools(mcpTool);
    }

    public Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.Equals(call.Name, AgentToolNames.McpRead, StringComparison.Ordinal))
            return ExecuteMcpReadAsync(call, cancellationToken);
        if (string.Equals(call.Name, AgentToolNames.SimulationValidate, StringComparison.Ordinal))
            return Task.FromResult(ExecuteSimulationValidate(call));
        if (string.Equals(call.Name, AgentToolNames.CodeRunPython, StringComparison.Ordinal))
            return ExecutePythonAsync(call, cancellationToken);
        if (string.Equals(call.Name, AgentToolNames.StudyReadContext, StringComparison.Ordinal))
            return ExecuteStudyReadContextAsync(call, cancellationToken);
        if (string.Equals(call.Name, AgentToolNames.StudySaveNote, StringComparison.Ordinal))
            return ExecuteStudySaveNoteAsync(call, cancellationToken);
        if (string.Equals(call.Name, AgentToolNames.StudyUpdateProject, StringComparison.Ordinal))
            return ExecuteStudyUpdateProjectAsync(call, cancellationToken);

        if (!string.Equals(call.Name, ReadCurrentCourse.Name, StringComparison.Ordinal))
            return Task.FromResult(new AgentToolResult("Outil non autorisé.", IsError: true));

        if (!HasNoArguments(call.ArgumentsJson))
            return Task.FromResult(new AgentToolResult("Cet outil n'accepte aucun argument.", IsError: true));

        var principal = httpContextAccessor.HttpContext?.User;
        if (principal?.Identity?.IsAuthenticated != true ||
            !Guid.TryParse(
                principal.FindFirstValue("sub") ?? principal.FindFirstValue(ClaimTypes.NameIdentifier),
                out var userId) ||
            !context.TryGetCourse(userId, out var course))
        {
            return Task.FromResult(new AgentToolResult("Le cours actuel n'est pas autorisé.", IsError: true));
        }

        return Task.FromResult(new AgentToolResult(course!.FullText()));
    }

    private async Task<AgentToolResult> ExecuteStudyReadContextAsync(AgentToolCall call, CancellationToken cancellationToken)
    {
        if (studyStudio is null)
            return new AgentToolResult("L'espace d'étude n'est pas activé pour cette requête.", IsError: true);
        if (httpContextAccessor.HttpContext?.User?.Identity?.IsAuthenticated != true)
            return new AgentToolResult("Une identité authentifiée est requise.", IsError: true);
        if (!HasNoArguments(call.ArgumentsJson))
            return new AgentToolResult("Cet outil n'accepte aucun argument.", IsError: true);

        var res = await studyStudio.ReadContextAsync(cancellationToken);
        return res.Succeeded
            ? new AgentToolResult(res.SummaryJson)
            : new AgentToolResult(res.Error ?? "Impossible de lire l'espace d'étude.", IsError: true);
    }

    private async Task<AgentToolResult> ExecuteStudySaveNoteAsync(AgentToolCall call, CancellationToken cancellationToken)
    {
        if (studyStudio is null)
            return new AgentToolResult("L'espace d'étude n'est pas activé pour cette requête.", IsError: true);
        if (httpContextAccessor.HttpContext?.User?.Identity?.IsAuthenticated != true)
            return new AgentToolResult("Une identité authentifiée est requise.", IsError: true);
        if (string.IsNullOrWhiteSpace(call.ArgumentsJson) || Encoding.UTF8.GetByteCount(call.ArgumentsJson) > MaxToolArgumentsBytes)
            return new AgentToolResult("Arguments de note invalides ou trop volumineux.", IsError: true);

        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new AgentToolResult("Un objet JSON est attendu.", IsError: true);

            var title = ReadOptionalProp(root, "title");
            var content = ReadOptionalProp(root, "content");
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(content))
                return new AgentToolResult("Les champs 'title' et 'content' sont obligatoires.", IsError: true);

            var input = new StudyNoteToolInput(
                Title: title,
                Content: content,
                NotebookId: ReadOptionalProp(root, "notebookId"),
                Status: ReadOptionalProp(root, "status"),
                SourceTitle: ReadOptionalProp(root, "sourceTitle"),
                SourceRef: ReadOptionalProp(root, "sourceRef"),
                LinkedProjectId: ReadOptionalProp(root, "linkedProjectId"));

            var res = await studyStudio.SaveNoteAsync(input, cancellationToken);
            return res.Succeeded
                ? new AgentToolResult(res.SummaryJson)
                : new AgentToolResult(res.Error ?? "Échec de l'enregistrement de la note.", IsError: true);
        }
        catch (JsonException)
        {
            return new AgentToolResult("Arguments JSON invalides pour study.save_note.", IsError: true);
        }
    }

    private async Task<AgentToolResult> ExecuteStudyUpdateProjectAsync(AgentToolCall call, CancellationToken cancellationToken)
    {
        if (studyStudio is null)
            return new AgentToolResult("L'espace d'étude n'est pas activé pour cette requête.", IsError: true);
        if (httpContextAccessor.HttpContext?.User?.Identity?.IsAuthenticated != true)
            return new AgentToolResult("Une identité authentifiée est requise.", IsError: true);
        if (string.IsNullOrWhiteSpace(call.ArgumentsJson) || Encoding.UTF8.GetByteCount(call.ArgumentsJson) > MaxToolArgumentsBytes)
            return new AgentToolResult("Arguments de projet invalides ou trop volumineux.", IsError: true);

        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new AgentToolResult("Un objet JSON est attendu.", IsError: true);

            var projectId = ReadOptionalProp(root, "projectId");
            var action = ReadOptionalProp(root, "action");
            if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(action))
                return new AgentToolResult("Les champs 'projectId' et 'action' sont obligatoires.", IsError: true);

            List<string>? checklist = null;
            if (root.TryGetProperty("checklistItems", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                checklist = arr.EnumerateArray()
                    .Where(x => x.ValueKind == JsonValueKind.String)
                    .Select(x => x.GetString()?.Trim() ?? "")
                    .Where(s => s.Length > 0)
                    .Take(20)
                    .ToList();
            }

            var input = new StudyProjectToolInput(
                ProjectId: projectId,
                Action: action,
                TargetStepTitle: ReadOptionalProp(root, "targetStepTitle"),
                NewStepTitle: ReadOptionalProp(root, "newStepTitle"),
                NewStepDescription: ReadOptionalProp(root, "newStepDescription"),
                ChecklistItems: checklist,
                JournalTitle: ReadOptionalProp(root, "journalTitle"),
                JournalContent: ReadOptionalProp(root, "journalContent"),
                DeliverableTitle: ReadOptionalProp(root, "deliverableTitle"),
                DeliverableKind: ReadOptionalProp(root, "deliverableKind"),
                DeliverableContent: ReadOptionalProp(root, "deliverableContent"));

            var res = await studyStudio.UpdateProjectAsync(input, cancellationToken);
            return res.Succeeded
                ? new AgentToolResult(res.SummaryJson)
                : new AgentToolResult(res.Error ?? "Échec de la mise à jour du projet.", IsError: true);
        }
        catch (JsonException)
        {
            return new AgentToolResult("Arguments JSON invalides pour study.update_project.", IsError: true);
        }
    }

    private static string? ReadOptionalProp(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString())
            ? el.GetString()!.Trim()
            : null;

    private static AgentToolResult ExecuteSimulationValidate(AgentToolCall call)
    {
        if (!TryReadSingleStringArg(call.ArgumentsJson, "scenario", out var scenario))
            return new AgentToolResult("Argument invalide : un objet JSON avec la chaîne 'scenario' est requis.", IsError: true);

        var validation = SimulationScenarioValidator.Validate(scenario);
        var payload = JsonSerializer.Serialize(validation, JsonSerializerOptions.Web);
        return new AgentToolResult(payload, IsError: !validation.Valid);
    }

    private async Task<AgentToolResult> ExecutePythonAsync(AgentToolCall call, CancellationToken cancellationToken)
    {
        if (pythonSandbox?.IsAvailable != true)
            return new AgentToolResult("L'exécution de code Python n'est pas activée sur ce serveur.", IsError: true);

        var principal = httpContextAccessor.HttpContext?.User;
        if (principal?.Identity?.IsAuthenticated != true)
            return new AgentToolResult("Une identité authentifiée est requise.", IsError: true);

        if (!TryReadSingleStringArg(call.ArgumentsJson, "code", out var code))
            return new AgentToolResult("Argument invalide : un objet JSON avec la chaîne 'code' est requis.", IsError: true);

        var result = await pythonSandbox.ExecuteAsync(code, cancellationToken);
        var payload = JsonSerializer.Serialize(result, JsonSerializerOptions.Web);
        return new AgentToolResult(payload, IsError: !result.Succeeded);
    }

    private static bool TryReadSingleStringArg(string json, string propertyName, out string value)
    {
        value = string.Empty;
        if (string.IsNullOrWhiteSpace(json) || Encoding.UTF8.GetByteCount(json) > MaxToolArgumentsBytes)
            return false;

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().Count() != 1 ||
                !root.TryGetProperty(propertyName, out var prop) ||
                prop.ValueKind != JsonValueKind.String)
                return false;

            value = prop.GetString() ?? string.Empty;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<AgentToolResult> ExecuteMcpReadAsync(
        AgentToolCall call,
        CancellationToken cancellationToken)
    {
        if (mcpAdapter is null ||
            !_mcpBindings.Any() ||
            !TryParseMcpArguments(call.ArgumentsJson, out var target, out var arguments) ||
            !_mcpBindings.TryGetValue(target, out var binding))
        {
            return new AgentToolResult("La capacité MCP n'est pas autorisée pour cette requête.", IsError: true);
        }

        var principal = httpContextAccessor.HttpContext?.User;
        if (principal?.Identity?.IsAuthenticated != true)
            return new AgentToolResult("Une identité authentifiée est requise.", IsError: true);

        try
        {
            var result = await mcpAdapter.ReadAsync(
                principal,
                binding.ExtensionId,
                binding.Capability.Id,
                arguments,
                cancellationToken);
            if (!result.Allowed || !result.Succeeded)
                return new AgentToolResult(result.Error ?? "La lecture MCP a été refusée.", IsError: true);

            return new AgentToolResult(result.Data?.GetRawText() ?? "null");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning(
                "MCP read timed out for extension {ExtensionId}, capability {CapabilityId}",
                binding.ExtensionId,
                binding.Capability.Id);
            return new AgentToolResult("La lecture MCP a dépassé le délai autorisé.", IsError: true);
        }
        catch (HttpRequestException exception)
        {
            logger?.LogWarning(
                "MCP authorization check failed for extension {ExtensionId}, capability {CapabilityId} ({FailureType})",
                binding.ExtensionId,
                binding.Capability.Id,
                exception.GetType().Name);
            return new AgentToolResult("L'autorisation MCP n'a pas pu être revalidée.", IsError: true);
        }
    }

    private static string BuildMcpInputSchema(IEnumerable<string> targets) =>
        JsonSerializer.Serialize(new
        {
            type = "object",
            properties = new Dictionary<string, object>
            {
                ["target"] = new
                {
                    type = "string",
                    description = "Capacité approuvée à lire.",
                    @enum = targets.ToArray()
                },
                ["arguments"] = new
                {
                    type = "object",
                    description = "Arguments de la capacité sélectionnée."
                }
            },
            required = new[] { "target", "arguments" },
            additionalProperties = false
        });

    private static bool TryParseMcpArguments(
        string json,
        out string target,
        out JsonElement arguments)
    {
        target = string.Empty;
        arguments = default;
        if (Encoding.UTF8.GetByteCount(json) > MaxMcpToolArgumentsBytes)
            return false;

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().Count() != 2 ||
                !root.TryGetProperty("target", out var targetElement) ||
                targetElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("arguments", out var argumentsElement) ||
                argumentsElement.ValueKind != JsonValueKind.Object)
                return false;

            target = targetElement.GetString() ?? string.Empty;
            arguments = argumentsElement.Clone();
            return target.Length > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasNoArguments(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   !document.RootElement.EnumerateObject().Any();
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed record McpToolBinding(string ExtensionId, AgentExtensionCapability Capability);
}
