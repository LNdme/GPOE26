using Chat.Endpoints;
using GPOE26.UI.Models;
using Xunit;

namespace GPOE26.Logic.Tests;

public sealed class StudyStudioPhase4Tests
{
    private const string SamplePaginatedText = """
        [p. 1]
        GPOE26 Guide Robotique - Chapitre 1: Asservissement PID et capteurs infrarouges.

        [p. 2]
        Chapitre 2: Calibration du pont diviseur 5V (R1=220 Ohm, R2=330 Ohm) et mesures temps reel.

        [p. 3]
        Chapitre 3: Protocole de validation thermique et journal de mesures.
        """;

    [Fact]
    public void StudyDocumentPages_ParsePages_SplitsMarkersAndCountsWords()
    {
        var pages = StudyDocumentPages.ParsePages(SamplePaginatedText);

        Assert.Equal(3, pages.Count);
        Assert.Equal(1, pages[0].Number);
        Assert.Contains("Asservissement PID", pages[0].Text);
        Assert.True(pages[0].WordCount >= 8);

        Assert.Equal(2, pages[1].Number);
        Assert.Contains("R1=220 Ohm", pages[1].Text);

        Assert.Equal(3, pages[2].Number);
        Assert.Contains("validation thermique", pages[2].Text);
    }

    [Fact]
    public void StudyDocumentPages_ParsePages_HandlesPlainTextAndEmpty()
    {
        Assert.Empty(StudyDocumentPages.ParsePages("   "));

        var single = StudyDocumentPages.ParsePages("Texte brut sans marqueur de page.");
        Assert.Single(single);
        Assert.Equal(1, single[0].Number);
        Assert.Equal("Texte brut sans marqueur de page.", single[0].Text);
    }

    [Fact]
    public void StudyDocumentPages_ExtractCitedPages_DeduplicatesSortsAndClamps()
    {
        var cited = StudyDocumentPages.ExtractCitedPages(
            "Voir [p. 3], puis [p.1] et à nouveau [p. 3], plus une page hors bornes [p. 9].",
            maxPage: 3);

        Assert.Equal([1, 3], cited);
    }

    [Fact]
    public void StudyDocumentPages_FindRelevantPages_RanksMatchingPageFirst()
    {
        var pages = StudyDocumentPages.ParsePages(SamplePaginatedText);

        var hits = StudyDocumentPages.FindRelevantPages(pages, "Quelles résistances R1 et R2 pour le pont diviseur ?", activePage: 1, maxResults: 2);

        Assert.NotEmpty(hits);
        Assert.Equal(2, hits[0].Number);
    }

    [Fact]
    public void ProjectAssistantParser_BuildFallbackDocumentAnswer_CitesExactMatchingPageAndProposesNote()
    {
        var req = new AskStudyDocumentRequest(
            DocumentTitle: "Guide Robotique PID",
            FileName: "guide-robotique.pdf",
            Collection: "Robotique",
            PageCount: 3,
            ExtractedText: SamplePaginatedText,
            Question: "Comment calibrer le pont diviseur 5V avec R1=220 Ohm ?",
            ActivePage: 1);

        var res = ProjectAssistantParser.BuildFallbackDocumentAnswer(req);

        Assert.True(res.UsedFallback);
        Assert.Contains(2, res.CitedPages);
        Assert.Contains("[p. 2]", res.Reply);
        Assert.Contains("R1=220 Ohm", res.Reply);
        Assert.NotNull(res.ProposedNote);
        Assert.Contains("guide-robotique.pdf", res.ProposedNote!.SourceRef);
        Assert.Contains("p. 2", res.ProposedNote.SourceRef);
    }

    [Fact]
    public void ProjectAssistantParser_ParseDocumentAnswer_ParsesStructuredJsonAndFiltersOutOfRangePages()
    {
        var req = new AskStudyDocumentRequest(
            DocumentTitle: "Guide Robotique PID",
            FileName: "guide-robotique.pdf",
            PageCount: 2,
            ExtractedText: SamplePaginatedText,
            Question: "Quel est le rôle de R1 et R2 ?");

        var raw = """
            ```json
            {
              "reply": "Le pont diviseur utilise R1=220 Ohm et R2=330 Ohm sur 5V [p. 2].",
              "citedPages": [2, 99],
              "proposedNote": {
                "title": "Pont diviseur 5V",
                "content": "- R1 = 220 Ohm, R2 = 330 Ohm [p. 2]",
                "status": "Synthèse",
                "sourceRef": "guide-robotique.pdf · p. 2"
              }
            }
            ```
            """;

        var res = ProjectAssistantParser.ParseDocumentAnswer(raw, req, "gpt-test");

        Assert.False(res.UsedFallback);
        Assert.Equal("gpt-test", res.Model);
        Assert.Equal([2], res.CitedPages);
        Assert.Contains("R1=220 Ohm", res.Reply);
        Assert.NotNull(res.ProposedNote);
        Assert.Equal("Pont diviseur 5V", res.ProposedNote!.Title);
        Assert.Equal("guide-robotique.pdf · p. 2", res.ProposedNote.SourceRef);
    }

    [Fact]
    public void ProjectAssistantParser_SelectRelevantWindow_FitsWithinBudgetAndPreservesRelevantPage()
    {
        var bigDoc = string.Join("\n\n", Enumerable.Range(1, 20).Select(i =>
            $"[p. {i}]\n" + (i == 14
                ? "Calibration critique du pont diviseur 5V avec R1=220 Ohm et R2=330 Ohm."
                : new string('a', 400))));

        var window = ProjectAssistantParser.SelectRelevantWindow(bigDoc, "pont diviseur R1=220", activePage: 1, maxChars: 1200);

        Assert.True(window.Length <= 1220);
        Assert.Contains("[p. 14]", window);
        Assert.Contains("R1=220 Ohm", window);
    }
}
