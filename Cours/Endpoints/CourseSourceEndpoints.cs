using System.Security.Claims;
using Cours.Data;
using Cours.DTOs;
using Cours.Helpers;
using Cours.Model;
using Cours.Service;
using GPOE26.ServiceDefaults.Llm;
using GPOE26.Workspaces.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Cours.Endpoints;

public static class CourseSourceEndpoints
{
    private const long MaxPdfBytes = 10 * 1024 * 1024;

    public static void MapCourseSourceEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/cours/{courseId:guid}/sources")
            .WithTags("Sources de cours")
            .RequireAuthorization()
            .RequireWorkspaceContext();

        group.MapPost("/link", async (
            Guid courseId,
            ImportLinkRequest request,
            ClaimsPrincipal principal,
            CoursContext db,
            CourseImportService importer,
            IWebHostEnvironment env,
            CancellationToken cancellationToken) =>
        {
            var result = await FindOwnedCourseAsync(courseId, principal, db);
            if (result.Error is not null) return result.Error;
            var (ownerId, workspace, course) = result.Course!.Value;

            try
            {
                var normalizedUrl = CourseSourceRules.NormalizeUrl(request.Url);
                if (CourseSourceRules.IsDuplicate(course.Sources, new CourseSource
                    {
                        CourseId = course.Id,
                        Kind = CourseSourceKind.Link,
                        Title = "Lien",
                        Identifier = normalizedUrl,
                        Url = normalizedUrl,
                    }))
                    return Results.Conflict(new { message = "Cette source figure déjà dans le cours." });

                var root = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
                var imported = await importer.ImportLinkAsync(
                    db, ownerId, request.Url, root, queueForAi: false, cancellationToken, workspace.WorkspaceId);
                var sections = db.CourseSections.Local
                    .Where(section => section.CourseId == imported.Id)
                    .OrderBy(section => section.Order).ToList();
                var source = new CourseSource
                {
                    Id = imported.Id,
                    CourseId = course.Id,
                    Kind = imported.PdfPath is null ? CourseSourceKind.Link : CourseSourceKind.Pdf,
                    Title = Limit(imported.Title, 200),
                    Identifier = CourseSourceRules.NormalizeUrl(imported.SourceUrl),
                    Url = CourseSourceRules.NormalizeUrl(imported.SourceUrl),
                    FilePath = imported.PdfPath,
                    ExtractedText = imported.ExtractedText,
                    Content = string.Join("\n\n", sections.Select(section => section.Content)),
                    Attribution = imported.SourceUrl,
                };
                db.CourseSections.RemoveRange(sections);
                db.Courses.Remove(imported);

                db.CourseSources.Add(source);
                course.Sources.Add(source);
                course.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
                return Results.Ok(new CourseDto(course));
            }
            catch (CourseImportException exception)
            {
                return Results.BadRequest(new { message = exception.Message });
            }
        })
        .WithSummary("Ajouter un lien ou document PDF au cours sans remplacer ses autres sources")
        .Produces<CourseDto>()
        .Produces(400)
        .Produces(404)
        .Produces(409);

