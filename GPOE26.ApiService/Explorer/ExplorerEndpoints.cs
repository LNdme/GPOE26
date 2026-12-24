using System.Security.Claims;
using GPOE26.ApiService.Data;
using GPOE26.ApiService.Model;
using Microsoft.EntityFrameworkCore;

namespace GPOE26.ApiService.Explorer;

public sealed record FollowResearcherRequest(string Name, string? Affiliation = null, string? AvatarUrl = null);

public static class ExplorerEndpoints
{
    public static void MapExplorerExtendedEndpoints(this RouteGroupBuilder explorer)
    {
        // ── Article détaillé (métadonnées, sommaire, auteurs enrichis, BibTeX, figures, vues) ──
        explorer.MapGet("/papers/{id}", async Task<IResult> (
            string id,
            PaperContentService papers,
            CancellationToken ct) =>
        {
            var decoded = Uri.UnescapeDataString(id);
            if (!PaperContentService.IsValidArxivId(decoded))
                return Results.BadRequest(new { message = "Identifiant arXiv invalide." });

            var entry = await papers.LoadPaperAsync(decoded, recordView: true, ct);
            return entry is null
                ? Results.NotFound(new { message = "Article arXiv introuvable." })
                : Results.Ok(entry.Detail);
        });

        // ── Contenu plein texte paginé (utilisé par l'Assistant d'article et le cache hors ligne) ──
        explorer.MapGet("/papers/{id}/content", async Task<IResult> (
            string id,
            PaperContentService papers,
            CancellationToken ct) =>
        {
            var decoded = Uri.UnescapeDataString(id);
            if (!PaperContentService.IsValidArxivId(decoded))
                return Results.BadRequest(new { message = "Identifiant arXiv invalide." });

            var entry = await papers.LoadPaperAsync(decoded, recordView: false, ct);
            if (entry is null)
                return Results.NotFound(new { message = "Article arXiv introuvable." });

            return Results.Ok(new PaperFullTextDto(
                entry.Detail.Id,
                entry.Detail.Title,
                entry.Detail.Authors,
                entry.Detail.Abstract,
                entry.Detail.PageCount,
                entry.Detail.Sections,
                entry.Detail.Figures,
                entry.FullText));
        });

        // ── AI Overview (aperçu IA approfondi généré sur le texte intégral et mis en cache) ──
        explorer.MapGet("/papers/{id}/overview", async Task<IResult> (
            string id,
            string? lang,
            bool? refresh,
            PaperContentService papers,
            CancellationToken ct) =>
        {
            var decoded = Uri.UnescapeDataString(id);
            if (!PaperContentService.IsValidArxivId(decoded))
                return Results.BadRequest(new { message = "Identifiant arXiv invalide." });

            var overview = await papers.GetOrGenerateOverviewAsync(decoded, lang, refresh == true, ct);
            return overview is null
                ? Results.NotFound(new { message = "Impossible de générer l'aperçu de cet article." })
                : Results.Ok(overview);
        });

        // ── Articles liés ──
        explorer.MapGet("/papers/{id}/related", async Task<IResult> (
            string id,
            PaperContentService papers,
            CancellationToken ct) =>
        {
            var decoded = Uri.UnescapeDataString(id);
            if (!PaperContentService.IsValidArxivId(decoded))
                return Results.BadRequest(new { message = "Identifiant arXiv invalide." });

            return Results.Ok(await papers.GetRelatedPapersAsync(decoded, ct));
        });

        // ── Proxy PDF (permet à PDF.js côté web et Windows de charger le PDF sans blocage CORS) ──
        explorer.MapGet("/papers/{id}/pdf", async Task<IResult> (
            string id,
            PaperContentService papers,
            CancellationToken ct) =>
        {
            var decoded = Uri.UnescapeDataString(id);
            if (!PaperContentService.IsValidArxivId(decoded))
                return Results.BadRequest(new { message = "Identifiant arXiv invalide." });

            var bytes = await papers.GetPdfBytesAsync(decoded, ct);
            return bytes is null
                ? Results.NotFound(new { message = "Le fichier PDF de cet article est introuvable." })
                : Results.File(bytes, "application/pdf", enableRangeProcessing: true);
        }).AllowAnonymous();

        // ── Profils chercheurs (OpenAlex + lien Google Scholar + abonnements) ──
        explorer.MapGet("/researchers/suggested", async Task<IResult> (
            ClaimsPrincipal user,
            ApiServiceContext db,
            ResearcherProfileService service,
            CancellationToken ct) =>
        {
            var followed = await GetFollowedSetAsync(user, db, ct);
            return Results.Ok(await service.GetSuggestedAsync(followed, ct));
        });

        explorer.MapGet("/researchers/search", async Task<IResult> (
            string? q,
            ClaimsPrincipal user,
            ApiServiceContext db,
            ResearcherProfileService service,
            CancellationToken ct) =>
        {
            var followed = await GetFollowedSetAsync(user, db, ct);
            return Results.Ok(await service.SearchAsync(q ?? "", followed, ct));
        });

        explorer.MapGet("/researchers/following", async Task<IResult> (
            ClaimsPrincipal user,
            ApiServiceContext db,
            CancellationToken ct) =>
        {
            var userId = TryUserId(user);
            if (userId is null) return Results.Unauthorized();

            var rows = await db.ResearcherFollows.AsNoTracking()
                .Where(f => f.UserId == userId.Value)
                .OrderByDescending(f => f.FollowedAt)
                .ToListAsync(ct);

            var list = rows.Select(f => new ResearcherSummaryDto(
                f.ResearcherId,
                f.Name,
                f.Affiliation,
                f.AvatarUrl,
                0, 0, 0, true,
                ResearcherProfileService.BuildGoogleScholarUrl(f.Name),
                IsFollowing: true)).ToList();

            return Results.Ok(list);
        });

        explorer.MapGet("/researchers/{id}", async Task<IResult> (
            string id,
            ClaimsPrincipal user,
            ApiServiceContext db,
            ResearcherProfileService service,
            CancellationToken ct) =>
        {
            var decoded = Uri.UnescapeDataString(id);
            var followed = await GetFollowedSetAsync(user, db, ct);
            var profile = await service.GetProfileAsync(decoded, followed, ct);
            return profile is null
                ? Results.NotFound(new { message = "Profil chercheur introuvable." })
                : Results.Ok(profile);
        });

        explorer.MapPost("/researchers/{id}/follow", async Task<IResult> (
            string id,
            FollowResearcherRequest? body,
            ClaimsPrincipal user,
            ApiServiceContext db,
            CancellationToken ct) =>
        {
            var userId = TryUserId(user);
            if (userId is null) return Results.Unauthorized();
            var normalizedId = Uri.UnescapeDataString(id).Trim();
            if (normalizedId.Length is 0 or > 128)
                return Results.BadRequest(new { message = "Identifiant chercheur invalide." });

            var existing = await db.ResearcherFollows
                .FirstOrDefaultAsync(f => f.UserId == userId.Value && f.ResearcherId == normalizedId, ct);
            if (existing is null)
            {
                db.ResearcherFollows.Add(new ResearcherFollow
                {
                    UserId = userId.Value,
                    ResearcherId = normalizedId,
                    Name = string.IsNullOrWhiteSpace(body?.Name) ? normalizedId : body.Name.Trim(),
                    Affiliation = body?.Affiliation?.Trim(),
                    AvatarUrl = body?.AvatarUrl?.Trim(),
                    FollowedAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync(ct);
            }
            return Results.Ok(new { following = true, researcherId = normalizedId });
        });

        explorer.MapDelete("/researchers/{id}/follow", async Task<IResult> (
            string id,
            ClaimsPrincipal user,
            ApiServiceContext db,
            CancellationToken ct) =>
        {
            var userId = TryUserId(user);
            if (userId is null) return Results.Unauthorized();
            var normalizedId = Uri.UnescapeDataString(id).Trim();

            var existing = await db.ResearcherFollows
                .FirstOrDefaultAsync(f => f.UserId == userId.Value && f.ResearcherId == normalizedId, ct);
            if (existing is not null)
            {
                db.ResearcherFollows.Remove(existing);
                await db.SaveChangesAsync(ct);
            }
            return Results.Ok(new { following = false, researcherId = normalizedId });
        });
    }

    private static Guid? TryUserId(ClaimsPrincipal user)
    {
        var raw = user.FindFirst("sub")?.Value ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(raw, out var id) ? id : null;
    }

    private static async Task<HashSet<string>> GetFollowedSetAsync(
        ClaimsPrincipal user,
        ApiServiceContext db,
        CancellationToken ct)
    {
        var userId = TryUserId(user);
        if (userId is null) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var ids = await db.ResearcherFollows.AsNoTracking()
            .Where(f => f.UserId == userId.Value)
            .Select(f => f.ResearcherId)
            .ToListAsync(ct);
        return new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
    }
}
