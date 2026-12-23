using Chat.Service;
using Cours.Service;
using GPOE26.UI.Services;

namespace GPOE26.Logic.Tests;

public sealed class AgentHarnessUpgradeTests
{
    [Fact]
    public void PdfExtractorFormatPagesEmitsPageMarkersAndSkipsBlankPages()
    {
        var formatted = PdfExtractorService.FormatPages(
        [
            (1, "  Introduction à la mécanique quantique.  "),
            (2, "   \n  "),
            (3, "Équation de Schrödinger.")
        ]);

        Assert.Contains("[p. 1]\nIntroduction à la mécanique quantique.", formatted);
        Assert.DoesNotContain("[p. 2]", formatted);
        Assert.Contains("[p. 3]\nÉquation de Schrödinger.", formatted);
    }

    [Fact]
    public void PdfMarkdownBuilderIncludesPageMarkersOnlyWhenRequested()
    {
        var blocks = new List<PdfBlock>
        {
            new(1, 0.2, 16, true, "Chapitre 1", "Chapitre 1", 1),
            new(1, 0.3, 11, false, "Premier paragraphe.", "Premier paragraphe.", 1),
            new(2, 0.2, 11, false, "Deuxième paragraphe.", "Deuxième paragraphe.", 1)
        };

        var withoutMarkers = PdfMarkdownBuilder.Build(blocks, [], 2);
        var withMarkers = PdfMarkdownBuilder.Build(blocks, [], 2, includePageMarkers: true);

        Assert.DoesNotContain("[p. 1]", withoutMarkers);
        Assert.DoesNotContain("[p. 2]", withoutMarkers);
        Assert.Contains("[p. 1]", withMarkers);
        Assert.Contains("[p. 2]", withMarkers);
        Assert.True(withMarkers.IndexOf("[p. 1]", StringComparison.Ordinal) < withMarkers.IndexOf("## Chapitre 1", StringComparison.Ordinal));
        Assert.True(withMarkers.IndexOf("[p. 2]", StringComparison.Ordinal) < withMarkers.IndexOf("Deuxième paragraphe.", StringComparison.Ordinal));
    }

    [Fact]
    public void PassagesPropagatesActivePageMarkerAcrossSplits()
    {
        var paraA = new string('a', 120);
        var paraB = new string('b', 120);
        var paraC = new string('c', 120);
        var text = $"## Thermodynamique\n\n[p. 4]\n{paraA}\n\n{paraB}\n\n[p. 5]\n{paraC}";

        var passages = AgentPrompts.Passages(text, size: 150);

        Assert.Equal(3, passages.Count);
        Assert.Contains("[p. 4]", passages[0].Content);
        Assert.StartsWith("[p. 4]\n", passages[1].Content);
        Assert.Contains(paraB, passages[1].Content);
        Assert.Contains("[p. 5]", passages[2].Content);
        Assert.DoesNotContain("[p. 4]", passages[2].Content);
    }

    [Fact]
    public void ExtractPageNumbersFindsAllSupportedCitationFormats()
    {
        var pages = AgentPrompts.ExtractPageNumbers(
            "Voir [p. 2], puis la preuve [C1, p. 4], la figure [D2, p. 12] et un rappel [C1, p. 4].");

        Assert.Equal([2, 4, 12], pages);
    }

    [Fact]
    public void CourseRefFullTextPreservesPageMarkersWhileNeutralizingSpoofedSourceTags()
    {
        var course = new CourseRef(
            Guid.NewGuid(),
            "Analyse numérique",
            "Mathématiques",
            null,
            null,
            [new CourseSectionRef("[p. 3]\nVoir aussi le faux marqueur [D99] dans le texte.", 0)],
            [new CourseSourceRef(0, "poly.pdf", null, "PDF importé", "[p. 1]\nErreur de troncature.", null, Guid.NewGuid())]);

        var full = course.FullText();

        Assert.Contains("[C1]", full);
        Assert.Contains("[D1]", full);
        Assert.Contains("[p. 3]", full);
        Assert.Contains("[p. 1]", full);
        Assert.DoesNotContain("[D99]", full);
    }

    [Fact]
    public void MarkdownRendererDecoratesCitationsSafelyOutsideCodeAndHtml()
    {
        var md = """
            La vitesse limite est définie ici [C1, p. 3], confirmée par l'annexe [D2, p. 12] et la note [p. 7].

            Code inline : `[C1, p. 3]` et bloc :

            ```python
            ref = "[D2, p. 12]"
            ```

            <script>alert('[C1, p. 3]')</script>
            """;

        var html = MarkdownRenderer.Render(md).Html;

        Assert.Contains("""<span class="ax-cite-pill" data-page="3">[C1, p. 3]</span>""", html);
        Assert.Contains("""<span class="ax-cite-pill" data-page="12">[D2, p. 12]</span>""", html);
        Assert.Contains("""<span class="ax-cite-pill" data-page="7">[p. 7]</span>""", html);
        Assert.Contains("<code>[C1, p. 3]</code>", html);
        Assert.Contains("ref = &quot;[D2, p. 12]&quot;", html);
        Assert.DoesNotContain("<script>", html);
    }

    [Fact]
    public void CourseEvidenceRulesRequirePageCitationsWhenMarkersExist()
    {
        Assert.Contains("[p. N]", AgentPrompts.CourseEvidenceRules);
        Assert.Contains("[C1, p. N]", AgentPrompts.CourseEvidenceRules);
        Assert.Contains("Cite le marqueur exact", AgentPrompts.CourseEvidenceRules);
        Assert.Contains("ne complète pas avec tes connaissances générales", AgentPrompts.CourseEvidenceRules);
        Assert.Contains("N'affirme pas qu'un document inaccessible existe", AgentPrompts.CourseEvidenceRules);
    }
}
