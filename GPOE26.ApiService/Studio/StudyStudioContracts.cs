using System.Text.Json;

namespace GPOE26.ApiService.Studio;

public sealed record StudyUiPreferencesDto(
    string Theme = "light",
    string Font = "default",
    string Density = "compact",
    int ReadingScale = 100,
    string PdfTypography = "original",
    string AgentNoteProposals = "ask");

public sealed record StudyNotebookDto(
    string Id,
    string Title,
    string? Description,
    DateTime UpdatedAt);

public sealed record StudyNoteDto(
    string Id,
    string NotebookId,
    string Title,
    string Content,
    string Status,
    string? SourceTitle,
    string? SourceRef,
    string? SourceHref,
    string? LinkedProjectId,
    bool CreatedByAgent,
    DateTime UpdatedAt);

public sealed record ProjectChecklistItemDto(
    string Id,
    string Label,
    bool Done);

public sealed record ProjectStepDto(
    string Id,
    int Order,
    string Title,
    string Description,
    string Status,
    List<ProjectChecklistItemDto> Checklist,
    string? LinkedNoteId = null);

public sealed record ProjectSourceDto(
    string Id,
    string Title,
    string Kind,
    string? Reference,
    string? Href);

public sealed record ProjectJournalEntryDto(
    string Id,
    string Title,
    string Content,
    string Author,
    DateTime CreatedAt);

public sealed record ProjectDeliverableDto(
    string Id,
    string Title,
    string Kind,
    string Status,
    string Content,
    DateTime UpdatedAt);

public sealed record StudyProjectDto(
    string Id,
    string Title,
    string Domain,
    string Kind,
    string Goal,
    string Status,
    string CurrentMilestone,
    List<ProjectStepDto> Steps,
    List<ProjectSourceDto> Sources,
    List<ProjectJournalEntryDto> Journal,
    List<ProjectDeliverableDto> Deliverables,
    DateTime UpdatedAt);

public sealed record StudyAgentSessionDto(
    string Id,
    string Title,
    string ContextKind,
    string ContextLabel,
    string? ContextHref,
    string LastPrompt,
    string LastReply,
    string? SourceRef,
    DateTime UpdatedAt);

public sealed record StudyLibraryItemDto(
    string Id,
    string Title,
    string Kind,
    string Collection,
    string Status,
    string? Meta,
    string? Href,
    DateTime UpdatedAt);

/// <summary>
/// Contrat JSON aligné sur GPOE26.UI.Models.StudyStudioSnapshot pour permettre
/// la synchronisation directe entre Web, Windows et les outils de l'agent IA.
/// </summary>
public sealed record StudyStudioStateDto(
    StudyUiPreferencesDto Preferences,
    List<StudyNotebookDto> Notebooks,
    List<StudyNoteDto> Notes,
    List<StudyProjectDto> Projects,
    List<StudyAgentSessionDto> Sessions,
    List<StudyLibraryItemDto> LibraryItems)
{
    public static StudyStudioStateDto Empty => new(
        new StudyUiPreferencesDto(),
        [],
        [],
        [],
        [],
        []);
}

public sealed record StudyStudioSyncResponse(
    bool Initialized,
    int Revision,
    DateTime UpdatedAt,
    StudyStudioStateDto State);

public sealed record SyncStudyStudioRequest(
    StudyStudioStateDto State,
    int? BaseRevision = null);

public sealed record UpsertStudyNoteRequest(
    string? Id,
    string? NotebookId,
    string Title,
    string Content,
    string? Status = null,
    string? SourceTitle = null,
    string? SourceRef = null,
    string? SourceHref = null,
    string? LinkedProjectId = null,
    bool CreatedByAgent = false);

public sealed record AddProjectPlanRequest(
    string? TargetStepId,
    string? TargetStepTitle,
    string? NewStepTitle,
    string? NewStepDescription,
    List<string>? ChecklistItems);

public sealed record AddProjectJournalRequest(
    string Title,
    string Content,
    string? Author = null);

public sealed record UpsertProjectDeliverableRequest(
    string? Id,
    string Title,
    string? Kind,
    string? Status,
    string Content);

