using System.Net.Http.Json;
using System.Text.Json;

namespace Chat.Service;

public sealed record StudyNoteToolInput(
    string Title,
    string Content,
    string? NotebookId = null,
    string? Status = null,
    string? SourceTitle = null,
    string? SourceRef = null,
    string? LinkedProjectId = null);

public sealed record StudyProjectToolInput(
    string ProjectId,
    string Action,
    string? TargetStepTitle = null,
    string? NewStepTitle = null,
    string? NewStepDescription = null,
    IReadOnlyList<string>? ChecklistItems = null,
    string? JournalTitle = null,
    string? JournalContent = null,
    string? DeliverableTitle = null,
    string? DeliverableKind = null,
    string? DeliverableContent = null);

public sealed record StudyToolOutcome(bool Succeeded, string SummaryJson, string? Error = null);

/// <summary>
/// Accès authentifié à l'espace d'étude (notes &amp; projets) exposé aux outils de l'agent IA.
/// Transmet systématiquement le JWT de la requête entrante afin qu'un agent ne puisse jamais accéder
/// aux carnets ou projets d'un autre utilisateur.
/// </summary>
public interface IStudyStudioAgentBackend
{
    Task<StudyToolOutcome> ReadContextAsync(CancellationToken ct);
    Task<StudyToolOutcome> SaveNoteAsync(StudyNoteToolInput input, CancellationToken ct);
    Task<StudyToolOutcome> UpdateProjectAsync(StudyProjectToolInput input, CancellationToken ct);
}

