using System.Text;
using Cours.Model;
using Cours.Service;

namespace GPOE26.Logic.Tests;

public sealed class LivingContentAndIngestionTests
{
    [Theory]
    [InlineData("https://arxiv.org/abs/2401.12345v2", "https://arxiv.org/pdf/2401.12345v2.pdf")]
    [InlineData("https://arxiv.org/abs/hep-th/9901001", "https://arxiv.org/pdf/hep-th/9901001.pdf")]
    [InlineData("https://github.com/LNdme/GPOE26/blob/master/README.md", "https://raw.githubusercontent.com/LNdme/GPOE26/master/README.md")]
    [InlineData("https://github.com/org/repo/blob/main/notebooks/lab1.ipynb", "https://raw.githubusercontent.com/org/repo/main/notebooks/lab1.ipynb")]
    public void SafeWebFetcherNormalizesArxivAndGitHubLinks(string input, string expected)
    {
        var normalized = SafeWebFetcher.NormalizeShareLink(new Uri(input));

        Assert.Equal(expected, normalized.AbsoluteUri);
    }

    [Fact]
    public void AdvancedDocumentExtractorParsesJupyterNotebookWithCodeOutputsAndTitle()
    {
        var notebookJson = """
            {
              "nbformat": 4,
              "nbformat_minor": 5,
              "metadata": {
                "kernelspec": { "language": "python", "display_name": "Python 3" }
              },
              "cells": [
                {
                  "cell_type": "markdown",
                  "source": ["# Régression linéaire\n", "Étude sur un jeu de données synthétique."]
                },
                {
                  "cell_type": "code",
                  "source": ["import math\n", "print(round(math.pi, 3))"],
                  "outputs": [
                    { "output_type": "stream", "name": "stdout", "text": ["3.142\n"] }
                  ]
                },
                {
                  "cell_type": "code",
                  "source": ["1 / 0"],
                  "outputs": [
                    { "output_type": "error", "ename": "ZeroDivisionError", "evalue": "division by zero" }
                  ]
                }
              ]
            }
            """;

        var bytes = Encoding.UTF8.GetBytes(notebookJson);
        Assert.Equal("ipynb", AdvancedDocumentExtractor.DetectFormat("application/json", "demo.ipynb", null, bytes));
        Assert.Equal("ipynb", AdvancedDocumentExtractor.DetectFormat("text/plain", null, null, bytes));

        var extracted = AdvancedDocumentExtractor.ExtractJupyterNotebook(bytes, "fallback");

        Assert.Equal("Régression linéaire", extracted.Title);
        Assert.Equal("ipynb", extracted.SourceFormat);
        Assert.Contains("```python\nimport math\nprint(round(math.pi, 3))\n```", extracted.Markdown);
        Assert.Contains("3.142", extracted.Markdown);
        Assert.Contains("ZeroDivisionError: division by zero", extracted.Markdown);
    }

    [Fact]
    public void AdvancedDocumentExtractorCleansUtf8BomAndExtractsMarkdownHeading()
    {
        var raw = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("# Guide d'analyse\r\n\r\nContenu avec $E=mc^2$.")).ToArray();

        Assert.Equal("markdown", AdvancedDocumentExtractor.DetectFormat("text/markdown", "guide.md", null, raw));
        var doc = AdvancedDocumentExtractor.ExtractMarkdownOrText(raw, "fallback", isMarkdown: true);

        Assert.Equal("Guide d'analyse", doc.Title);
        Assert.StartsWith("# Guide d'analyse\n\nContenu", doc.Markdown);
    }

    [Fact]
    public void CourseVersionRulesBuildsSnapshotComputesDiffAndNormalizesColors()
    {
        var course = new Course
        {
            Title = "Thermodynamique",
            Subject = "Physique",
            Sections =
            [
                new CourseSection { Order = 1, Content = "## Second principe\nL'entropie augmente." },
                new CourseSection { Order = 0, Content = "## Premier principe\nL'énergie se conserve." }
            ]
        };

        var snapshot = CourseVersionRules.CreateSnapshot(course, 2, Guid.NewGuid(), "Ajout du second principe");

        Assert.Equal(2, snapshot.VersionNumber);
        Assert.Equal("## Premier principe\nL'énergie se conserve.\n\n## Second principe\nL'entropie augmente.", snapshot.SnapshotMarkdown);

        var diff = CourseVersionRules.ComputeDiff(
            "## Premier principe\nL'énergie se conserve.",
            snapshot.SnapshotMarkdown);

        Assert.Equal(2, diff.AddedLines);
        Assert.Equal(0, diff.RemovedLines);
        Assert.Contains("+ ## Second principe", diff.PreviewLines);

        Assert.Equal("blue", CourseVersionRules.NormalizeAnnotationColor(" BLUE "));
        Assert.Equal("yellow", CourseVersionRules.NormalizeAnnotationColor("purple-invalid"));
        Assert.Equal("yellow", CourseVersionRules.NormalizeAnnotationColor(null));
    }
}
