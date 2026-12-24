using System.Security.Claims;
using Cours.Data;
using Cours.DTOs;
using Cours.Helpers;
using Cours.Model;
using Cours.Service;
using GPOE26.Workspaces.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Cours.Endpoints;

public sealed record CreateCourseVersionRequest(string? ChangeSummary);

public sealed record CourseVersionSummaryDto(
    Guid Id,
    int VersionNumber,
    string Title,
    string Subject,
    string? ChangeSummary,
    Guid CreatedByUserId,
    DateTime CreatedAt);

public sealed record CourseVersionDetailDto(
    Guid Id,
    int VersionNumber,
    string Title,
    string Subject,
    string? Description,
    string SnapshotMarkdown,
    string? ChangeSummary,
    Guid CreatedByUserId,
    DateTime CreatedAt,
    CourseVersionDiff? DiffFromPrevious);

public sealed record CreateAnnotationRequest(int? PageNumber, string? AnchorText, string Note, string? Color);
public sealed record UpdateAnnotationRequest(string Note, string? Color);

public sealed record CourseAnnotationDto(
    Guid Id,
    Guid CourseId,
    int? PageNumber,
    string? AnchorText,
    string Note,
    string Color,
    DateTime CreatedAt,
    DateTime UpdatedAt)
{
    public CourseAnnotationDto(CourseAnnotation a)
        : this(a.Id, a.CourseId, a.PageNumber, a.AnchorText, a.Note, a.Color, a.CreatedAt, a.UpdatedAt) { }
}

/// <summary>
/// Endpoints du lot P2 (Contenu vivant & ingestion avancée) :
/// - Versionnement explicite des cours (historique, diff, restauration non destructive)
/// - Annotations personnelles par page/passage (strictement privées par utilisateur)
/// - Import direct de documents scientifiques/techniques (.ipynb, .md, .txt)
/// </summary>
public static class LivingContentEndpoints
{
    public static void MapLivingContentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/cours")
            .WithTags("Contenu vivant")
            .RequireAuthorization()
            .RequireWorkspaceContext();

