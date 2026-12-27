using GPOE26.UI.Models;
using GPOE26.UI.Services.Offline;
using Xunit;

namespace GPOE26.Logic.Tests;

public sealed class StudyStudioTests
{
    [Fact]
    public void UiPreferences_Normalize_DefaultsAndBounds()
    {
        var web = new UiPreferences("invalid", "unknown", "huge", 250, "weird", "nope").Normalized(isWindows: false);
        Assert.Equal("light", web.Theme);
        Assert.Equal("default", web.Font);
        Assert.Equal("compact", web.Density);
        Assert.Equal(130, web.ReadingScale);
        Assert.Equal("original", web.PdfTypography);
        Assert.Equal("ask", web.AgentNoteProposals);

        var win = new UiPreferences("invalid", "unknown", "huge", 50, "adapted", "auto").Normalized(isWindows: true);
        Assert.Equal("dark", win.Theme);
        Assert.Equal("geist", win.Font);
        Assert.Equal("compact", win.Density);
        Assert.Equal(85, win.ReadingScale);
        Assert.Equal("adapted", win.PdfTypography);
        Assert.Equal("auto", win.AgentNoteProposals);
    }

    [Fact]
    public void DefaultSnapshot_ComputesProjectProgressAndExportsMarkdown()
    {
        var snap = StudyStudioSnapshot.CreateDefault(isWindows: true);
        Assert.NotEmpty(snap.Notebooks);
        Assert.NotEmpty(snap.Notes);
        Assert.NotEmpty(snap.Projects);

        var scanner = snap.Projects.First(p => p.Id == "proj-scanner-3d");
        Assert.Equal(1, scanner.CompletedSteps);
        Assert.Equal(4, scanner.TotalSteps);
        Assert.Equal(25, scanner.ProgressPercent);
        Assert.Equal("Capturer deux vues", scanner.NextStep?.Title);

        var md = snap.ExportNotesMarkdown();
        Assert.Contains("# Carnets d'étude — GPOE26", md);
        Assert.Contains("## Carnet : Vision 3D", md);
        Assert.Contains("Comprendre la boucle d'apprentissage", md);
        Assert.Contains("Scanner 3D de bureau", md);
    }

    [Fact]
    public void DesktopStudyPages_RenderAllViewsAndEscapeHtml()
    {
        var snap = StudyStudioSnapshot.CreateDefault(isWindows: true);
        var xssNote = snap.Notes[0] with { Title = "<script>alert(1)</script>Note sûre" };
        var safeSnap = snap with { Notes = [xssNote, .. snap.Notes.Skip(1)] };

        var homeHtml = DesktopStudyPages.Home(safeSnap, courseCount: 3, offlineCount: 2);
        Assert.Contains("Accueil", homeHtml);
        Assert.Contains("À faire ensuite", homeHtml);
        Assert.DoesNotContain("<script>", homeHtml);
        Assert.Contains("&lt;script&gt;", homeHtml);

        var notesHtml = DesktopStudyPages.Notes(safeSnap, safeSnap.Notebooks[0].Id, xssNote.Id);
        Assert.Contains("data-action=\"note-save\"", notesHtml);
        Assert.DoesNotContain("<script>", notesHtml);

        var projectsHtml = DesktopStudyPages.Projects(safeSnap, "proj-scanner-3d");
        Assert.Contains("Scanner 3D de bureau", projectsHtml);
        Assert.Contains("data-action=\"project-open\"", projectsHtml);

        var workshopHtml = DesktopStudyPages.ProjectWorkshop(safeSnap, safeSnap.Projects[0], "Plan");
        Assert.Contains("Plan de travail", workshopHtml);
        Assert.Contains("data-action=\"check-toggle\"", workshopHtml);

        var sessionsHtml = DesktopStudyPages.Sessions(safeSnap, safeSnap.Sessions[0].Id);
        Assert.Contains("Comprendre SSUP3R", sessionsHtml);
        Assert.Contains("data-action=\"session-save-note\"", sessionsHtml);

        var settingsHtml = DesktopStudyPages.Settings(UiPreferences.WindowsDefault, safeSnap.Notes.Count, safeSnap.Projects.Count);
        Assert.Contains("OpenCode Sombre", settingsHtml);
        Assert.Contains("Clair QM", settingsHtml);
        Assert.Contains("Cascadia Mono", settingsHtml);
        Assert.Contains("data-action=\"pref-font\"", settingsHtml);

        var sideNotesHtml = DesktopStudyPages.SideNotes(safeSnap, "SSUP3R", "arXiv:2612.37755");
        Assert.Contains("CARNET D'ÉTUDE", sideNotesHtml);
        Assert.Contains("data-action=\"side-note-add\"", sideNotesHtml);
    }

    [Fact]
    public void DesktopOfflinePages_ArticleReader_IncludesSaveToNotesAction()
    {
        var paper = new ExplorerPaper(
            "2612.37755",
            "SSUP3R <script>x</script>",
            ["A. Researcher"],
            "Self-supervised 3D reconstruction from two unposed views.",
            new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            "https://arxiv.org/abs/2612.37755",
            null);
        var entry = new OfflineArticleEntry(
            paper,
            null,
            true,
            null,
            null,
            1024,
            DateTime.UtcNow,
            DateTime.UtcNow);

        var html = DesktopOfflinePages.ArticleReader(entry, isOnline: true, downloadingPdf: false);
        Assert.Contains("data-action=\"article-add-note\"", html);
        Assert.Contains("data-value=\"2612.37755\"", html);
        Assert.DoesNotContain("<script>x</script>", html);
    }
}
