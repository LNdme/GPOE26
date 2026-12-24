using GPOE26.UI.Models;

namespace GPOE26.UI.Services;

/// <summary>
/// Client de l'Assistant scientifique (partagé entre le site Web et l'application Windows).
/// Interroge le texte intégral d'un article arXiv (et des articles mentionnés par @) en streaming NDJSON.
/// </summary>
public sealed class PaperAssistantApi(IHttpClientFactory factory, SessionState session)
    : ApiBase(factory, session, ApiClients.Chat)
{
    public Task<ApiResult<PaperChatDone>> AskStreamAsync(
        string? paperId,
        string message,
        string? quotedText,
        IReadOnlyList<string>? mentionedPaperIds,
        IReadOnlyList<PaperChatTurn>? history,
        string? mode,
        string? model,
        string? paperTitle,
        string? localExtractedText,
        Func<string, Task> onDelta,
        Func<string, Task>? onStatus = null,
        CancellationToken ct = default)
    {
        var path = string.IsNullOrWhiteSpace(paperId)
            ? "/tutor/papers/chat/stream"
            : $"/tutor/papers/{Uri.EscapeDataString(paperId)}/chat/stream";

        var body = new
        {
            message,
            quotedText,
            mentionedPaperIds,
            history,
            model,
            mode,
            paperTitle,
            localExtractedText
        };
        return PostStreamAsync<PaperChatDone>(path, body, onDelta, ct, onStatus);
    }
}
