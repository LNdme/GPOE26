using GPOE26.UI.Models;

namespace GPOE26.UI.Services;

public sealed class ExplorerApi(IHttpClientFactory factory, SessionState session)
    : ApiBase(factory, session, ApiClients.Site)
{
    public Task<ApiResult<ExplorerSearchResult>> SearchAsync(ExplorerSearchRequest request) =>
        PostAsync<ExplorerSearchResult>("/api/explore/search", request);
}
