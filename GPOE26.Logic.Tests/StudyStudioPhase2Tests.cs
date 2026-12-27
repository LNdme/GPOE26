using System.Security.Claims;
using System.Text.Json;
using Chat.Endpoints;
using Chat.Service;
using GPOE26.Agent.Abstractions;
using GPOE26.ApiService.Studio;
using GPOE26.UI.Models;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace GPOE26.Logic.Tests;

public sealed class StudyStudioPhase2Tests
{
    [Fact]
    public void StudyStudioContracts_RoundTripLosslesslyWithUiSnapshot()
    {
        var uiSnap = StudyStudioSnapshot.CreateDefault(isWindows: true);
        var uiJson = JsonSerializer.Serialize(uiSnap, StudyStudioLogic.Json);

        var serverState = StudyStudioLogic.Deserialize(uiJson);
        Assert.Equal(uiSnap.Notebooks.Count, serverState.Notebooks.Count);
        Assert.Equal(uiSnap.Notes.Count, serverState.Notes.Count);
        Assert.Equal(uiSnap.Projects.Count, serverState.Projects.Count);
        Assert.Equal(uiSnap.LibraryItems.Count, serverState.LibraryItems.Count);
        Assert.Equal(uiSnap.LibraryItems[0].Status, serverState.LibraryItems[0].Status);
        Assert.Equal(uiSnap.LibraryItems[0].Meta, serverState.LibraryItems[0].Meta);

        var backToUi = JsonSerializer.Deserialize<StudyStudioSnapshot>(
            StudyStudioLogic.Serialize(serverState),
            StudyStudioLogic.Json);
        Assert.NotNull(backToUi);
        Assert.Equal(uiSnap.Projects[0].Steps.Count, backToUi!.Projects[0].Steps.Count);
        Assert.Equal(uiSnap.LibraryItems[0].Status, backToUi.LibraryItems[0].Status);
    }

    [Fact]
    public void StudyStudioLogic_Merge_CombinesOfflineAndWebChangesWithoutDataLoss()
    {
        var t0 = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        var server = new StudyStudioStateDto(
            new StudyUiPreferencesDto("light", "default", "compact", 100, "original", "ask"),
            [new StudyNotebookDto("nb-1", "Vision 3D", null, t0)],
            [
                new StudyNoteDto("note-shared", "nb-1", "Version serveur", "Contenu ancien", "Enregistrée", null, null, null, null, false, t0),
                new StudyNoteDto("note-web", "nb-1", "Note créée sur Web", "Synthèse Web", "Enregistrée", null, null, null, null, false, t0.AddMinutes(5))
            ],
            [], [], []);

        var client = new StudyStudioStateDto(
            new StudyUiPreferencesDto("dark", "geist", "compact", 100, "original", "auto"),
            [new StudyNotebookDto("nb-1", "Vision 3D", null, t0)],
            [
                new StudyNoteDto("note-shared", "nb-1", "Version Windows plus récente", "Contenu mis à jour", "Synthèse", null, null, null, null, false, t0.AddMinutes(10)),
                new StudyNoteDto("note-win", "nb-1", "Note hors ligne Windows", "Capture locale", "Enregistrée", null, null, null, null, false, t0.AddMinutes(8))
            ],
            [], [], []);

        var merged = StudyStudioLogic.Merge(server, client);
        Assert.Equal(3, merged.Notes.Count);
        Assert.Contains(merged.Notes, n => n.Id == "note-web");
        Assert.Contains(merged.Notes, n => n.Id == "note-win");
        Assert.Equal("Version Windows plus récente", merged.Notes.First(n => n.Id == "note-shared").Title);
        Assert.Equal("auto", merged.Preferences.AgentNoteProposals);
    }

    [Fact]
    public void StudyStudioSnapshot_MergeWithRemote_PreservesPlatformThemeAndFont()
    {
        var winLocal = StudyStudioSnapshot.CreateDefault(isWindows: true);
        var webRemote = StudyStudioSnapshot.CreateDefault(isWindows: false) with
        {
            Preferences = UiPreferences.WebDefault with { Theme = "light", Font = "default", AgentNoteProposals = "auto" },
            Notes =
            [
                new StudyNote("note-from-web", "nb-vision-3d", "Note Web synchronisée", "Points clés", "Synthèse", null, "arXiv:2612.37755", null, null, true, DateTime.UtcNow.AddMinutes(5)),
                .. StudyStudioSnapshot.CreateDefault(isWindows: false).Notes
            ]
        };

        var merged = winLocal.MergeWithRemote(webRemote, isWindows: true);

        // Windows conserve OpenCode Sombre et Geist, tout en récupérant la note Web et le réglage d'agent partagé
        Assert.Equal("dark", merged.Preferences.Theme);
        Assert.Equal("geist", merged.Preferences.Font);
        Assert.Equal("auto", merged.Preferences.AgentNoteProposals);
        Assert.Contains(merged.Notes, n => n.Id == "note-from-web");

        // Sur un nouvel appareil sans cache local, AdoptRemote remplace les exemples locaux sans perdre OpenCode Sombre
        var adopted = winLocal.AdoptRemote(webRemote, isWindows: true);
        Assert.Equal("dark", adopted.Preferences.Theme);
        Assert.Equal("geist", adopted.Preferences.Font);
        Assert.Equal(webRemote.Notes.Count, adopted.Notes.Count);
        Assert.False(adopted.HasNewerLocalContent(webRemote));

        var editedLocally = adopted with
        {
            Notes = [adopted.Notes[0] with { UpdatedAt = adopted.Notes[0].UpdatedAt.AddMinutes(3) }, .. adopted.Notes.Skip(1)]
        };
        Assert.True(editedLocally.HasNewerLocalContent(webRemote));
    }

