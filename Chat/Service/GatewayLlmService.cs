using System.Security.Claims;
using Chat.Model;
using GPOE26.Models.Contracts;
using GPOE26.ServiceDefaults.Features;
using GPOE26.Workspaces.Abstractions;
using Microsoft.Extensions.Options;

namespace Chat.Service;

/// <summary>
/// Adaptateur de migration (Phase 3) : derrière ILlmService et FeatureFlags:ModelsGateway,
/// bascule les générations vers la Model Gateway centrale tout en préservant CompatibleLlmService.
/// </summary>
public sealed class GatewayLlmService(
    CompatibleLlmService legacy,
    IModelGatewayClient gateway,
    IHttpContextAccessor httpContextAccessor,
    IOptions<V2FeatureFlags> featureFlags) : ILlmService
{
    public async Task<string> GenerateDraftAsync(CourseDraftRequest request, CancellationToken ct)
    {
        if (!featureFlags.Value.ModelsGateway)
            return await legacy.GenerateDraftAsync(request, ct);

        var principal = httpContextAccessor.HttpContext?.User;
        var userId = TryParseUserId(principal) ?? Guid.Empty;
        Guid? workspaceId = principal is not null && principal.TryGetWorkspaceContext(out var ws)
            ? ws!.WorkspaceId
            : null;

        var response = await gateway.CompleteAsync(new ModelChatRequest(
            UserId: userId,
            WorkspaceId: workspaceId,
            Messages:
            [
                new("system", "Tu es un professeur expert. Rédige un cours détaillé en Markdown (titres, listes, formules KaTeX $$...$$, blocs de code si pertinent), sans phrase d'introduction."),
                new("user", $"Sujet : {request.Subject}\nDirectives : {request.AdditionalInstructions ?? "Aucune"}")
            ],
            FeatureTag: "course.draft"), ct);

        return response.Content;
    }

    private static Guid? TryParseUserId(ClaimsPrincipal? principal)
    {
        var sub = principal?.FindFirst("sub")?.Value ?? principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(sub, out var id) ? id : null;
    }
}