        // ── POST /cours/import-document (.ipynb, .md, .txt) ───────────────────────
        group.MapPost("/import-document", async (
            IFormFile file,
            ClaimsPrincipal principal,
            CoursContext db,
            CourseImportService importer,
            CancellationToken ct) =>
        {
            var ownerId = ClaimsHelper.GetUserId(principal);
            if (ownerId is null) return Results.Unauthorized();
            var workspace = principal.GetWorkspaceContext();
            if (!workspace.CanManageCourses()) return Results.Forbid();

            try
            {
                var course = await importer.ImportDocumentFileAsync(db, ownerId.Value, file, queueForAi: false, ct, workspace.WorkspaceId);
                await db.SaveChangesAsync(ct);
                return Results.Created($"/cours/{course.Id}", new CourseDto(course));
            }
            catch (CourseImportException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        })
        .DisableAntiforgery()
        .WithSummary("Importer un notebook Jupyter (.ipynb), un fichier Markdown (.md) ou texte (.txt) en cours");

        // ── GET /cours/{courseId}/versions ────────────────────────────────────────
        group.MapGet("/{courseId:guid}/versions", async (
            Guid courseId,
            ClaimsPrincipal principal,
            CoursContext db,
            UserDirectoryClient users,
            CancellationToken ct) =>
        {
            var access = await CanAccessCourseAsync(courseId, principal, db, users, ct);
            if (access.Error is not null) return access.Error;

            var versions = await db.CourseVersions
                .AsNoTracking()
                .Where(v => v.CourseId == courseId)
                .OrderByDescending(v => v.VersionNumber)
                .Select(v => new CourseVersionSummaryDto(
                    v.Id, v.VersionNumber, v.Title, v.Subject, v.ChangeSummary, v.CreatedByUserId, v.CreatedAt))
                .ToListAsync(ct);

            return Results.Ok(versions);
        })
        .WithSummary("Lister l'historique des versions d'un cours");

        // ── GET /cours/{courseId}/versions/{versionNumber} ────────────────────────
        group.MapGet("/{courseId:guid}/versions/{versionNumber:int}", async (
            Guid courseId,
            int versionNumber,
            ClaimsPrincipal principal,
            CoursContext db,
            UserDirectoryClient users,
            CancellationToken ct) =>
        {
            var access = await CanAccessCourseAsync(courseId, principal, db, users, ct);
            if (access.Error is not null) return access.Error;

            var version = await db.CourseVersions
                .AsNoTracking()
                .FirstOrDefaultAsync(v => v.CourseId == courseId && v.VersionNumber == versionNumber, ct);
            if (version is null) return Results.NotFound(new { message = "Version introuvable." });

            var previous = await db.CourseVersions
                .AsNoTracking()
                .Where(v => v.CourseId == courseId && v.VersionNumber < versionNumber)
                .OrderByDescending(v => v.VersionNumber)
                .FirstOrDefaultAsync(ct);

            var diff = previous is not null
                ? CourseVersionRules.ComputeDiff(previous.SnapshotMarkdown, version.SnapshotMarkdown)
                : null;

            return Results.Ok(new CourseVersionDetailDto(
                version.Id,
                version.VersionNumber,
                version.Title,
                version.Subject,
                version.Description,
                version.SnapshotMarkdown,
                version.ChangeSummary,
                version.CreatedByUserId,
                version.CreatedAt,
                diff));
        })
        .WithSummary("Consulter une version précise d'un cours avec le diff par rapport à la précédente");

        // ── POST /cours/{courseId}/versions ───────────────────────────────────────
        group.MapPost("/{courseId:guid}/versions", async (
            Guid courseId,
            CreateCourseVersionRequest? req,
            ClaimsPrincipal principal,
            CoursContext db,
            CancellationToken ct) =>
        {
            var owned = await FindOwnedCourseAsync(courseId, principal, db, ct);
            if (owned.Error is not null) return owned.Error;
            var (ownerId, course) = owned.Value!.Value;

            var snapshot = await AppendSnapshotAsync(db, course, ownerId, req?.ChangeSummary ?? "Instantané manuel", ct);
            await db.SaveChangesAsync(ct);

            return Results.Created($"/cours/{courseId}/versions/{snapshot.VersionNumber}",
                new CourseVersionSummaryDto(snapshot.Id, snapshot.VersionNumber, snapshot.Title, snapshot.Subject,
                    snapshot.ChangeSummary, snapshot.CreatedByUserId, snapshot.CreatedAt));
        })
        .WithSummary("Créer un instantané nommé du cours actuel");

        // ── POST /cours/{courseId}/versions/{versionNumber}/restore ───────────────
        group.MapPost("/{courseId:guid}/versions/{versionNumber:int}/restore", async (
            Guid courseId,
            int versionNumber,
            ClaimsPrincipal principal,
            CoursContext db,
            CancellationToken ct) =>
        {
            var owned = await FindOwnedCourseAsync(courseId, principal, db, ct);
            if (owned.Error is not null) return owned.Error;
            var (ownerId, course) = owned.Value!.Value;

            var target = await db.CourseVersions
                .AsNoTracking()
                .FirstOrDefaultAsync(v => v.CourseId == courseId && v.VersionNumber == versionNumber, ct);
            if (target is null) return Results.NotFound(new { message = "Version introuvable." });

            // Sauvegarde préalable de l'état courant pour ne jamais perdre de travail
            await AppendSnapshotAsync(db, course, ownerId, $"Sauvegarde avant restauration de v{versionNumber}", ct);

            course.Title = target.Title;
            course.Subject = target.Subject;
            course.Description = target.Description;
            db.CourseSections.RemoveRange(course.Sections.ToList());
            db.CourseSections.Add(new CourseSection
            {
                CourseId = course.Id,
                Type = SectionType.Paragraph,
                Content = target.SnapshotMarkdown,
                Order = 0
            });
            course.ExtractedText = target.SnapshotMarkdown;
            course.UpdatedAt = DateTime.UtcNow;

            await db.SaveChangesAsync(ct);
            return Results.Ok(new CourseDto(course));
        })
        .WithSummary("Restaurer une version antérieure du cours (avec sauvegarde préalable de l'état courant)");

        // ── GET /cours/{courseId}/annotations ─────────────────────────────────────
        group.MapGet("/{courseId:guid}/annotations", async (
            Guid courseId,
            int? page,
            ClaimsPrincipal principal,
            CoursContext db,
            UserDirectoryClient users,
            CancellationToken ct) =>
        {
            var access = await CanAccessCourseAsync(courseId, principal, db, users, ct);
            if (access.Error is not null) return access.Error;
            var userId = access.UserId!.Value;

            var query = db.CourseAnnotations
                .AsNoTracking()
                .Where(a => a.CourseId == courseId && a.UserId == userId);
            if (page is > 0)
                query = query.Where(a => a.PageNumber == page.Value);

            var list = await query
                .OrderBy(a => a.PageNumber ?? int.MaxValue)
                .ThenByDescending(a => a.CreatedAt)
                .Select(a => new CourseAnnotationDto(a))
                .ToListAsync(ct);

            return Results.Ok(list);
        })
        .WithSummary("Lister mes annotations personnelles sur un cours (filtrables par page PDF)");

        // ── POST /cours/{courseId}/annotations ────────────────────────────────────
        group.MapPost("/{courseId:guid}/annotations", async (
            Guid courseId,
            CreateAnnotationRequest req,
            ClaimsPrincipal principal,
            CoursContext db,
            UserDirectoryClient users,
            CancellationToken ct) =>
        {
            var access = await CanAccessCourseAsync(courseId, principal, db, users, ct);
            if (access.Error is not null) return access.Error;
            var userId = access.UserId!.Value;

            var note = req.Note?.Trim() ?? "";
            if (note.Length == 0)
                return Results.BadRequest(new { message = "La note ne peut pas être vide." });
            if (note.Length > 4000)
                return Results.BadRequest(new { message = "La note dépasse 4 000 caractères." });
            if (req.PageNumber is <= 0)
                return Results.BadRequest(new { message = "Le numéro de page doit être supérieur ou égal à 1." });

            var anchor = req.AnchorText?.Trim();
            if (anchor is { Length: > 1000 }) anchor = anchor[..1000];

            var now = DateTime.UtcNow;
            var annotation = new CourseAnnotation
            {
                CourseId = courseId,
                UserId = userId,
                PageNumber = req.PageNumber,
                AnchorText = string.IsNullOrEmpty(anchor) ? null : anchor,
                Note = note,
                Color = CourseVersionRules.NormalizeAnnotationColor(req.Color),
                CreatedAt = now,
                UpdatedAt = now
            };
            db.CourseAnnotations.Add(annotation);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/cours/{courseId}/annotations/{annotation.Id}", new CourseAnnotationDto(annotation));
        })
        .WithSummary("Créer une annotation personnelle sur un cours ou une page PDF");

        // ── PUT /cours/{courseId}/annotations/{annotationId} ──────────────────────
        group.MapPut("/{courseId:guid}/annotations/{annotationId:guid}", async (
            Guid courseId,
            Guid annotationId,
            UpdateAnnotationRequest req,
            ClaimsPrincipal principal,
            CoursContext db,
            CancellationToken ct) =>
        {
            var userId = ClaimsHelper.GetUserId(principal);
            if (userId is null) return Results.Unauthorized();

            var annotation = await db.CourseAnnotations
                .FirstOrDefaultAsync(a => a.Id == annotationId && a.CourseId == courseId && a.UserId == userId.Value, ct);
            if (annotation is null) return Results.NotFound(new { message = "Annotation introuvable." });

            var note = req.Note?.Trim() ?? "";
            if (note.Length == 0)
                return Results.BadRequest(new { message = "La note ne peut pas être vide." });
            if (note.Length > 4000)
                return Results.BadRequest(new { message = "La note dépasse 4 000 caractères." });

            annotation.Note = note;
            if (req.Color is not null)
                annotation.Color = CourseVersionRules.NormalizeAnnotationColor(req.Color);
            annotation.UpdatedAt = DateTime.UtcNow;

            await db.SaveChangesAsync(ct);
            return Results.Ok(new CourseAnnotationDto(annotation));
        })
        .WithSummary("Modifier une annotation personnelle");

        // ── DELETE /cours/{courseId}/annotations/{annotationId} ───────────────────
        group.MapDelete("/{courseId:guid}/annotations/{annotationId:guid}", async (
            Guid courseId,
            Guid annotationId,
            ClaimsPrincipal principal,
            CoursContext db,
            CancellationToken ct) =>
        {
            var userId = ClaimsHelper.GetUserId(principal);
            if (userId is null) return Results.Unauthorized();

            var annotation = await db.CourseAnnotations
                .FirstOrDefaultAsync(a => a.Id == annotationId && a.CourseId == courseId && a.UserId == userId.Value, ct);
            if (annotation is null) return Results.NotFound(new { message = "Annotation introuvable." });

            db.CourseAnnotations.Remove(annotation);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        })
        .WithSummary("Supprimer une annotation personnelle");
    }

