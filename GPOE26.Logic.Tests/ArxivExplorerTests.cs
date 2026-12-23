using System.Net;
using System.Text;
using System.Text.Json;
using GPOE26.ApiService.Explorer;
using Microsoft.Extensions.Options;

namespace GPOE26.Logic.Tests;

public class ArxivExplorerTests
{
    [Fact]
    public async Task Chronological_search_deduplicates_versions_and_never_calls_the_ranker()
    {
        var handler = new FeedHandler();
        var ranker = new RecordingRanker();
        var service = new ArxivExplorerService(new HttpClient(handler)
        {
            BaseAddress = new Uri("https://export.arxiv.org/")
        }, ranker);

        var result = await service.SearchAsync(Request("latest"), null, null, CancellationToken.None);

        Assert.Equal("latest", result.Mode);
        Assert.Equal(["2401.00002", "2401.00001"], result.Papers.Select(paper => paper.Id));
        var firstPaper = Assert.Single(result.Papers, paper => paper.Id == "2401.00001");
        Assert.Equal("A paper about waves", firstPaper.Title);
        Assert.Equal(["Ada Lovelace", "Alan Turing"], firstPaper.Authors);
        Assert.Equal("A real abstract.", firstPaper.Abstract);
        Assert.Equal(0, ranker.CallCount);
        Assert.Contains("quantum", handler.LastRequestUri);
    }

    [Fact]
    public async Task Personalized_search_uses_profile_signals_and_never_forwards_free_form_history()
    {
        var ranker = new RecordingRanker
        {
            Result = new ArxivRankResult(
                [new ArxivRankedPaper("invented-id", "fabricated"), new ArxivRankedPaper("2401.00001", "Correspond à votre objectif.")],
                null)
        };
        var service = CreateService(ranker);

        var context = RecommendationContext();
        var withoutOptIn = await service.SearchAsync(Request("recommended") with
        {
            UseHistory = false,
            History = ["private tutor conversation text"]
        }, context, null, CancellationToken.None);
        Assert.Empty(ranker.LastRequest!.History);
        Assert.Empty(ranker.LastRequest.Interactions!);
        Assert.Equal("Higher", ranker.LastRequest.Level);
        Assert.Equal("Higher", ranker.LastRequest.LevelBand);
        Assert.Equal(["article", "memoir"], ranker.LastRequest.DocumentTypes);
        Assert.Equal(["quantum physics"], ranker.LastRequest.Interests);
        Assert.Equal(["physics"], ranker.LastRequest.Subjects);
        Assert.Equal(2, withoutOptIn.Papers.Count);
        Assert.Equal("2401.00001", withoutOptIn.Papers[0].Id);
        Assert.DoesNotContain(withoutOptIn.Papers, paper => paper.Id == "invented-id");

        await service.SearchAsync(Request("recommended") with
        {
            UseHistory = true,
            History = ["private tutor conversation text"]
        }, context, null, CancellationToken.None);
        Assert.Empty(ranker.LastRequest!.History);
        Assert.Equal([new ArxivRecommendationInteraction("Arxiv", "2401.00001", "Viewed", null)],
            ranker.LastRequest.Interactions);
    }

    [Fact]
    public async Task Unavailable_ranker_returns_latest_results_with_an_explicit_notice()
    {
        var ranker = new RecordingRanker
        {
            Result = new ArxivRankResult(null, "Ranker unavailable.")
        };
        var service = CreateService(ranker);

        var result = await service.SearchAsync(Request("recommended"), RecommendationContext(), null, CancellationToken.None);

        Assert.Equal("latest", result.Mode);
        Assert.Equal(["2401.00002", "2401.00001"], result.Papers.Select(paper => paper.Id));
        Assert.Equal("Ranker unavailable.", result.Notice);
    }

    [Fact]
    public async Task Search_rejects_empty_or_overlong_queries()
    {
        var service = CreateService(new RecordingRanker());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SearchAsync(Request("latest") with { Query = " " }, null, null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SearchAsync(Request("latest") with { Query = new string('x', 201) }, null, null, CancellationToken.None));
    }

