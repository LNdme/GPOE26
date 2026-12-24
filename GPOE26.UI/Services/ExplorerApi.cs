using GPOE26.UI.Models;

namespace GPOE26.UI.Services;

public sealed class ExplorerApi(IHttpClientFactory factory, SessionState session)
    : ApiBase(factory, session, ApiClients.Site)
{
    public Task<ApiResult<ExplorerSearchResult>> SearchAsync(ExplorerSearchRequest request) =>
        PostAsync<ExplorerSearchResult>("/api/explore/search", request);

    public Task<ApiResult<PaperDetail>> GetPaperAsync(string paperId) =>
        GetAsync<PaperDetail>($"/api/explore/papers/{Uri.EscapeDataString(paperId)}");

    public Task<ApiResult<PaperFullText>> GetPaperContentAsync(string paperId) =>
        GetAsync<PaperFullText>($"/api/explore/papers/{Uri.EscapeDataString(paperId)}/content");

    public Task<ApiResult<PaperOverview>> GetPaperOverviewAsync(string paperId, string lang = "fr", bool refresh = false) =>
        GetAsync<PaperOverview>($"/api/explore/papers/{Uri.EscapeDataString(paperId)}/overview?lang={Uri.EscapeDataString(lang)}&refresh={refresh.ToString().ToLowerInvariant()}");

    public Task<ApiResult<List<ExplorerPaper>>> GetRelatedPapersAsync(string paperId) =>
        GetAsync<List<ExplorerPaper>>($"/api/explore/papers/{Uri.EscapeDataString(paperId)}/related");

    public Task<ApiResult<List<ResearcherSummary>>> GetSuggestedResearchersAsync() =>
        GetAsync<List<ResearcherSummary>>("/api/explore/researchers/suggested");

    public Task<ApiResult<List<ResearcherSummary>>> SearchResearchersAsync(string query) =>
        GetAsync<List<ResearcherSummary>>($"/api/explore/researchers/search?q={Uri.EscapeDataString(query ?? "")}");

    public Task<ApiResult<List<ResearcherSummary>>> GetFollowingResearchersAsync() =>
        GetAsync<List<ResearcherSummary>>("/api/explore/researchers/following");

    public Task<ApiResult<ResearcherProfile>> GetResearcherAsync(string idOrName) =>
        GetAsync<ResearcherProfile>($"/api/explore/researchers/{Uri.EscapeDataString(idOrName)}");

    public Task<ApiResult<FollowResearcherResult>> FollowResearcherAsync(string id, string name, string? affiliation = null, string? avatarUrl = null) =>
        PostAsync<FollowResearcherResult>($"/api/explore/researchers/{Uri.EscapeDataString(id)}/follow", new { name, affiliation, avatarUrl });

    public Task<ApiResult<FollowResearcherResult>> UnfollowResearcherAsync(string id) =>
        DeleteAsync<FollowResearcherResult>($"/api/explore/researchers/{Uri.EscapeDataString(id)}/follow");
}
