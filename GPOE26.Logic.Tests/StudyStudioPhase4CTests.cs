using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using GPOE26.UI.Models;
using GPOE26.UI.Services;
using Xunit;

namespace GPOE26.Logic.Tests;

public sealed class StudyStudioPhase4CTests
{
    private static readonly Regex SimFence = new(
        @"```simulation\s*\r?\n(.*?)\r?\n```",
        RegexOptions.Singleline | RegexOptions.Compiled);

    [Fact]
    public void DeliverableExporter_SchemaTemplate_EmitsCanonicalDcCircuitSimulationJson()
    {
        var snap = StudyStudioSnapshot.CreateDefault();
        var project = snap.Projects[0];

        var del = DeliverableExporter.CreateTemplate(project, "Schéma");
        var match = SimFence.Match(del.Content);

        Assert.True(match.Success, "Le modèle Schéma & Simulation doit contenir un bloc ```simulation.");
        using var doc = JsonDocument.Parse(match.Groups[1].Value.Trim());
        var root = doc.RootElement;
        Assert.Equal("dc-circuit", root.GetProperty("type").GetString());
        Assert.Equal("series", root.GetProperty("topology").GetString());
        Assert.Equal(2, root.GetProperty("branches").GetInt32());
        Assert.Equal(5, root.GetProperty("voltage").GetDouble());
        Assert.Equal(220, root.GetProperty("R1").GetDouble());
        Assert.Equal(330, root.GetProperty("R2").GetDouble());
    }

    [Fact]
    public void MarkdownRenderer_SimulationFence_EmitsLanguageSimulationCodeElementForMountLabs()
    {
        var snap = StudyStudioSnapshot.CreateDefault();
        var del = DeliverableExporter.CreateTemplate(snap.Projects[0], "Schéma");

        var rendered = MarkdownRenderer.Render(del.Content);

        Assert.Contains("<pre><code class=\"language-simulation\">", rendered.Html);
    }

    [Fact]
    public void SimulationCatalog_AllTypes_GenerateValidSimulationMarkdownBlocks()
    {
        Assert.Equal(5, SimulationCatalog.Types.Length);
        foreach (var simType in SimulationCatalog.Types)
        {
            var draft = SimulationCatalog.NewDraft(simType);
            var md = SimulationCatalog.ToMarkdown(simType, draft);
            var match = SimFence.Match(md);

            Assert.True(match.Success, $"Bloc ```simulation manquant pour {simType.Id}");
            using var doc = JsonDocument.Parse(match.Groups[1].Value.Trim());
            Assert.Equal(simType.Id, doc.RootElement.GetProperty("type").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("title").GetString()));
        }
    }

    [Fact]
    public void DeliverableExporter_ToStandaloneHtml_FormatsSimulationAsSpecificationCard()
    {
        var snap = StudyStudioSnapshot.CreateDefault();
        var project = snap.Projects[0];
        var del = DeliverableExporter.CreateTemplate(project, "Schéma");

        var html = DeliverableExporter.ToStandaloneHtml(project, del);
        var decoded = WebUtility.HtmlDecode(html);

        Assert.Contains("class=\"sim-card\"", html);
        Assert.Contains("SIMULATION · CIRCUIT ÉLECTRIQUE", decoded);
        Assert.Contains("Vérification pont diviseur 5 V", decoded);
        Assert.Contains("voltage = 5", decoded);
        Assert.Contains("R1 = 220", decoded);
        Assert.Contains("R2 = 330", decoded);
        Assert.DoesNotContain("class=\"language-simulation\"", html);
    }

    [Fact]
    public void DeliverableExporter_ToStandaloneHtml_PreservesInvalidSimulationJsonGracefully()
    {
        var snap = StudyStudioSnapshot.CreateDefault();
        var project = snap.Projects[0];
        var badDel = new ProjectDeliverable(
            "del-bad",
            "Test brut",
            "Schéma",
            "Brouillon",
            "```simulation\n{not-valid-json\n```",
            DateTime.UtcNow);

        var html = DeliverableExporter.ToStandaloneHtml(project, badDel);

        Assert.Contains("not-valid-json", html);
    }
}
