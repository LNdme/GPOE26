using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json;
using Chat.Data;
using GPOE26.Models;
using GPOE26.Models.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Chat.Endpoints;

/// <summary>
/// Endpoints Model Gateway V2 (/api/v1/models/*, /api/v1/model-credentials/*, /api/v1/model-policies/*).
/// Aucune clé BYOK n'est jamais renvoyée après création (affichage masqué …last4 uniquement).
/// </summary>
public static class ModelsGatewayEndpoints
{
    public static void MapModelsGatewayEndpoints(this IEndpointRouteBuilder app)
    {
        var models = app.MapGroup("/api/v1/models").WithTags("Models Gateway V2");

        models.MapGet("", async (IModelCatalog catalog, CancellationToken ct) =>
            Results.Ok(await catalog.ListModelsAsync(ct)))
            .RequireAuthorization()
            .WithSummary("Lister le catalogue des modèles disponibles");

        models.MapGet("/providers", async (TutorContext db, CancellationToken ct) =>
        {
            var providers = await db.ModelProviders
                .AsNoTracking()
                .OrderBy(p => p.Code)
                .Select(p => new { p.Code, p.DisplayName, kind = p.Kind.ToString(), p.Enabled })
                .ToListAsync(ct);

            if (providers.Count == 0)
            {
                return Results.Ok(new object[]
                {
                    new { code = "openrouter", displayName = "OpenAI-Compatible (OpenRouter/OpenAI/Local)", kind = "OpenAiCompatible", enabled = true },
                    new { code = "anthropic", displayName = "Anthropic Claude", kind = "Anthropic", enabled = true }
                });
            }

            return Results.Ok(providers);
        })
        .RequireAuthorization()
        .WithSummary("Lister les fournisseurs LLM déclarés");

        models.MapGet("/usage/me", async (
            int? days,
            ClaimsPrincipal principal,
            ModelGatewayService<TutorContext> gateway,
            CancellationToken ct) =>
        {
            if (GetUserId(principal) is not { } userId)
                return Results.Unauthorized();

            var windowDays = Math.Clamp(days ?? 30, 1, 365);
            var fromUtc = DateTimeOffset.UtcNow.AddDays(-windowDays);
            var breakdown = await gateway.GetUserUsageAsync(userId, fromUtc, ct);

            return Results.Ok(new
            {
                windowDays,
                fromUtc,
                platformFunded = breakdown.Where(b => b.FundingSource == FundingSource.PlatformFunded).ToArray(),
                userFunded = breakdown.Where(b => b.FundingSource == FundingSource.UserFunded).ToArray()
            });
        })
        .RequireAuthorization()
        .WithSummary("Consommation LLM de l'utilisateur connecté (PlatformFunded vs UserFunded séparés)");

        var credentials = app.MapGroup("/api/v1/model-credentials").WithTags("Models BYOK V2").RequireAuthorization();

        credentials.MapGet("", async (ClaimsPrincipal principal, ICredentialStore store, CancellationToken ct) =>
        {
            if (GetUserId(principal) is not { } userId)
                return Results.Unauthorized();

            return Results.Ok(await store.ListUserKeysAsync(userId, ct));
        })
        .WithSummary("Lister les clés BYOK de l'utilisateur (masquées …last4)");

        credentials.MapPost("", async (
            StoreByokCredentialRequest req,
            ClaimsPrincipal principal,
            ICredentialStore store,
            CancellationToken ct) =>
        {
            if (GetUserId(principal) is not { } userId)
                return Results.Unauthorized();

            try
            {
                var created = await store.StoreUserKeyAsync(userId, req.ProviderCode, req.ApiKey, req.Label, ct);
                return Results.Created($"/api/v1/model-credentials/{created.Id}", created);
            }
            catch (ModelGatewayException ex)
            {
                return Results.Problem(title: ex.Code, detail: ex.Message, statusCode: ex.StatusCode);
            }
        })
        .WithSummary("Enregistrer une clé BYOK chiffrée (enveloppe AES-256-GCM)");

        credentials.MapDelete("/{credentialId:guid}", async (
            Guid credentialId,
            ClaimsPrincipal principal,
            ICredentialStore store,
            CancellationToken ct) =>
        {
            if (GetUserId(principal) is not { } userId)
                return Results.Unauthorized();

            var revoked = await store.RevokeUserKeyAsync(userId, credentialId, ct);
            return revoked ? Results.NoContent() : Results.NotFound();
        })
        .WithSummary("Révoquer une clé BYOK");

        var policies = app.MapGroup("/api/v1/model-policies").WithTags("Models Policies V2").RequireAuthorization();

        policies.MapGet("/{workspaceId:guid}", async (Guid workspaceId, TutorContext db, CancellationToken ct) =>
        {
            var policy = await db.WorkspaceModelPolicies.AsNoTracking().FirstOrDefaultAsync(p => p.WorkspaceId == workspaceId, ct);
            return policy is null ? Results.NotFound() : Results.Ok(policy);
        });

        policies.MapPut("/{workspaceId:guid}", async (
            Guid workspaceId,
            UpsertWorkspaceModelPolicyRequest req,
            TutorContext db,
            CancellationToken ct) =>
        {
            var policy = await db.WorkspaceModelPolicies.FirstOrDefaultAsync(p => p.WorkspaceId == workspaceId, ct);
            if (policy is null)
            {
                policy = new WorkspaceModelPolicy { WorkspaceId = workspaceId };
                db.WorkspaceModelPolicies.Add(policy);
            }

            policy.DefaultFunding = req.DefaultFunding;
            policy.AllowPlatformFallback = req.AllowPlatformFallback;
            policy.AllowedModelsJson = JsonSerializer.Serialize(req.AllowedModels ?? []);
            policy.DailyPlatformRequestLimit = Math.Clamp(req.DailyPlatformRequestLimit, 0, 100_000);
            policy.MonthlyPlatformBudgetUsd = Math.Clamp(req.MonthlyPlatformBudgetUsd, 0m, 100_000m);
            policy.UpdatedAt = DateTimeOffset.UtcNow;

            await db.SaveChangesAsync(ct);
            return Results.Ok(policy);
        });
    }

    private static Guid? GetUserId(ClaimsPrincipal principal)
    {
        var raw = principal.FindFirst("sub")?.Value ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(raw, out var id) ? id : null;
    }
}

public sealed record StoreByokCredentialRequest(
    [Required] string ProviderCode,
    [Required, MinLength(8)] string ApiKey,
    string? Label = null);

public sealed record UpsertWorkspaceModelPolicyRequest(
    WorkspaceFundingMode DefaultFunding = WorkspaceFundingMode.PlatformFunded,
    bool AllowPlatformFallback = false,
    string[]? AllowedModels = null,
    long DailyPlatformRequestLimit = 200,
    decimal MonthlyPlatformBudgetUsd = 25.00m);
