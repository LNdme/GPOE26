using GPOE26.UI.Models;

namespace GPOE26.UI.Services;

public sealed class RecommendationApi(IHttpClientFactory factory, SessionState session)
    : ApiBase(factory, session, ApiClients.User)
{
    public Task<ApiResult<bool>> RecordInteractionAsync(RecordRecommendationInteractionRequest request) =>
        PostAsync<bool>("/auth/me/recommendations/interactions", request);

    public Task<ApiResult<bool>> ClearInteractionsAsync() =>
        DeleteAsync<bool>("/auth/me/recommendations/interactions");
}
