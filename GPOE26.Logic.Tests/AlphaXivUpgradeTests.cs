using System.Text.Json;
using Chat.Endpoints;
using GPOE26.Agent.Abstractions;
using GPOE26.ApiService.Explorer;
using GPOE26.UI.Models;
using GPOE26.UI.Services.Offline;

namespace GPOE26.Logic.Tests;

public sealed class AlphaXivUpgradeTests
{
    [Fact]
    public void PaperContentService_validates_arxiv_ids_and_generates_bibtex()
    {
        Assert.True(PaperContentService.IsValidArxivId("2612.37755"));
        Assert.True(PaperContentService.IsValidArxivId("2401.00001v2"));
        Assert.True(PaperContentService.IsValidArxivId("hep-th/9901001"));
        Assert.False(PaperContentService.IsValidArxivId(""));
        Assert.False(PaperContentService.IsValidArxivId("../../../etc/passwd"));
        Assert.False(PaperContentService.IsValidArxivId("http://evil.example/pdf"));

        var bibtex = PaperContentService.BuildBibTeX(
            "2612.37755",
            "ConvNets Beat Transformers in Parameter-Matched Looped Vision Models",
            ["Chaohao Yang", "Jin Hong Moon", "Anand Bhattad"],
            new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero));

        Assert.Contains("@misc{yang2026convnets,", bibtex);
        Assert.Contains("author={Chaohao Yang and Jin Hong Moon and Anand Bhattad}", bibtex);
        Assert.Contains("eprint={2612.37755}", bibtex);
        Assert.Contains("https://arxiv.org/abs/2612.37755", bibtex);
    }

    [Fact]
    public void PaperContentService_extracts_toc_and_searches_full_text_beyond_abstract()
    {
        var pages = new List<string>
        {
            "Abstract\nWe introduce Looped ConvNeXt.\n1 Introduction\nConvolutions have local receptive fields.",
            "2 Related Work\nVision transformers and recurrent blocks.\n2.1 Contrastive Models\nCLIP and ALIGN.",
            "3 Method\nWe loop stages 3 and 4 four times using shared ConvNeXt V2 blocks with GRN.",
            "4 Evaluation\n4.1 ImageNet Results\nAt 10 GFLOPs our 12M model reaches 81.53% top-1 vs 79.50% for looped ViT.",
            "5 Limitations\nSequential looping increases latency on small batch sizes.\n6 Conclusion\nLooping matches global attention."
        };

        var sections = PaperContentService.ExtractSectionsFromPages(pages);
        Assert.Contains(sections, s => s.Number == "1" && s.Title.Contains("Introduction") && s.StartPage == 1);
        Assert.Contains(sections, s => s.Number == "2.1" && s.Title.Contains("Contrastive") && s.Level == 2 && s.StartPage == 2);
        Assert.Contains(sections, s => s.Number == "3" && s.Title.Contains("Method") && s.StartPage == 3);
        Assert.Contains(sections, s => s.Number == "4.1" && s.Title.Contains("ImageNet") && s.StartPage == 4);

        var hits = PaperContentService.SearchPassages(pages, "81.53% top-1 GFLOPs looped ViT");
        Assert.Contains(hits, h => h.PageNumber == 4 && h.Excerpt.Contains("81.53%"));

        var methodSection = PaperContentService.ReadSection(sections, pages, "3");
        Assert.NotNull(methodSection);
        Assert.Contains("GRN", methodSection);
        Assert.Contains("[p. 3]", methodSection);
    }

    [Fact]
    public void PaperAssistantEndpoints_selects_relevant_pages_and_extracts_page_citations()
    {
        var pages = Enumerable.Range(1, 12)
            .Select(i => $"[p. {i}]\n" + (i == 9
                ? "Ablation study: removing weight tying drops ImageNet accuracy from 81.53% to 78.10% and doubles parameters."
                : new string('a', 2600) + $" generic content page {i}."))
            .ToArray();
        var fullText = string.Join("\n\n", pages);

        var selected = PaperAssistantEndpoints.SelectRelevantFullText(fullText, "What happens when removing weight tying in the ablation?", null, maxChars: 9000);
        Assert.Contains("[p. 9]", selected);
        Assert.Contains("78.10%", selected);

        var cited = PaperAssistantEndpoints.ExtractCitedPages("Selon la méthode [p3], les ablations [p. 9] confirment le gain [p3] et la conclusion [p12].");
        Assert.Equal([3, 9, 12], cited);
    }

    [Fact]
    public void AgentProfileCatalog_registers_paper_assistant_with_full_text_tools()
    {
        var catalog = AgentProfileCatalog.CreateDefault();
        Assert.True(catalog.TryGet(AgentProfileIds.PaperAssistant, out var profile));
        Assert.Contains(AgentToolNames.PaperReadSection, profile.AllowedToolNames);
        Assert.Contains(AgentToolNames.PaperSearch, profile.AllowedToolNames);
        Assert.Contains(AgentToolNames.PaperCompare, profile.AllowedToolNames);
        Assert.Contains(AgentToolNames.ResearcherProfile, profile.AllowedToolNames);
        Assert.Contains("Ne te limite JAMAIS à résumer l'abstract", profile.Instructions);
    }

    [Fact]
    public void ResearcherProfileService_parses_openalex_authors_works_and_builds_scholar_link()
    {
        const string searchJson = """
        {
          "results": [
            {
              "id": "https://openalex.org/A5086198262",
              "display_name": "Yoshua Bengio",
              "orcid": "https://orcid.org/0000-0002-9322-3515",
              "works_count": 920,
              "cited_by_count": 780000,
              "summary_stats": { "h_index": 215 },
              "last_known_institutions": [
                { "display_name": "Mila - Quebec AI Institute", "country_code": "CA" }
              ],
              "topics": [
                { "display_name": "Deep Learning" },
                { "display_name": "Representation Learning" }
              ]
            }
          ]
        }
        """;

        const string worksJson = """
        {
          "results": [
            {
              "display_name": "GFlowNet Foundations",
              "publication_year": 2023,
              "cited_by_count": 412,
              "primary_location": {
                "landing_page_url": "https://arxiv.org/abs/2111.09266",
                "source": { "display_name": "JMLR" }
              },
              "locations": [
                { "landing_page_url": "https://arxiv.org/abs/2111.09266" }
              ],
              "authorships": [
                { "author": { "display_name": "Yoshua Bengio" } },
                { "author": { "display_name": "Salem Lahlou" } }
              ]
            }
          ]
        }
        """;

        using var searchDoc = JsonDocument.Parse(searchJson);
        var summaries = ResearcherProfileService.ParseAuthorSearchResults(searchDoc.RootElement);
        var bengio = Assert.Single(summaries);
        Assert.Equal("A5086198262", bengio.Id);
        Assert.Equal("Yoshua Bengio", bengio.Name);
        Assert.Equal("Mila - Quebec AI Institute", bengio.Affiliation);
        Assert.Equal(215, bengio.HIndex);
        Assert.True(bengio.Verified);
        Assert.Contains("scholar.google.com", bengio.GoogleScholarUrl);

        using var worksDoc = JsonDocument.Parse(worksJson);
        var works = ResearcherProfileService.ParseAuthorWorks(worksDoc.RootElement);
        var work = Assert.Single(works);
        Assert.Equal("2111.09266", work.ArxivId);
        Assert.Equal("JMLR", work.Venue);

        var authorEl = searchDoc.RootElement.GetProperty("results")[0];
        var profile = ResearcherProfileService.ParseAuthorProfile(authorEl, works);
        Assert.NotNull(profile);
        Assert.Equal("CA", profile.CountryCode);
        Assert.Contains("Deep Learning", profile.Topics);
        Assert.Single(profile.RecentWorks);
    }

    [Fact]
    public void DesktopOfflinePages_renders_alphaxiv_discover_article_researcher_and_assistant_cards()
    {
        var paper = new ExplorerPaper(
            "2612.27153",
            "SSUP3R: Geometric 3D Vision That Surpasses Its Supervision",
            ["Junyu Xie", "Tengda Han", "Viorica Patraucean"],
            "We present a new 3D reconstruction method.",
            new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.Zero),
            "https://arxiv.org/abs/2612.27153");

        var researchers = new List<ResearcherSummary>
        {
            new("A5086198262", "Yoshua Bengio", "Mila", null, 215, 780000, 920, true, "https://scholar.google.com/scholar?q=Yoshua+Bengio")
        };

        var discoverHtml = DesktopOfflinePages.Discover(
            "3D vision",
            "for-you",
            new ExplorerSearchResult([paper], "for-you", null, new Dictionary<string, string>()),
            new Dictionary<string, OfflineArticleEntry>(),
            isOnline: true,
            suggestedResearchers: researchers);
        Assert.Contains("Chercheurs à suivre", discoverHtml);
        Assert.Contains("Yoshua Bengio", discoverHtml);
        Assert.Contains("researcher-open", discoverHtml);

        var detail = new PaperDetail(
            paper.Id, "v1", ["v1"], paper.Title, paper.Authors,
            [new PaperAuthor("Junyu Xie", "A1", "DeepMind", null, "https://scholar.google.com", true)],
            paper.Abstract, paper.PublishedAt, paper.Url, "https://arxiv.org/pdf/2612.27153.pdf", null,
            ["cs.CV"], "@misc{xie2026ssup3r, title={SSUP3R}}", 18, 177, true,
            [new PaperSection("s1", "1", "Introduction", 1, 1), new PaperSection("s2", "3", "Method", 1, 4)],
            []);
        var overview = new PaperOverview(paper.Id, "fr", "## Comment la géométrie devient un enseignant\nAnalyse détaillée [p4].", true, DateTimeOffset.UtcNow, []);
        var entry = new OfflineArticleEntry(paper, null, true, null, null, 4096, DateTime.UtcNow, DateTime.UtcNow, detail, overview, "[p. 4]\nMethod text");

        var readerHtml = DesktopOfflinePages.ArticleReader(entry, isOnline: true, downloadingPdf: false);
        Assert.Contains("AI OVERVIEW", readerHtml);
        Assert.Contains("BIBTEX", readerHtml);
        Assert.Contains("article-pdf-page", readerHtml);
        Assert.Contains("article-ask-agent", readerHtml);

        var emptyCardsHtml = System.Net.WebUtility.HtmlDecode(DesktopOfflinePages.AssistantEmptyCards(paper.Id, paper.Title));
        Assert.Contains("Transformez ce document en liste de contrôle pour la reproduction", emptyCardsHtml);
        Assert.Contains("Quelles hypothèses pourraient sortir de ces benchmarks ?", emptyCardsHtml);
        Assert.Contains("Comparez cela avec l'approche concurrente la plus forte", emptyCardsHtml);
        Assert.Contains("Construis un parcours de lecture en cinq articles autour de ce travail", emptyCardsHtml);
    }
}