public sealed class HttpStudyStudioAgentBackend(
    IHttpClientFactory httpFactory,
    IHttpContextAccessor httpContextAccessor) : IStudyStudioAgentBackend
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private string? BearerHeader =>
        httpContextAccessor.HttpContext?.Request.Headers.Authorization.ToString() is { Length: > 0 } auth
            ? auth
            : null;

    public async Task<StudyToolOutcome> ReadContextAsync(CancellationToken ct)
    {
        var bearer = BearerHeader;
        if (bearer is null)
            return new StudyToolOutcome(false, "", "Une identité authentifiée est requise.");

        try
        {
            var client = httpFactory.CreateClient("site");
            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/studio");
            req.Headers.TryAddWithoutValidation("Authorization", bearer);
            using var res = await client.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
                return new StudyToolOutcome(false, "", $"Impossible de lire l'espace d'étude (HTTP {(int)res.StatusCode}).");

            var raw = await res.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("state", out var state))
                return new StudyToolOutcome(true, JsonSerializer.Serialize(new { notebooks = Array.Empty<object>(), notes = Array.Empty<object>(), projects = Array.Empty<object>() }, Json));

            // Résumé compact pour le contexte LLM (évite d'inonder la fenêtre de contexte)
            var notebooks = state.TryGetProperty("notebooks", out var nbs) && nbs.ValueKind == JsonValueKind.Array
                ? nbs.EnumerateArray().Take(12).Select(n => new
                {
                    id = Str(n, "id"),
                    title = Str(n, "title")
                }).ToList()
                : [];

            var notes = state.TryGetProperty("notes", out var ns) && ns.ValueKind == JsonValueKind.Array
                ? ns.EnumerateArray().Take(12).Select(n => new
                {
                    id = Str(n, "id"),
                    notebookId = Str(n, "notebookId"),
                    title = Str(n, "title"),
                    status = Str(n, "status"),
                    sourceRef = Str(n, "sourceRef"),
                    linkedProjectId = Str(n, "linkedProjectId"),
                    excerpt = Truncate(Str(n, "content"), 260)
                }).ToList()
                : [];

            var projects = state.TryGetProperty("projects", out var ps) && ps.ValueKind == JsonValueKind.Array
                ? ps.EnumerateArray().Take(10).Select(p => new
                {
                    id = Str(p, "id"),
                    title = Str(p, "title"),
                    domain = Str(p, "domain"),
                    kind = Str(p, "kind"),
                    goal = Truncate(Str(p, "goal"), 220),
                    status = Str(p, "status"),
                    currentMilestone = Str(p, "currentMilestone"),
                    steps = p.TryGetProperty("steps", out var st) && st.ValueKind == JsonValueKind.Array
                        ? st.EnumerateArray().Take(12).Select(s => new
                        {
                            id = Str(s, "id"),
                            order = s.TryGetProperty("order", out var o) && o.TryGetInt32(out var oi) ? oi : 0,
                            title = Str(s, "title"),
                            status = Str(s, "status")
                        }).ToList()
                        : []
                }).ToList()
                : [];

            return new StudyToolOutcome(true, JsonSerializer.Serialize(new { notebooks, notes, projects }, Json));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new StudyToolOutcome(false, "", "L'espace d'étude distant est momentanément indisponible.");
        }
    }

    public async Task<StudyToolOutcome> SaveNoteAsync(StudyNoteToolInput input, CancellationToken ct)
    {
        var bearer = BearerHeader;
        if (bearer is null)
            return new StudyToolOutcome(false, "", "Une identité authentifiée est requise.");

        try
        {
            var client = httpFactory.CreateClient("site");
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/studio/notes")
            {
                Content = JsonContent.Create(new
                {
                    notebookId = input.NotebookId,
                    title = input.Title,
                    content = input.Content,
                    status = string.IsNullOrWhiteSpace(input.Status) ? "Synthèse" : input.Status,
                    sourceTitle = input.SourceTitle,
                    sourceRef = input.SourceRef,
                    linkedProjectId = input.LinkedProjectId,
                    createdByAgent = true
                }, options: Json)
            };
            req.Headers.TryAddWithoutValidation("Authorization", bearer);

            using var res = await client.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
                return new StudyToolOutcome(false, "", $"Échec de l'enregistrement de la note (HTTP {(int)res.StatusCode}).");

            var body = await res.Content.ReadAsStringAsync(ct);
            return new StudyToolOutcome(true, body);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new StudyToolOutcome(false, "", "Impossible d'enregistrer la note : service distant injoignable.");
        }
    }

    public async Task<StudyToolOutcome> UpdateProjectAsync(StudyProjectToolInput input, CancellationToken ct)
    {
        var bearer = BearerHeader;
        if (bearer is null)
            return new StudyToolOutcome(false, "", "Une identité authentifiée est requise.");

        var pid = Uri.EscapeDataString(input.ProjectId.Trim());
        var action = input.Action.Trim().ToLowerInvariant();
        string path;
        object payload;

        switch (action)
        {
            case "add_checklist":
            case "add_step":
            case "plan":
                path = $"/api/studio/projects/{pid}/plan";
                payload = new
                {
                    targetStepTitle = input.TargetStepTitle,
                    newStepTitle = input.NewStepTitle,
                    newStepDescription = input.NewStepDescription,
                    checklistItems = input.ChecklistItems ?? []
                };
                break;

            case "add_journal":
            case "journal":
                path = $"/api/studio/projects/{pid}/journal";
                payload = new
                {
                    title = string.IsNullOrWhiteSpace(input.JournalTitle) ? "Note de l'agent" : input.JournalTitle,
                    content = input.JournalContent ?? "",
                    author = "Agent IA"
                };
                break;

            case "upsert_deliverable":
            case "deliverable":
                path = $"/api/studio/projects/{pid}/deliverables";
                payload = new
                {
                    title = string.IsNullOrWhiteSpace(input.DeliverableTitle) ? "Documentation technique" : input.DeliverableTitle,
                    kind = string.IsNullOrWhiteSpace(input.DeliverableKind) ? "Documentation" : input.DeliverableKind,
                    status = "Brouillon",
                    content = input.DeliverableContent ?? ""
                };
                break;

            default:
                return new StudyToolOutcome(false, "", "Action de projet non reconnue. Utilisez add_checklist, add_step, add_journal ou upsert_deliverable.");
        }

        try
        {
            var client = httpFactory.CreateClient("site");
            using var req = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = JsonContent.Create(payload, options: Json)
            };
            req.Headers.TryAddWithoutValidation("Authorization", bearer);

            using var res = await client.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
                return new StudyToolOutcome(false, "", $"Échec de la mise à jour du projet (HTTP {(int)res.StatusCode}).");

            var body = await res.Content.ReadAsStringAsync(ct);
            return new StudyToolOutcome(true, body);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new StudyToolOutcome(false, "", "Impossible de mettre à jour le projet : service distant injoignable.");
        }
    }

    private static string Str(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";
}