    [Fact]
    public void StudyStudioLogic_AtomicMutations_UpdateNotesPlanJournalAndDeliverables()
    {
        var baseJson = JsonSerializer.Serialize(StudyStudioSnapshot.CreateDefault(isWindows: false), StudyStudioLogic.Json);
        var state = StudyStudioLogic.Deserialize(baseJson);

        var (afterNote, note) = StudyStudioLogic.UpsertNote(state, new UpsertStudyNoteRequest(
            Id: null,
            NotebookId: "nb-new",
            Title: "Notes circuit PID",
            Content: "- Vérifier la constante de temps RC\n- Mesurer le dépassement",
            Status: "Synthèse",
            SourceTitle: "Contrôle moteur",
            SourceRef: "p. 14",
            LinkedProjectId: "proj-scanner-3d",
            CreatedByAgent: true));

        Assert.Equal("Notes circuit PID", note.Title);
        Assert.True(note.CreatedByAgent);
        Assert.Contains(afterNote.Notebooks, nb => nb.Id == "nb-new");

        var (afterPlan, projAfterPlan) = StudyStudioLogic.AddProjectPlan(afterNote, "proj-scanner-3d", new AddProjectPlanRequest(
            TargetStepId: null,
            TargetStepTitle: "Capturer deux vues",
            NewStepTitle: null,
            NewStepDescription: null,
            ChecklistItems: ["Vérifier l'éclairage diffus", "Exporter les deux poses en PNG"]));

        Assert.NotNull(projAfterPlan);
        var step2 = projAfterPlan!.Steps.First(s => s.Title.Contains("Capturer deux vues"));
        Assert.Contains(step2.Checklist, c => c.Label == "Vérifier l'éclairage diffus");

        var (afterJournal, projAfterJournal) = StudyStudioLogic.AppendJournal(afterPlan, "proj-scanner-3d", new AddProjectJournalRequest(
            "Essai capteur #2",
            "Écart mesuré : 1.2 mm à 40 cm.",
            "Agent IA"));
        Assert.NotNull(projAfterJournal);
        Assert.Equal("Essai capteur #2", projAfterJournal!.Journal[0].Title);

        var (_, projAfterDel, del) = StudyStudioLogic.UpsertDeliverable(afterJournal, "proj-scanner-3d", new UpsertProjectDeliverableRequest(
            Id: null,
            Title: "Protocole de calibration optique",
            Kind: "Documentation",
            Status: "Brouillon",
            Content: "# Calibration\n1. Placer la mire à 40 cm."));
        Assert.NotNull(projAfterDel);
        Assert.NotNull(del);
        Assert.Contains(projAfterDel!.Deliverables, d => d.Title == "Protocole de calibration optique");
    }

    [Fact]
    public void ProjectAssistantParser_ParsesFencedJsonAndBuildsFallback()
    {
        var req = new ProjectAssistRequest(
            "proj-robot",
            "Bras robotique 4 axes",
            "Robotique",
            "Prototype",
            "Concevoir et documenter un bras robotique commandé par cinématique inverse.",
            "Valider la carte d'alimentation",
            "Propose un plan de documentation technique et une checklist.",
            [new ProjectStepContextDto(1, "Carte d'alimentation", "En cours")],
            [new ProjectNoteContextDto("Régulateur buck", "Limiter le ripple sous 50 mV", "Datasheet p. 8")]);

        var fenced = """
            Voici la réponse :
            ```json
            {
              "reply": "Commencez par mesurer la chute de tension sous charge avant d'alimenter les servomoteurs.",
              "proposal": {
                "targetStepTitle": "Étape 01",
                "title": "Validation alimentation 5V/12V",
                "items": ["Mesurer la tension à vide", "Tester un pic de 3 A pendant 10 s", "Vérifier la température du régulateur"],
                "sourceNoteTitle": "Régulateur buck",
                "isNewStep": false
              },
              "proposedNote": {
                "title": "Dimensionnement alimentation servos",
                "content": "- Prévoir une marge de 40 % sur le courant crête.",
                "status": "Synthèse",
                "sourceRef": "Datasheet p. 8"
              },
              "proposedDeliverable": {
                "title": "Documentation alimentation",
                "kind": "Documentation",
                "content": "# Alimentation\n- Rail 12V -> Buck 5V 5A"
              }
            }
            ```
            """;

        var parsed = ProjectAssistantParser.ParseProjectAssist(fenced, req, "test-model");
        Assert.False(parsed.UsedFallback);
        Assert.Equal("test-model", parsed.Model);
        Assert.NotNull(parsed.Proposal);
        Assert.Equal(3, parsed.Proposal!.Items.Count);
        Assert.NotNull(parsed.ProposedNote);
        Assert.Equal("Dimensionnement alimentation servos", parsed.ProposedNote!.Title);
        Assert.NotNull(parsed.ProposedDeliverable);
        Assert.Equal("Documentation", parsed.ProposedDeliverable!.Kind);

        var fallback = ProjectAssistantParser.BuildFallbackProjectAssist(req);
        Assert.True(fallback.UsedFallback);
        Assert.NotNull(fallback.ProposedDeliverable);
        Assert.Contains("Bras robotique 4 axes", fallback.ProposedDeliverable!.Content);
    }

