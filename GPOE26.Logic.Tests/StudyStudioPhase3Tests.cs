using System.Text;
using GPOE26.ApiService.Studio;
using GPOE26.UI.Models;
using GPOE26.UI.Services.Offline;
using Xunit;

namespace GPOE26.Logic.Tests;

public sealed class StudyStudioPhase3Tests
{
    [Fact]
    public void StudyDocumentExtractor_Extract_ValidMinimalMultiPagePdf_ReturnsPaginatedText()
    {
        var pdfBytes = BuildMinimalPdf("Page one introduction to robotics", "Page two PID control equations");

        var (ok, doc, error) = StudyDocumentExtractor.Extract("guide-robotique.pdf", pdfBytes);

        Assert.True(ok, error);
        Assert.NotNull(doc);
        Assert.Equal("PDF", doc!.Kind);
        Assert.Equal("application/pdf", doc.MimeType);
        Assert.Equal(2, doc.PageCount);
        Assert.Contains("[p. 1]", doc.ExtractedText);
        Assert.Contains("Page one introduction to robotics", doc.ExtractedText);
        Assert.Contains("[p. 2]", doc.ExtractedText);
        Assert.Contains("Page two PID control equations", doc.ExtractedText);
        Assert.Contains("2 pages", doc.MetaSummary);
    }

    [Fact]
    public void StudyDocumentExtractor_Extract_MarkdownLatexAndCodeFiles_ClassifyKindAndMime()
    {
        var md = StudyDocumentExtractor.Extract("notes.md", Encoding.UTF8.GetBytes("# Titre\nLigne 2"));
        Assert.True(md.Ok);
        Assert.Equal("DOC", md.Document!.Kind);
        Assert.Equal("text/markdown", md.Document.MimeType);
        Assert.Contains("[p. 1]", md.Document.ExtractedText);

        var tex = StudyDocumentExtractor.Extract("article.tex", Encoding.UTF8.GetBytes(@"\section{Intro}"));
        Assert.True(tex.Ok);
        Assert.Equal("ARTICLE", tex.Document!.Kind);

        var py = StudyDocumentExtractor.Extract("controller.py", Encoding.UTF8.GetBytes("def step(e): return 0.5 * e"));
        Assert.True(py.Ok);
        Assert.Equal("CODE", py.Document!.Kind);
        Assert.Equal("text/plain", py.Document.MimeType);
    }

    [Fact]
    public void StudyDocumentExtractor_Extract_RejectsInvalidPdfUnsupportedAndOversize()
    {
        var fakePdf = StudyDocumentExtractor.Extract("fake.pdf", Encoding.UTF8.GetBytes("not a pdf"));
        Assert.False(fakePdf.Ok);
        Assert.NotNull(fakePdf.Error);

        var exe = StudyDocumentExtractor.Extract("virus.exe", [0x4D, 0x5A, 0x90, 0x00]);
        Assert.False(exe.Ok);
        Assert.False(StudyDocumentExtractor.IsSupportedFileName("virus.exe"));

        var empty = StudyDocumentExtractor.Extract("empty.md", []);
        Assert.False(empty.Ok);

        var huge = new byte[StudyDocumentExtractor.MaxUploadBytes + 1];
        var tooBig = StudyDocumentExtractor.Extract("big.txt", huge);
        Assert.False(tooBig.Ok);
    }

    [Fact]
    public void DeliverableExporter_CreateTemplate_SupportsAllFourKindsAndSimulationBlock()
    {
        var project = StudyStudioSnapshot.CreateDefault(isWindows: false).Projects[0];

        var manuscript = DeliverableExporter.CreateTemplate(project, "Manuscrit");
        Assert.Equal("Manuscrit", manuscript.Kind);
        Assert.Contains("## Résumé", manuscript.Content);
        Assert.Contains("## Références", manuscript.Content);

        var doc = DeliverableExporter.CreateTemplate(project, "Documentation");
        Assert.Equal("Documentation", doc.Kind);
        Assert.Contains("Cahier des charges", doc.Content);

        var code = DeliverableExporter.CreateTemplate(project, "Code");
        Assert.Equal("Code", code.Kind);
        Assert.Contains("```python", code.Content);

        var schema = DeliverableExporter.CreateTemplate(project, "Schéma");
        Assert.Equal("Schéma", schema.Kind);
        Assert.Contains("```simulation", schema.Content);
        Assert.Contains("dc-circuit", schema.Content);
    }