    internal static async Task<CourseVersion> AppendSnapshotAsync(
        CoursContext db,
        Course course,
        Guid userId,
        string? changeSummary,
        CancellationToken ct = default)
    {
        var maxVersion = await db.CourseVersions
            .Where(v => v.CourseId == course.Id)
            .Select(v => (int?)v.VersionNumber)
            .MaxAsync(ct) ?? 0;

        var snapshot = CourseVersionRules.CreateSnapshot(course, maxVersion + 1, userId, changeSummary);
        db.CourseVersions.Add(snapshot);
        return snapshot;
    }

    private static async Task<((Guid OwnerId, Course Course)? Value, IResult? Error)> FindOwnedCourseAsync(
        Guid courseId,
        ClaimsPrincipal principal,
        CoursContext db,
        CancellationToken ct)
    {
        var ownerId = ClaimsHelper.GetUserId(principal);
        if (ownerId is null) return (null, Results.Unauthorized());
        var workspace = principal.GetWorkspaceContext();
        if (!workspace.CanManageCourses()) return (null, Results.Forbid());

        var course = await db.Courses
            .Include(c => c.Sections)
            .Include(c => c.Sources)
            .OwnedByInWorkspace(ownerId.Value, workspace)
            .FirstOrDefaultAsync(c => c.Id == courseId, ct);

        return course is null
            ? (null, Results.NotFound(new { message = "Cours introuvable." }))
            : ((ownerId.Value, course), null);
    }

    private static async Task<(Guid? UserId, IResult? Error)> CanAccessCourseAsync(
        Guid courseId,
        ClaimsPrincipal principal,
        CoursContext db,
        UserDirectoryClient users,
        CancellationToken ct)
    {
        var userId = ClaimsHelper.GetUserId(principal);
        if (userId is null) return (null, Results.Unauthorized());
        var workspace = principal.GetWorkspaceContext();

        var course = await db.Courses.AsNoTracking().FirstOrDefaultAsync(c => c.Id == courseId, ct);
        if (course is null) return (null, Results.NotFound(new { message = "Cours introuvable." }));

        if (course.OwnerId == userId.Value &&
            (course.WorkspaceId == workspace.WorkspaceId || (workspace.IsPersonal && course.WorkspaceId == null)))
            return (userId.Value, null);

        if (course.Status == CourseStatus.Published)
        {
            var myClasses = await users.MyClassroomIdsAsync();
            if (myClasses.Overlaps(course.ClassroomIds))
                return (userId.Value, null);
        }

        return (null, Results.NotFound(new { message = "Cours introuvable." }));
    }
}