    [Fact]
    public async Task Recommended_search_without_authoritative_profile_falls_back_to_latest()
    {
        var ranker = new RecordingRanker();
        var service = CreateService(ranker);

        var result = await service.SearchAsync(
            Request("recommended"),
            null,
            "Le profil de recommandation est indisponible; affichage chronologique.",
            CancellationToken.None);

        Assert.Equal("latest", result.Mode);
        Assert.Equal("Le profil de recommandation est indisponible; affichage chronologique.", result.Notice);
        Assert.Equal(0, ranker.CallCount);
    }

    [Fact]
    public async Task Hosted_ranker_never_receives_legacy_free_form_history()
    {
        var handler = new CapturingHandler();
        var ranker = new HostedArxivRanker(
            new HttpClient(handler),
            Options.Create(new ArxivExplorerOptions
            {
                RankerHostedByGpoe = true,
                RankerLicenseVerified = true,
                RankerEndpoint = "https://ranker.example.test/rank"
            }));

        await ranker.RankAsync(new ArxivRankRequest(
            "quantum physics",
            "Higher",
            "Curiosity",
            ["physics"],
            true,
            ["private tutor conversation text"],
            [],
            "Higher",
            ["article"],
            ["quantum physics"],
            [new ArxivRecommendationInteraction("Arxiv", "2401.00001", "Viewed", null)]), CancellationToken.None);

        using var document = JsonDocument.Parse(handler.Body!);
        Assert.Empty(document.RootElement.GetProperty("history").EnumerateArray());
        Assert.DoesNotContain("private tutor conversation text", handler.Body, StringComparison.Ordinal);
        Assert.Contains("2401.00001", handler.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Hosted_ranker_receives_only_valid_explicit_arxiv_actions()
    {
        var handler = new CapturingHandler();
        var ranker = new HostedArxivRanker(
            new HttpClient(handler),
            Options.Create(new ArxivExplorerOptions
            {
                RankerHostedByGpoe = true,
                RankerLicenseVerified = true,
                RankerEndpoint = "https://ranker.example.test/rank"
            }));

        await ranker.RankAsync(new ArxivRankRequest(
            "quantum physics",
            "Higher",
            "Curiosity",
            ["physics"],
            true,
            ["private tutor conversation text"],
            [],
            Interactions:
            [
                new ArxivRecommendationInteraction("Arxiv", "2401.00001", "Viewed", null),
                new ArxivRecommendationInteraction("Other", "2401.00002", "Saved", null),
                new ArxivRecommendationInteraction("Arxiv", "2401.00003 extra", "Saved", null),
                new ArxivRecommendationInteraction("Arxiv", "2401.00004", "Delete", null),
                new ArxivRecommendationInteraction("Arxiv", "2401.00005", "Feedback", "FreeText")
            ]), CancellationToken.None);

        using var document = JsonDocument.Parse(handler.Body!);
        var interactions = document.RootElement.GetProperty("interactions").EnumerateArray().ToArray();
        Assert.Single(interactions);
        Assert.Equal("2401.00001", interactions[0].GetProperty("itemId").GetString());
        Assert.DoesNotContain("private tutor conversation text", handler.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Context_client_forwards_the_auth_token_and_current_consent_choice()
    {
        var handler = new ContextHandler();
        var provider = new ArxivRecommendationContextClient(new HttpClient(handler)
        {
            BaseAddress = new Uri("https://user.example.test/")
        });

        var result = await provider.GetAsync("verified-token", true, CancellationToken.None);

        Assert.NotNull(result.Context);
        Assert.Equal("Bearer", handler.AuthorizationScheme);
        Assert.Equal("verified-token", handler.AuthorizationParameter);
        Assert.Contains("includeHistory=true", handler.RequestUri);
    }

    private static ArxivExplorerService CreateService(IArxivRanker ranker) =>
        new(new HttpClient(new FeedHandler())
        {
            BaseAddress = new Uri("https://export.arxiv.org/")
        }, ranker);

    private static ArxivSearchRequest Request(string mode) =>
        new("quantum physics", mode, "Higher", "Curiosity", ["physics"], false, []);

    private static ArxivRecommendationContext RecommendationContext() =>
        new("Higher", "Higher", "Curiosity", ["physics"], ["article", "memoir"], ["quantum physics"],
            [new ArxivRecommendationInteraction("Arxiv", "2401.00001", "Viewed", null)]);

    private sealed class RecordingRanker : IArxivRanker
    {
        public ArxivRankResult Result { get; init; } = new(null, "unavailable");
        public int CallCount { get; private set; }
        public ArxivRankRequest? LastRequest { get; private set; }

        public Task<ArxivRankResult> RankAsync(ArxivRankRequest request, CancellationToken cancellationToken)
        {
            CallCount++;
            LastRequest = request;
            return Task.FromResult(Result);
        }
    }

    private sealed class FeedHandler : HttpMessageHandler
    {
        public string? LastRequestUri { get; private set; }
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            LastRequestUri = request.RequestUri?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Feed, Encoding.UTF8, "application/atom+xml")
            });
        }

        private const string Feed = """
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry>
                <id>https://arxiv.org/abs/2401.00001v2</id>
                <title> A paper
                  about waves </title>
                <author><name>Ada Lovelace</name></author>
                <author><name>Alan Turing</name></author>
                <summary>A real
                  abstract.</summary>
                <published>2024-01-03T00:00:00Z</published>
              </entry>
              <entry>
                <id>https://arxiv.org/abs/2401.00001v1</id>
                <title>Older version</title>
                <published>2024-01-02T00:00:00Z</published>
                <summary>Old abstract</summary>
              </entry>
              <entry>
                <id>https://arxiv.org/abs/2401.00002v1</id>
                <title>A paper about waves</title>
                <author><name>Grace Hopper</name></author>
                <summary>A wave abstract.</summary>
                <published>2024-01-04T00:00:00Z</published>
              </entry>
            </feed>
            """;
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class ContextHandler : HttpMessageHandler
    {
        public string? AuthorizationScheme { get; private set; }
        public string? AuthorizationParameter { get; private set; }
        public string? RequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            AuthorizationScheme = request.Headers.Authorization?.Scheme;
            AuthorizationParameter = request.Headers.Authorization?.Parameter;
            RequestUri = request.RequestUri?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"level":"Higher","levelBand":"Higher","goal":"Curiosity","subjects":[],"documentTypes":[],"interests":[],"interactions":[]}""",
                    Encoding.UTF8,
                    "application/json")
            });
        }
    }

    [Fact]
    public async Task SearchReusesCachedFeedWithinTtl()
    {
        var handler = new FeedHandler();
        var client = new HttpClient(handler) { BaseAddress = new Uri("https://export.arxiv.org/") };
        var cache = new ArxivFeedCache();
        var service = new ArxivExplorerService(client, new RecordingRanker(), cache);

        var first = await service.SearchAsync(new ArxivSearchRequest("waves", "latest", null, null, null, false, null, 20), null, null, CancellationToken.None);
        var second = await service.SearchAsync(new ArxivSearchRequest("waves", "latest", null, null, null, false, null, 20), null, null, CancellationToken.None);

        Assert.Equal(1, handler.CallCount);
        Assert.Equal(first.Papers.Count, second.Papers.Count);
    }

    [Fact]
    public void ExploreRateRuleProtectsSearchEndpoint()
    {
        var rule = GPOE26.ServiceDefaults.RateLimits.RateRules.Explore;
        Assert.Contains(rule, GPOE26.ServiceDefaults.RateLimits.RateRules.All);
        Assert.Matches(rule.Path, "/api/explore/search");
        Assert.Equal("POST", rule.Method);
    }
}