    [Fact]
    public void DeliverableExporter_ExportsMarkdownLatexAndSafeStandaloneHtml()
    {
        var project = StudyStudioSnapshot.CreateDefault(isWindows: false).Projects[0] with
        {
            Sources = [new ProjectSource("s1", "Attention & Control", "Article", "p. 4", null)]
        };
        var deliverable = new ProjectDeliverable(
            "del-1",
            "Rapport <script>alert(1)</script> & Analyse",
            "Manuscrit",
            "En relecture",
            """
            # Introduction

            ## Formulation
            L'énergie vaut $E = mc^2$ avec **précision** à 5%.

            - Premier point & test
            - Deuxième point

            ```python
            print("ok")
            ```
            """,
            new DateTime(2026, 12, 27, 10, 0, 0, DateTimeKind.Utc));

        var md = DeliverableExporter.ToMarkdown(project, deliverable);
        Assert.StartsWith("---", md);
        Assert.Contains("status: \"En relecture\"", md);
        Assert.Contains("L'énergie vaut $E = mc^2$", md);

        var tex = DeliverableExporter.ToLatex(project, deliverable);
        Assert.Contains(@"\documentclass[11pt,a4paper]{article}", tex);
        Assert.Contains(@"\section{Formulation}", tex);
        Assert.Contains("$E = mc^2$", tex);
        Assert.Contains(@"\textbf{précision}", tex);
        Assert.Contains(@"5\%", tex);
        Assert.Contains(@"\begin{itemize}", tex);
        Assert.Contains(@"\begin{verbatim}", tex);
        Assert.Contains(@"\begin{thebibliography}", tex);
        Assert.Contains(@"Attention \& Control", tex);
        Assert.Contains(@"\end{document}", tex);

        var html = DeliverableExporter.ToStandaloneHtml(project, deliverable);
        Assert.Contains("<!DOCTYPE html>", html);
        Assert.DoesNotContain("<script>alert(1)</script>", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
        Assert.Contains("Sources liées au projet", html);
    }

    [Fact]
    public void DeliverableExporter_ExportProjectBundleMarkdown_IncludesAllSections()
    {
        var snap = StudyStudioSnapshot.CreateDefault(isWindows: false);
        var project = snap.Projects[0] with
        {
            Journal = [new ProjectJournalEntry("j1", "Essai banc #1", "Latence 14 ms", "Vous", DateTime.UtcNow)],
            Deliverables = [DeliverableExporter.CreateTemplate(snap.Projects[0], "Documentation")]
        };
        var linkedNotes = snap.Notes.Where(n => n.LinkedProjectId == project.Id).ToList();

        var bundle = DeliverableExporter.ExportProjectBundleMarkdown(project, linkedNotes);
        Assert.Contains($"# Dossier projet — {project.Title}", bundle);
        Assert.Contains("## Plan de travail", bundle);
        Assert.Contains("## Journal d'essais et décisions", bundle);
        Assert.Contains("Essai banc #1", bundle);
        Assert.Contains("## Livrables", bundle);
        Assert.Contains("Documentation —", bundle);
    }

    [Fact]
    public void DeliverableExporter_Slugify_NormalizesAccentsAndSymbols()
    {
        Assert.Equal("schema-simulation-robot-2d", DeliverableExporter.Slugify("Schéma & Simulation — Robot 2D!"));
        Assert.Equal("livrable", DeliverableExporter.Slugify("   "));
    }

    [Fact]
    public void DesktopStudyPages_ProjectWorkshop_RendersPhase3UploadTemplatesAndExports()
    {
        var snap = StudyStudioSnapshot.CreateDefault(isWindows: true);
        var project = snap.Projects[0];
        var del = DeliverableExporter.CreateTemplate(project, "Manuscrit");
        project = project with { Deliverables = [del] };

        var sourcesHtml = DesktopStudyPages.ProjectWorkshop(snap, project, "Sources", "Fichier importé.");
        Assert.Contains("data-action=\"project-upload-source\"", sourcesHtml);
        Assert.Contains("data-action=\"project-export\"", sourcesHtml);
        Assert.Contains("Fichier importé.", System.Net.WebUtility.HtmlDecode(sourcesHtml));

        var delHtml = DesktopStudyPages.ProjectWorkshop(snap, project, "Livrables");
        var decodedDelHtml = System.Net.WebUtility.HtmlDecode(delHtml);
        Assert.Contains($"data-action=\"deliverable-template\" data-value=\"{project.Id}|Manuscrit\"", decodedDelHtml);
        Assert.Contains($"data-action=\"deliverable-template\" data-value=\"{project.Id}|Schéma\"", decodedDelHtml);
        Assert.Contains("data-action=\"deliverable-add\"", decodedDelHtml);
        Assert.Contains($"data-action=\"deliverable-export\" data-value=\"{project.Id}|{del.Id}|md\"", decodedDelHtml);
        Assert.Contains($"data-action=\"deliverable-export\" data-value=\"{project.Id}|{del.Id}|tex\"", decodedDelHtml);
        Assert.Contains($"data-action=\"deliverable-export\" data-value=\"{project.Id}|{del.Id}|html\"", decodedDelHtml);
    }

    /// <summary>Construit un PDF 1.4 minimal valide avec table xref exacte (ASCII Helvetica) pour tester PdfPig.</summary>
    private static byte[] BuildMinimalPdf(params string[] pageTexts)
    {
        var sb = new StringBuilder();
        var offsets = new List<int>();
        sb.Append("%PDF-1.4\n");

        void AddObj(int id, string body)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(sb.ToString()));
            sb.Append($"{id} 0 obj\n{body}\nendobj\n");
        }

        // 1: Catalog, 2: Pages, 3: Font Helvetica, then pairs of (Page, ContentStream)
        AddObj(1, "<< /Type /Catalog /Pages 2 0 R >>");

        var kids = new StringBuilder();
        for (var i = 0; i < pageTexts.Length; i++)
        {
            var pageObjId = 4 + i * 2;
            if (i > 0) kids.Append(' ');
            kids.Append($"{pageObjId} 0 R");
        }
        AddObj(2, $"<< /Type /Pages /Kids [{kids}] /Count {pageTexts.Length} >>");
        AddObj(3, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");

        for (var i = 0; i < pageTexts.Length; i++)
        {
            var pageObjId = 4 + i * 2;
            var contentObjId = pageObjId + 1;
            var escaped = pageTexts[i].Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
            var stream = $"BT /F1 12 Tf 72 720 Td ({escaped}) Tj ET";
            AddObj(pageObjId, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents {contentObjId} 0 R >>");
            AddObj(contentObjId, $"<< /Length {Encoding.ASCII.GetByteCount(stream)} >>\nstream\n{stream}\nendstream");
        }

        var xrefOffset = Encoding.ASCII.GetByteCount(sb.ToString());
        sb.Append($"xref\n0 {offsets.Count + 1}\n");
        sb.Append("0000000000 65535 f \n");
        foreach (var off in offsets)
            sb.Append($"{off:D10} 00000 n \n");

        sb.Append($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }
}