    [Fact]
    public async Task TutorCourseToolExecutor_ExposesAndExecutesStudyToolsWithAuthentication()
    {
        var fakeBackend = new FakeStudyBackend();
        var userId = Guid.NewGuid();
        var http = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId.ToString())], "Bearer"))
            }
        };

        var executor = new TutorCourseToolExecutor(
            new TutorCourseToolContext(),
            http,
            studyStudio: fakeBackend);

        Assert.Contains(executor.Tools, t => t.Name == AgentToolNames.StudyReadContext);
        Assert.Contains(executor.Tools, t => t.Name == AgentToolNames.StudySaveNote);
        Assert.Contains(executor.Tools, t => t.Name == AgentToolNames.StudyUpdateProject);

        var readRes = await executor.ExecuteAsync(
            new AgentToolCall("c1", AgentToolNames.StudyReadContext, "{}"),
            TestContext.Current.CancellationToken);
        Assert.False(readRes.IsError);
        Assert.Contains("Scanner 3D", readRes.Content);

        var noteRes = await executor.ExecuteAsync(
            new AgentToolCall("c2", AgentToolNames.StudySaveNote, JsonSerializer.Serialize(new
            {
                title = "Théorème de Nyquist",
                content = "- Fréquence d'échantillonnage >= 2 f_max",
                sourceRef = "p. 4"
            })),
            TestContext.Current.CancellationToken);
        Assert.False(noteRes.IsError);
        Assert.Equal("Théorème de Nyquist", fakeBackend.LastSavedNote?.Title);

        var projRes = await executor.ExecuteAsync(
            new AgentToolCall("c3", AgentToolNames.StudyUpdateProject, JsonSerializer.Serialize(new
            {
                projectId = "proj-scanner-3d",
                action = "add_checklist",
                checklistItems = new[] { "Calibrer l'angle de prise de vue" }
            })),
            TestContext.Current.CancellationToken);
        Assert.False(projRes.IsError);
        Assert.Equal("add_checklist", fakeBackend.LastProjectUpdate?.Action);

        // Sans authentification, les outils d'étude doivent être refusés
        var anonExecutor = new TutorCourseToolExecutor(
            new TutorCourseToolContext(),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            studyStudio: fakeBackend);
        var denied = await anonExecutor.ExecuteAsync(
            new AgentToolCall("c4", AgentToolNames.StudyReadContext, "{}"),
            TestContext.Current.CancellationToken);
        Assert.True(denied.IsError);
    }

    [Fact]
    public void AgentProfileCatalog_ExposesStudyToolsOnCoreProfiles()
    {
        var catalog = AgentProfileCatalog.CreateDefault();
        foreach (var id in new[] { AgentProfileIds.Pedagogical, AgentProfileIds.SimulationAndCoding, AgentProfileIds.Research, AgentProfileIds.Personal, AgentProfileIds.PaperAssistant })
        {
            Assert.True(catalog.TryGet(id, out var profile));
            Assert.Contains(AgentToolNames.StudyReadContext, profile.AllowedToolNames);
            Assert.Contains(AgentToolNames.StudySaveNote, profile.AllowedToolNames);
            Assert.Contains(AgentToolNames.StudyUpdateProject, profile.AllowedToolNames);
        }
    }

    private sealed class FakeStudyBackend : IStudyStudioAgentBackend
    {
        public StudyNoteToolInput? LastSavedNote { get; private set; }
        public StudyProjectToolInput? LastProjectUpdate { get; private set; }

        public Task<StudyToolOutcome> ReadContextAsync(CancellationToken ct) =>
            Task.FromResult(new StudyToolOutcome(true, """{"notebooks":[],"notes":[],"projects":[{"id":"proj-scanner-3d","title":"Scanner 3D"}]}"""));

        public Task<StudyToolOutcome> SaveNoteAsync(StudyNoteToolInput input, CancellationToken ct)
        {
            LastSavedNote = input;
            return Task.FromResult(new StudyToolOutcome(true, JsonSerializer.Serialize(new { ok = true, title = input.Title })));
        }

        public Task<StudyToolOutcome> UpdateProjectAsync(StudyProjectToolInput input, CancellationToken ct)
        {
            LastProjectUpdate = input;
            return Task.FromResult(new StudyToolOutcome(true, JsonSerializer.Serialize(new { ok = true, action = input.Action })));
        }
    }
}