/// <summary>
/// Règles métier pures de normalisation, fusion hors-ligne (Web ↔ Windows) et mutations atomiques
/// de l'espace d'étude, réutilisables par l'API et testées unitairement sans base de données.
/// </summary>
public static class StudyStudioLogic
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private const int MaxNotebooks = 60;
    private const int MaxNotes = 500;
    private const int MaxProjects = 100;
    private const int MaxSessions = 50;
    private const int MaxLibraryItems = 300;
    private const int MaxStepsPerProject = 40;
    private const int MaxChecklistPerStep = 40;
    private const int MaxJournalPerProject = 100;
    private const int MaxDeliverablesPerProject = 40;

    public static StudyStudioStateDto Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return StudyStudioStateDto.Empty;
        try
        {
            var parsed = JsonSerializer.Deserialize<StudyStudioStateDto>(json, Json);
            return parsed is null ? StudyStudioStateDto.Empty : Sanitize(parsed);
        }
        catch (JsonException)
        {
            return StudyStudioStateDto.Empty;
        }
    }

    public static string Serialize(StudyStudioStateDto state) =>
        JsonSerializer.Serialize(Sanitize(state), Json);

    public static StudyStudioStateDto Sanitize(StudyStudioStateDto? input)
    {
        if (input is null) return StudyStudioStateDto.Empty;

        var prefs = input.Preferences ?? new StudyUiPreferencesDto();
        var cleanPrefs = new StudyUiPreferencesDto(
            Theme: prefs.Theme is "light" or "dark" or "system" ? prefs.Theme : "light",
            Font: prefs.Font is "default" or "geist" or "inter" or "mono" or "system" ? prefs.Font : "default",
            Density: prefs.Density is "compact" or "comfortable" ? prefs.Density : "compact",
            ReadingScale: Math.Clamp(prefs.ReadingScale, 85, 130),
            PdfTypography: prefs.PdfTypography is "original" or "adapted" ? prefs.PdfTypography : "original",
            AgentNoteProposals: prefs.AgentNoteProposals is "ask" or "auto" or "off" ? prefs.AgentNoteProposals : "ask");

        var notebooks = (input.Notebooks ?? [])
            .Where(nb => !string.IsNullOrWhiteSpace(nb.Id))
            .GroupBy(nb => nb.Id.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.UpdatedAt).First())
            .Take(MaxNotebooks)
            .Select(nb => nb with
            {
                Id = Clamp(nb.Id.Trim(), 64),
                Title = Clamp(string.IsNullOrWhiteSpace(nb.Title) ? "Carnet" : nb.Title.Trim(), 120),
                Description = TrimOrNull(nb.Description, 280),
                UpdatedAt = EnsureUtc(nb.UpdatedAt)
            })
            .ToList();

        var notes = (input.Notes ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n.Id))
            .GroupBy(n => n.Id.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.UpdatedAt).First())
            .Take(MaxNotes)
            .Select(n => n with
            {
                Id = Clamp(n.Id.Trim(), 64),
                NotebookId = Clamp(string.IsNullOrWhiteSpace(n.NotebookId) ? "nb-general" : n.NotebookId.Trim(), 64),
                Title = Clamp(string.IsNullOrWhiteSpace(n.Title) ? "Note sans titre" : n.Title.Trim(), 180),
                Content = Clamp(n.Content?.Trim() ?? "", 24000),
                Status = Clamp(string.IsNullOrWhiteSpace(n.Status) ? "Enregistrée" : n.Status.Trim(), 40),
                SourceTitle = TrimOrNull(n.SourceTitle, 240),
                SourceRef = TrimOrNull(n.SourceRef, 160),
                SourceHref = TrimOrNull(n.SourceHref, 400),
                LinkedProjectId = TrimOrNull(n.LinkedProjectId, 64),
                UpdatedAt = EnsureUtc(n.UpdatedAt)
            })
            .ToList();

        var projects = (input.Projects ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p.Id))
            .GroupBy(p => p.Id.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.UpdatedAt).First())
            .Take(MaxProjects)
            .Select(SanitizeProject)
            .ToList();

        var sessions = (input.Sessions ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s.Id))
            .GroupBy(s => s.Id.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.UpdatedAt).First())
            .Take(MaxSessions)
            .Select(s => s with
            {
                Id = Clamp(s.Id.Trim(), 64),
                Title = Clamp(string.IsNullOrWhiteSpace(s.Title) ? "Session" : s.Title.Trim(), 160),
                ContextKind = Clamp(string.IsNullOrWhiteSpace(s.ContextKind) ? "Document" : s.ContextKind.Trim(), 40),
                ContextLabel = Clamp(s.ContextLabel?.Trim() ?? "", 180),
                ContextHref = TrimOrNull(s.ContextHref, 400),
                LastPrompt = Clamp(s.LastPrompt?.Trim() ?? "", 1500),
                LastReply = Clamp(s.LastReply?.Trim() ?? "", 4000),
                SourceRef = TrimOrNull(s.SourceRef, 160),
                UpdatedAt = EnsureUtc(s.UpdatedAt)
            })
            .ToList();

        var library = (input.LibraryItems ?? [])
            .Where(i => !string.IsNullOrWhiteSpace(i.Id))
            .GroupBy(i => i.Id.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.UpdatedAt).First())
            .Take(MaxLibraryItems)
            .Select(i => i with
            {
                Id = Clamp(i.Id.Trim(), 64),
                Title = Clamp(string.IsNullOrWhiteSpace(i.Title) ? "Document" : i.Title.Trim(), 200),
                Kind = Clamp(string.IsNullOrWhiteSpace(i.Kind) ? "Document" : i.Kind.Trim(), 40),
                Collection = Clamp(string.IsNullOrWhiteSpace(i.Collection) ? "À lire" : i.Collection.Trim(), 80),
                Status = Clamp(string.IsNullOrWhiteSpace(i.Status) ? "À lire" : i.Status.Trim(), 40),
                Meta = TrimOrNull(i.Meta, 240),
                Href = TrimOrNull(i.Href, 400),
                UpdatedAt = EnsureUtc(i.UpdatedAt)
            })
            .ToList();

        return new StudyStudioStateDto(cleanPrefs, notebooks, notes, projects, sessions, library);
    }

    private static StudyProjectDto SanitizeProject(StudyProjectDto p)
    {
        var steps = (p.Steps ?? [])
            .Take(MaxStepsPerProject)
            .Select((s, idx) => new ProjectStepDto(
                Id: Clamp(string.IsNullOrWhiteSpace(s.Id) ? $"step-{idx + 1}" : s.Id.Trim(), 64),
                Order: s.Order > 0 ? s.Order : idx + 1,
                Title: Clamp(string.IsNullOrWhiteSpace(s.Title) ? $"Étape {idx + 1}" : s.Title.Trim(), 160),
                Description: Clamp(s.Description?.Trim() ?? "", 1000),
                Status: Clamp(string.IsNullOrWhiteSpace(s.Status) ? "À faire" : s.Status.Trim(), 32),
                Checklist: (s.Checklist ?? [])
                    .Take(MaxChecklistPerStep)
                    .Select((c, ci) => new ProjectChecklistItemDto(
                        Id: Clamp(string.IsNullOrWhiteSpace(c.Id) ? $"chk-{ci + 1}" : c.Id.Trim(), 64),
                        Label: Clamp(c.Label?.Trim() ?? "", 260),
                        Done: c.Done))
                    .Where(c => !string.IsNullOrWhiteSpace(c.Label))
                    .ToList(),
                LinkedNoteId: TrimOrNull(s.LinkedNoteId, 64)))
            .ToList();

        var sources = (p.Sources ?? [])
            .Take(60)
            .Select((s, idx) => new ProjectSourceDto(
                Id: Clamp(string.IsNullOrWhiteSpace(s.Id) ? $"src-{idx + 1}" : s.Id.Trim(), 64),
                Title: Clamp(s.Title?.Trim() ?? "Source", 200),
                Kind: Clamp(string.IsNullOrWhiteSpace(s.Kind) ? "Article" : s.Kind.Trim(), 40),
                Reference: TrimOrNull(s.Reference, 160),
                Href: TrimOrNull(s.Href, 400)))
            .ToList();

        var journal = (p.Journal ?? [])
            .Take(MaxJournalPerProject)
            .Select((j, idx) => new ProjectJournalEntryDto(
                Id: Clamp(string.IsNullOrWhiteSpace(j.Id) ? $"jrn-{idx + 1}" : j.Id.Trim(), 64),
                Title: Clamp(j.Title?.Trim() ?? "Observation", 160),
                Content: Clamp(j.Content?.Trim() ?? "", 8000),
                Author: Clamp(string.IsNullOrWhiteSpace(j.Author) ? "Vous" : j.Author.Trim(), 80),
                CreatedAt: EnsureUtc(j.CreatedAt)))
            .ToList();

        var deliverables = (p.Deliverables ?? [])
            .Take(MaxDeliverablesPerProject)
            .Select((d, idx) => new ProjectDeliverableDto(
                Id: Clamp(string.IsNullOrWhiteSpace(d.Id) ? $"del-{idx + 1}" : d.Id.Trim(), 64),
                Title: Clamp(d.Title?.Trim() ?? "Livrable", 180),
                Kind: Clamp(string.IsNullOrWhiteSpace(d.Kind) ? "Documentation" : d.Kind.Trim(), 40),
                Status: Clamp(string.IsNullOrWhiteSpace(d.Status) ? "Brouillon" : d.Status.Trim(), 40),
                Content: Clamp(d.Content?.Trim() ?? "", 32000),
                UpdatedAt: EnsureUtc(d.UpdatedAt)))
            .ToList();

        return new StudyProjectDto(
            Id: Clamp(p.Id.Trim(), 64),
            Title: Clamp(string.IsNullOrWhiteSpace(p.Title) ? "Projet" : p.Title.Trim(), 180),
            Domain: Clamp(string.IsNullOrWhiteSpace(p.Domain) ? "Étude" : p.Domain.Trim(), 80),
            Kind: Clamp(string.IsNullOrWhiteSpace(p.Kind) ? "Prototype" : p.Kind.Trim(), 60),
            Goal: Clamp(p.Goal?.Trim() ?? "", 1000),
            Status: Clamp(string.IsNullOrWhiteSpace(p.Status) ? "En cours" : p.Status.Trim(), 40),
            CurrentMilestone: Clamp(p.CurrentMilestone?.Trim() ?? "", 180),
            Steps: steps,
            Sources: sources,
            Journal: journal,
            Deliverables: deliverables,
            UpdatedAt: EnsureUtc(p.UpdatedAt));
    }

    /// <summary>
    /// Fusionne sans perte deux états (ex. modifications hors ligne Windows + modifications Web) :
    /// chaque entité (carnet, note, projet, session, document) est fusionnée par identifiant en gardant
    /// la version la plus récente.
    /// </summary>
    public static StudyStudioStateDto Merge(StudyStudioStateDto server, StudyStudioStateDto client)
    {
        var s = Sanitize(server);
        var c = Sanitize(client);

        return new StudyStudioStateDto(
            Preferences: c.Preferences with
            {
                AgentNoteProposals = c.Preferences.AgentNoteProposals,
                PdfTypography = c.Preferences.PdfTypography
            },
            Notebooks: MergeById(s.Notebooks, c.Notebooks, x => x.Id, x => x.UpdatedAt, MaxNotebooks),
            Notes: MergeById(s.Notes, c.Notes, x => x.Id, x => x.UpdatedAt, MaxNotes),
            Projects: MergeById(s.Projects, c.Projects, x => x.Id, x => x.UpdatedAt, MaxProjects),
            Sessions: MergeById(s.Sessions, c.Sessions, x => x.Id, x => x.UpdatedAt, MaxSessions),
            LibraryItems: MergeById(s.LibraryItems, c.LibraryItems, x => x.Id, x => x.UpdatedAt, MaxLibraryItems));
    }

    public static (StudyStudioStateDto State, StudyNoteDto Note) UpsertNote(StudyStudioStateDto current, UpsertStudyNoteRequest req)
    {
        var state = Sanitize(current);
        var now = DateTime.UtcNow;

        var notebooks = state.Notebooks.ToList();
        var notebookId = string.IsNullOrWhiteSpace(req.NotebookId)
            ? notebooks.FirstOrDefault()?.Id ?? "nb-general"
            : Clamp(req.NotebookId.Trim(), 64);

        if (!notebooks.Any(nb => string.Equals(nb.Id, notebookId, StringComparison.OrdinalIgnoreCase)))
        {
            notebooks.Insert(0, new StudyNotebookDto(notebookId, notebookId == "nb-general" ? "Notes d'étude" : notebookId, null, now));
        }
        else
        {
            notebooks = notebooks
                .Select(nb => string.Equals(nb.Id, notebookId, StringComparison.OrdinalIgnoreCase) ? nb with { UpdatedAt = now } : nb)
                .ToList();
        }

        var noteId = string.IsNullOrWhiteSpace(req.Id) ? $"note-{Guid.NewGuid():N}"[..13] : Clamp(req.Id.Trim(), 64);
        var note = new StudyNoteDto(
            Id: noteId,
            NotebookId: notebookId,
            Title: Clamp(string.IsNullOrWhiteSpace(req.Title) ? "Note d'étude" : req.Title.Trim(), 180),
            Content: Clamp(req.Content?.Trim() ?? "", 24000),
            Status: Clamp(string.IsNullOrWhiteSpace(req.Status) ? (req.CreatedByAgent ? "Synthèse" : "Enregistrée") : req.Status.Trim(), 40),
            SourceTitle: TrimOrNull(req.SourceTitle, 240),
            SourceRef: TrimOrNull(req.SourceRef, 160),
            SourceHref: TrimOrNull(req.SourceHref, 400),
            LinkedProjectId: TrimOrNull(req.LinkedProjectId, 64),
            CreatedByAgent: req.CreatedByAgent,
            UpdatedAt: now);

        var notes = state.Notes.Where(n => !string.Equals(n.Id, note.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        notes.Insert(0, note);
        return (Sanitize(state with { Notebooks = notebooks, Notes = notes }), note);
    }

    public static (StudyStudioStateDto State, StudyProjectDto? Project) AddProjectPlan(
        StudyStudioStateDto current,
        string projectId,
        AddProjectPlanRequest req)
    {
        var state = Sanitize(current);
        var project = FindProject(state.Projects, projectId);
        if (project is null) return (state, null);

        var steps = project.Steps.ToList();
        var items = (req.ChecklistItems ?? [])
            .Select(i => Clamp(i?.Trim() ?? "", 260))
            .Where(i => i.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!string.IsNullOrWhiteSpace(req.NewStepTitle))
        {
            var nextOrder = steps.Count == 0 ? 1 : steps.Max(s => s.Order) + 1;
            var checks = items.Select(label => new ProjectChecklistItemDto($"chk-{Guid.NewGuid():N}"[..10], label, false)).ToList();
            steps.Add(new ProjectStepDto(
                $"step-{Guid.NewGuid():N}"[..10],
                nextOrder,
                Clamp(req.NewStepTitle.Trim(), 160),
                Clamp(req.NewStepDescription?.Trim() ?? "", 1000),
                "À faire",
                checks));
        }
        else if (items.Count > 0)
        {
            var target = !string.IsNullOrWhiteSpace(req.TargetStepId)
                ? steps.FirstOrDefault(s => string.Equals(s.Id, req.TargetStepId.Trim(), StringComparison.OrdinalIgnoreCase))
                : !string.IsNullOrWhiteSpace(req.TargetStepTitle)
                    ? steps.FirstOrDefault(s => s.Title.Contains(req.TargetStepTitle.Trim(), StringComparison.OrdinalIgnoreCase))
                    : null;

            target ??= steps.OrderBy(s => s.Order).FirstOrDefault(s => string.Equals(s.Status, "En cours", StringComparison.OrdinalIgnoreCase))
                ?? steps.OrderBy(s => s.Order).FirstOrDefault(s => !string.Equals(s.Status, "Terminé", StringComparison.OrdinalIgnoreCase))
                ?? steps.FirstOrDefault();

            if (target is null)
            {
                steps.Add(new ProjectStepDto(
                    $"step-{Guid.NewGuid():N}"[..10],
                    1,
                    Clamp(req.TargetStepTitle?.Trim() is { Length: > 0 } t ? t : "Plan d'action", 160),
                    "",
                    "En cours",
                    items.Select(label => new ProjectChecklistItemDto($"chk-{Guid.NewGuid():N}"[..10], label, false)).ToList()));
            }
            else
            {
                var existingLabels = target.Checklist.Select(c => c.Label).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var mergedChecks = target.Checklist.ToList();
                foreach (var label in items)
                {
                    if (existingLabels.Add(label))
                        mergedChecks.Add(new ProjectChecklistItemDto($"chk-{Guid.NewGuid():N}"[..10], label, false));
                }
                steps = steps.Select(s => s.Id == target.Id ? s with { Checklist = mergedChecks } : s).ToList();
            }
        }

        var updated = project with { Steps = steps, UpdatedAt = DateTime.UtcNow };
        var projects = state.Projects.Select(p => p.Id == updated.Id ? updated : p).ToList();
        return (Sanitize(state with { Projects = projects }), updated);
    }

    public static (StudyStudioStateDto State, StudyProjectDto? Project) AppendJournal(
        StudyStudioStateDto current,
        string projectId,
        AddProjectJournalRequest req)
    {
        var state = Sanitize(current);
        var project = FindProject(state.Projects, projectId);
        if (project is null) return (state, null);

        var entry = new ProjectJournalEntryDto(
            $"jrn-{Guid.NewGuid():N}"[..10],
            Clamp(string.IsNullOrWhiteSpace(req.Title) ? "Observation" : req.Title.Trim(), 160),
            Clamp(req.Content?.Trim() ?? "", 8000),
            Clamp(string.IsNullOrWhiteSpace(req.Author) ? "Agent" : req.Author.Trim(), 80),
            DateTime.UtcNow);

        var journal = project.Journal.ToList();
        journal.Insert(0, entry);
        var updated = project with { Journal = journal, UpdatedAt = DateTime.UtcNow };
        var projects = state.Projects.Select(p => p.Id == updated.Id ? updated : p).ToList();
        return (Sanitize(state with { Projects = projects }), updated);
    }

    public static (StudyStudioStateDto State, StudyProjectDto? Project, ProjectDeliverableDto? Deliverable) UpsertDeliverable(
        StudyStudioStateDto current,
        string projectId,
        UpsertProjectDeliverableRequest req)
    {
        var state = Sanitize(current);
        var project = FindProject(state.Projects, projectId);
        if (project is null) return (state, null, null);

        var now = DateTime.UtcNow;
        var delId = string.IsNullOrWhiteSpace(req.Id) ? $"del-{Guid.NewGuid():N}"[..10] : Clamp(req.Id.Trim(), 64);
        var deliverable = new ProjectDeliverableDto(
            delId,
            Clamp(string.IsNullOrWhiteSpace(req.Title) ? "Documentation" : req.Title.Trim(), 180),
            Clamp(string.IsNullOrWhiteSpace(req.Kind) ? "Documentation" : req.Kind.Trim(), 40),
            Clamp(string.IsNullOrWhiteSpace(req.Status) ? "Brouillon" : req.Status.Trim(), 40),
            Clamp(req.Content?.Trim() ?? "", 32000),
            now);

        var list = project.Deliverables.Where(d => !string.Equals(d.Id, deliverable.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        list.Insert(0, deliverable);
        var updated = project with { Deliverables = list, UpdatedAt = now };
        var projects = state.Projects.Select(p => p.Id == updated.Id ? updated : p).ToList();
        return (Sanitize(state with { Projects = projects }), updated, deliverable);
    }

    private static StudyProjectDto? FindProject(IReadOnlyList<StudyProjectDto> projects, string idOrTitle)
    {
        if (string.IsNullOrWhiteSpace(idOrTitle)) return projects.FirstOrDefault();
        var key = idOrTitle.Trim();
        return projects.FirstOrDefault(p => string.Equals(p.Id, key, StringComparison.OrdinalIgnoreCase))
            ?? projects.FirstOrDefault(p => p.Title.Contains(key, StringComparison.OrdinalIgnoreCase));
    }

    private static List<T> MergeById<T>(
        IReadOnlyList<T> server,
        IReadOnlyList<T> client,
        Func<T, string> getId,
        Func<T, DateTime> getUpdatedAt,
        int limit)
    {
        var map = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in server)
            map[getId(item)] = item;
        foreach (var item in client)
        {
            var id = getId(item);
            if (!map.TryGetValue(id, out var existing) || getUpdatedAt(item) >= getUpdatedAt(existing))
                map[id] = item;
        }
        return map.Values
            .OrderByDescending(getUpdatedAt)
            .Take(limit)
            .ToList();
    }

    private static DateTime EnsureUtc(DateTime dt) =>
        dt == default ? DateTime.UtcNow : dt.Kind == DateTimeKind.Utc ? dt : DateTime.SpecifyKind(dt, DateTimeKind.Utc);

    private static string Clamp(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private static string? TrimOrNull(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}