        group.MapPost("/photos", async (
            Guid courseId,
            IFormFileCollection files,
            ClaimsPrincipal principal,
            CoursContext db,
            CourseImportService importer,
            PdfStructuringQueue queue,
            IWebHostEnvironment env,
            CancellationToken cancellationToken) =>
        {
            var result = await FindOwnedCourseAsync(courseId, principal, db);
            if (result.Error is not null) return result.Error;
            var (ownerId, workspace, course) = result.Course!.Value;

            try
            {
                var root = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
                var fingerprint = await PhotoBatchFingerprintAsync(files, cancellationToken);
                if (CourseSourceRules.IsDuplicate(course.Sources, new CourseSource
                    {
                        CourseId = course.Id,
                        Kind = CourseSourceKind.Photos,
                        Title = "Photos",
                        Identifier = fingerprint,
                    }))
                    return Results.Conflict(new { message = "Ces photos figurent déjà dans le cours." });

                var imported = await importer.ImportPhotosAsync(
                    db, ownerId, files, root, queueForAi: false, cancellationToken, workspace.WorkspaceId);
                var sections = db.CourseSections.Local
                    .Where(section => section.CourseId == imported.Id)
                    .OrderBy(section => section.Order).ToList();
                var content = string.Join("\n\n", sections.Select(section => section.Content));
                var source = new CourseSource
                {
                    Id = imported.Id,
                    CourseId = course.Id,
                    Kind = CourseSourceKind.Photos,
                    Title = Limit(imported.Title, 200),
                    Identifier = fingerprint,
                    Content = content,
                    ExtractedText = null,
                    Attribution = string.Join(", ", files.Select(file => file.FileName)),
                    TranscriptionStatus = "Pending",
                };
                db.CourseSections.RemoveRange(sections);
                db.Courses.Remove(imported);
                db.CourseSources.Add(source);
                course.Sources.Add(source);
                course.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
                queue.EnqueuePhotoSource(source.Id);
                return Results.Ok(new CourseDto(course));
            }
            catch (CourseImportException exception)
            {
                return Results.BadRequest(new { message = exception.Message });
            }
        })
        .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(100_000_000))
        .WithSummary("Ajouter un lot de photos au cours sans remplacer ses autres sources")
        .Produces<CourseDto>()
        .Produces(400)
        .Produces(404)
        .DisableAntiforgery();

        group.MapPost("/pdf", async (
            Guid courseId,
            IFormFile file,
            ClaimsPrincipal principal,
            CoursContext db,
            PdfStructuringService structuring,
            IWebHostEnvironment env,
            CancellationToken cancellationToken) =>
        {
            var result = await FindOwnedCourseAsync(courseId, principal, db);
            if (result.Error is not null) return result.Error;
            var (_, _, course) = result.Course!.Value;

            if (file.Length == 0 || file.Length > MaxPdfBytes)
                return Results.BadRequest(new { message = "Le PDF doit contenir au moins une page et faire au plus 10 Mo." });
            var root = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
            var sourceId = Guid.NewGuid();
            var path = Path.Combine(root, "uploads", "cours", $"{sourceId:N}.pdf");
            var relativePath = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');

            try
            {
                using var memory = new MemoryStream();
                await file.CopyToAsync(memory, cancellationToken);
                var bytes = memory.ToArray();
                if (!bytes.AsSpan().StartsWith("%PDF"u8))
                    return Results.BadRequest(new { message = "Le fichier ne contient pas un PDF valide." });
                var fingerprint = $"pdf:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))}";
                if (course.Sources.Any(source => source.Identifier == fingerprint))
                    return Results.Conflict(new { message = "Ce fichier figure déjà dans le cours." });

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllBytesAsync(path, bytes, cancellationToken);
                var structure = structuring.Analyze(bytes, sourceId, root);
                var source = new CourseSource
                {
                    Id = sourceId,
                    CourseId = course.Id,
                    Kind = CourseSourceKind.Pdf,
                    Title = Limit(Path.GetFileNameWithoutExtension(file.FileName), 200),
                    Identifier = fingerprint,
                    FilePath = relativePath,
                    ExtractedText = structure.RawText,
                    Content = structure.Markdown,
                    Attribution = file.FileName,
                };
                course.UpdatedAt = DateTime.UtcNow;
                course.Sources.Add(source);
                db.CourseSources.Add(source);
                await db.SaveChangesAsync(cancellationToken);
                return Results.Ok(new CourseDto(course));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
            {
                if (File.Exists(path)) File.Delete(path);
                return Results.BadRequest(new { message = "Ce PDF n'a pas pu être lu. Vérifiez qu'il n'est ni protégé ni endommagé." });
            }
        })
        .WithSummary("Ajouter un PDF au cours sans remplacer ses autres sources")
        .Produces<CourseDto>()
        .Produces(400)
        .Produces(404)
        .Produces(409)
        .DisableAntiforgery();
    }

    private static async Task<(IResult? Error, (Guid OwnerId, WorkspaceTokenContext Workspace, Course Course)? Course)> FindOwnedCourseAsync(
        Guid courseId,
        ClaimsPrincipal principal,
        CoursContext db)
    {
        var ownerId = ClaimsHelper.GetUserId(principal);
        if (ownerId is null) return (Results.Unauthorized(), null);
        var workspace = principal.GetWorkspaceContext();
        if (!workspace.CanManageCourses()) return (Results.Forbid(), null);

        var course = await db.Courses
            .Include(item => item.Sections)
            .Include(item => item.Sources)
            .OwnedByInWorkspace(ownerId.Value, workspace)
            .FirstOrDefaultAsync(item => item.Id == courseId);
        return course is null
            ? (Results.NotFound(new { message = "Cours introuvable." }), null)
            : (null, (ownerId.Value, workspace, course));
    }

    private static string Limit(string text, int maxLength) =>
        string.IsNullOrWhiteSpace(text) ? "Document importé" : text.Length > maxLength ? text[..maxLength].TrimEnd() : text.Trim();

    private static async Task<string> PhotoBatchFingerprintAsync(
        IFormFileCollection files,
        CancellationToken cancellationToken)
    {
        var hashes = new List<string>(files.Count);
        foreach (var file in files)
        {
            await using var stream = file.OpenReadStream();
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory, cancellationToken);
            hashes.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(memory.ToArray())));
        }

        return $"photos:{string.Join('.', hashes)}";
    }
}
