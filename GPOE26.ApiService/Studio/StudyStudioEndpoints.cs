using System.Security.Claims;
using GPOE26.ApiService.Data;
using GPOE26.ApiService.Model;
using Microsoft.EntityFrameworkCore;

namespace GPOE26.ApiService.Studio;

/// <summary>
/// Endpoints REST synchronisant l'espace d'étude personnel (carnets, notes d'étude, projets,
/// checklists, journaux et livrables) entre l'application Web, l'application Windows et les outils d'agent.
/// </summary>
public static class StudyStudioEndpoints
{
    public static void MapStudyStudioEndpoints(this IEndpointRouteBuilder app)
    {
        var studio = app.MapGroup("/api/studio")
            .WithTags("Study Studio")
            .RequireAuthorization();

        studio.MapGet("", async Task<IResult> (ClaimsPrincipal user, ApiServiceContext db, CancellationToken ct) =>
        {
            var userId = TryUserId(user);
            if (userId is null) return Results.Unauthorized();

            var row = await db.StudyStudios.AsNoTracking()
                .FirstOrDefaultAsync(s => s.UserId == userId.Value, ct);
            if (row is null)
            {
                return Results.Ok(new StudyStudioSyncResponse(
                    Initialized: false,
                    Revision: 0,
                    UpdatedAt: DateTime.UtcNow,
                    State: StudyStudioStateDto.Empty));
            }

            return Results.Ok(new StudyStudioSyncResponse(
                Initialized: true,
                Revision: row.Revision,
                UpdatedAt: row.UpdatedAt,
                State: StudyStudioLogic.Deserialize(row.StateJson)));
        }).WithSummary("Lire l'espace d'étude synchronisé de l'utilisateur (carnets, notes, projets, livrables)");

        studio.MapPut("", async Task<IResult> (
            SyncStudyStudioRequest request,
            ClaimsPrincipal user,
            ApiServiceContext db,
            CancellationToken ct) =>
        {
            var userId = TryUserId(user);
            if (userId is null) return Results.Unauthorized();

            var now = DateTime.UtcNow;
            var incoming = StudyStudioLogic.Sanitize(request.State);
            var row = await db.StudyStudios.FirstOrDefaultAsync(s => s.UserId == userId.Value, ct);

            if (row is null)
            {
                row = new UserStudyStudio
                {
                    UserId = userId.Value,
                    StateJson = StudyStudioLogic.Serialize(incoming),
                    Revision = 1,
                    UpdatedAt = now
                };
                db.StudyStudios.Add(row);
                await db.SaveChangesAsync(ct);
                return Results.Ok(new StudyStudioSyncResponse(true, row.Revision, row.UpdatedAt, incoming));
            }

            // Si le client part d'une révision plus ancienne (ex. modifications hors ligne sur Windows),
            // on fusionne sans perte avec l'état serveur au lieu d'écraser les modifications d'un autre appareil.
            var finalState = request.BaseRevision is { } baseRev && baseRev < row.Revision
                ? StudyStudioLogic.Merge(StudyStudioLogic.Deserialize(row.StateJson), incoming)
                : incoming;

            row.StateJson = StudyStudioLogic.Serialize(finalState);
            row.Revision += 1;
            row.UpdatedAt = now;
            await db.SaveChangesAsync(ct);

            return Results.Ok(new StudyStudioSyncResponse(true, row.Revision, row.UpdatedAt, finalState));
        }).WithSummary("Enregistrer et fusionner l'espace d'étude (synchronisation Web ↔ Windows)");

        studio.MapPost("/notes", async Task<IResult> (
            UpsertStudyNoteRequest request,
            ClaimsPrincipal user,
            ApiServiceContext db,
            CancellationToken ct) =>
        {
            var userId = TryUserId(user);
            if (userId is null) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(request.Title) && string.IsNullOrWhiteSpace(request.Content))
                return Results.BadRequest(new { message = "La note doit contenir un titre ou un contenu." });

            var (row, state) = await LoadOrCreateAsync(db, userId.Value, ct);
            var (updated, note) = StudyStudioLogic.UpsertNote(state, request);
            await SaveMutationAsync(db, row, updated, ct);
            return Results.Ok(new { note, revision = row.Revision, updatedAt = row.UpdatedAt });
        }).WithSummary("Créer ou mettre à jour une note d'étude (utilisateur ou agent IA)");

        studio.MapDelete("/notes/{noteId}", async Task<IResult> (
            string noteId,
            ClaimsPrincipal user,
            ApiServiceContext db,
            CancellationToken ct) =>
        {
            var userId = TryUserId(user);
            if (userId is null) return Results.Unauthorized();

            var row = await db.StudyStudios.FirstOrDefaultAsync(s => s.UserId == userId.Value, ct);
            if (row is null) return Results.NotFound();

            var state = StudyStudioLogic.Deserialize(row.StateJson);
            var remaining = state.Notes.Where(n => !string.Equals(n.Id, noteId, StringComparison.OrdinalIgnoreCase)).ToList();
            if (remaining.Count == state.Notes.Count) return Results.NotFound();

            await SaveMutationAsync(db, row, state with { Notes = remaining }, ct);
            return Results.Ok(new { deleted = noteId, revision = row.Revision });
        }).WithSummary("Supprimer une note d'étude");

        studio.MapPost("/projects", async Task<IResult> (
            StudyProjectDto project,
            ClaimsPrincipal user,
            ApiServiceContext db,
            CancellationToken ct) =>
        {
            var userId = TryUserId(user);
            if (userId is null) return Results.Unauthorized();

            var (row, state) = await LoadOrCreateAsync(db, userId.Value, ct);
            var cleanId = string.IsNullOrWhiteSpace(project.Id) ? $"proj-{Guid.NewGuid():N}"[..13] : project.Id.Trim();
            var withId = project with { Id = cleanId, UpdatedAt = DateTime.UtcNow };
            var projects = state.Projects.Where(p => !string.Equals(p.Id, cleanId, StringComparison.OrdinalIgnoreCase)).ToList();
            projects.Insert(0, withId);

            var sanitized = StudyStudioLogic.Sanitize(state with { Projects = projects });
            await SaveMutationAsync(db, row, sanitized, ct);
            var saved = sanitized.Projects.First(p => string.Equals(p.Id, cleanId, StringComparison.OrdinalIgnoreCase));
            return Results.Ok(new { project = saved, revision = row.Revision });
        }).WithSummary("Créer ou mettre à jour un projet complexe");

        studio.MapPost("/projects/{projectId}/plan", async Task<IResult> (
            string projectId,
            AddProjectPlanRequest request,
            ClaimsPrincipal user,
            ApiServiceContext db,
            CancellationToken ct) =>
        {
            var userId = TryUserId(user);
            if (userId is null) return Results.Unauthorized();

            var (row, state) = await LoadOrCreateAsync(db, userId.Value, ct);
            var (updated, project) = StudyStudioLogic.AddProjectPlan(state, Uri.UnescapeDataString(projectId), request);
            if (project is null) return Results.NotFound(new { message = "Projet introuvable." });

            await SaveMutationAsync(db, row, updated, ct);
            return Results.Ok(new { project, revision = row.Revision });
        }).WithSummary("Ajouter une étape ou des éléments de checklist à un projet");

        studio.MapPost("/projects/{projectId}/journal", async Task<IResult> (
            string projectId,
            AddProjectJournalRequest request,
            ClaimsPrincipal user,
            ApiServiceContext db,
            CancellationToken ct) =>
        {
            var userId = TryUserId(user);
            if (userId is null) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(request.Content))
                return Results.BadRequest(new { message = "Le contenu du journal est requis." });

            var (row, state) = await LoadOrCreateAsync(db, userId.Value, ct);
            var (updated, project) = StudyStudioLogic.AppendJournal(state, Uri.UnescapeDataString(projectId), request);
            if (project is null) return Results.NotFound(new { message = "Projet introuvable." });

            await SaveMutationAsync(db, row, updated, ct);
            return Results.Ok(new { project, revision = row.Revision });
        }).WithSummary("Ajouter une entrée au journal de bord d'un projet");

        studio.MapPost("/projects/{projectId}/deliverables", async Task<IResult> (
            string projectId,
            UpsertProjectDeliverableRequest request,
            ClaimsPrincipal user,
            ApiServiceContext db,
            CancellationToken ct) =>
        {
            var userId = TryUserId(user);
            if (userId is null) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(request.Title))
                return Results.BadRequest(new { message = "Le titre du livrable est requis." });

            var (row, state) = await LoadOrCreateAsync(db, userId.Value, ct);
            var (updated, project, deliverable) = StudyStudioLogic.UpsertDeliverable(state, Uri.UnescapeDataString(projectId), request);
            if (project is null || deliverable is null) return Results.NotFound(new { message = "Projet introuvable." });

            await SaveMutationAsync(db, row, updated, ct);
            return Results.Ok(new { project, deliverable, revision = row.Revision });
        }).WithSummary("Créer ou mettre à jour un livrable de projet (documentation, manuscrit, schéma, code)");

        // ── Documents personnels (PDF, livres, fiches Markdown, code) & sources de projet ──
        studio.MapGet("/documents", async Task<IResult> (
            ClaimsPrincipal user,
            ApiServiceContext db,
            CancellationToken ct) =>
        {
            var userId = TryUserId(user);
            if (userId is null) return Results.Unauthorized();

            var docs = await db.StudyDocuments.AsNoTracking()
                .Where(d => d.UserId == userId.Value)
                .OrderByDescending(d => d.CreatedAt)
                .Take(100)
                .ToListAsync(ct);

            var list = docs.Select(d => new StudyDocumentSummaryDto(
                d.Id, d.Title, d.FileName, d.Kind, d.Collection, d.MimeType,
                d.SizeBytes, d.PageCount, StudyDocumentExtractor.BuildExcerpt(d.ExtractedText),
                d.LinkedProjectId, d.CreatedAt)).ToList();

            return Results.Ok(list);
        }).WithSummary("Lister les documents personnels importés (PDF, fiches, code)");

        studio.MapGet("/documents/{docId:guid}", async Task<IResult> (
            Guid docId,
            ClaimsPrincipal user,
            ApiServiceContext db,
            CancellationToken ct) =>
        {
            var userId = TryUserId(user);
            if (userId is null) return Results.Unauthorized();

            var doc = await db.StudyDocuments.AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == docId && d.UserId == userId.Value, ct);
            if (doc is null) return Results.NotFound(new { message = "Document introuvable." });

            return Results.Ok(new StudyDocumentDetailDto(
                doc.Id, doc.Title, doc.FileName, doc.Kind, doc.Collection, doc.MimeType,
                doc.SizeBytes, doc.PageCount, doc.ExtractedText, doc.LinkedProjectId, doc.CreatedAt));
        }).WithSummary("Lire les métadonnées et le texte intégral paginé [p. N] d'un document importé");

        studio.MapGet("/documents/{docId:guid}/file", async Task<IResult> (
            Guid docId,
            ClaimsPrincipal user,
            ApiServiceContext db,
            CancellationToken ct) =>
        {
            var userId = TryUserId(user);
            if (userId is null) return Results.Unauthorized();

            var doc = await db.StudyDocuments.AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == docId && d.UserId == userId.Value, ct);
            if (doc is null || string.IsNullOrWhiteSpace(doc.StoragePath) || !File.Exists(doc.StoragePath))
                return Results.NotFound(new { message = "Fichier source introuvable." });

            var bytes = await File.ReadAllBytesAsync(doc.StoragePath, ct);
            return Results.File(bytes, doc.MimeType, doc.FileName, enableRangeProcessing: true);
        }).WithSummary("Télécharger le fichier binaire original d'un document importé (propriétaire uniquement)");

        studio.MapPost("/documents/upload", async Task<IResult> (
            HttpRequest request,
            ClaimsPrincipal user,
            ApiServiceContext db,
            IWebHostEnvironment env,
            CancellationToken ct) =>
        {
            var userId = TryUserId(user);
            if (userId is null) return Results.Unauthorized();
            if (!request.HasFormContentType)
                return Results.BadRequest(new { message = "Envoyez le fichier en multipart/form-data (champ 'file')." });

            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { message = "Aucun fichier fourni." });
            if (file.Length > StudyDocumentExtractor.MaxUploadBytes)
                return Results.BadRequest(new { message = "Le fichier dépasse 15 Mo." });

            byte[] bytes;
            using (var ms = new MemoryStream())
            {
                await file.CopyToAsync(ms, ct);
                bytes = ms.ToArray();
            }

            var safeFileName = Path.GetFileName(file.FileName);
            var (ok, extracted, error) = StudyDocumentExtractor.Extract(safeFileName, bytes);
            if (!ok || extracted is null)
                return Results.BadRequest(new { message = error ?? "Format de fichier non pris en charge." });

            var title = form["title"].ToString().Trim();
            if (string.IsNullOrWhiteSpace(title))
                title = Path.GetFileNameWithoutExtension(safeFileName);
            if (title.Length > 180) title = title[..180];

            var collection = form["collection"].ToString().Trim();
            if (string.IsNullOrWhiteSpace(collection)) collection = "Documents importés";
            if (collection.Length > 80) collection = collection[..80];

            var linkedProjectId = form["linkedProjectId"].ToString().Trim();
            if (string.IsNullOrWhiteSpace(linkedProjectId)) linkedProjectId = null;

            var docId = Guid.NewGuid();
            var ext = Path.GetExtension(safeFileName).ToLowerInvariant();
            var storageRoot = Path.Combine(env.ContentRootPath, "App_Data", "studio-docs", userId.Value.ToString("N"));
            Directory.CreateDirectory(storageRoot);
            var storagePath = Path.Combine(storageRoot, $"{docId:N}{ext}");
            await File.WriteAllBytesAsync(storagePath, bytes, ct);

            var now = DateTime.UtcNow;
            var entity = new StudyDocument
            {
                Id = docId,
                UserId = userId.Value,
                Title = title,
                FileName = safeFileName,
                Kind = extracted.Kind,
                Collection = collection,
                MimeType = extracted.MimeType,
                SizeBytes = bytes.Length,
                PageCount = extracted.PageCount,
                ExtractedText = extracted.ExtractedText,
                StoragePath = storagePath,
                LinkedProjectId = linkedProjectId,
                CreatedAt = now
            };
            db.StudyDocuments.Add(entity);

            // Ajouter automatiquement le document dans la bibliothèque synchronisée (et dans les sources du projet si lié)
            var (studioRow, state) = await LoadOrCreateAsync(db, userId.Value, ct);
            var href = $"/app/bibliotheque?doc={docId:D}";
            var libItems = state.LibraryItems.ToList();
            libItems.Insert(0, new StudyLibraryItemDto(
                $"doc-{docId:N}"[..16],
                title,
                extracted.Kind,
                collection,
                "En cours",
                extracted.MetaSummary,
                href,
                now));

            var projects = state.Projects;
            if (!string.IsNullOrWhiteSpace(linkedProjectId))
            {
                projects = state.Projects.Select(p =>
                {
                    if (!string.Equals(p.Id, linkedProjectId, StringComparison.OrdinalIgnoreCase)) return p;
                    var sources = p.Sources.ToList();
                    sources.Insert(0, new ProjectSourceDto(
                        $"src-{docId:N}"[..14],
                        title,
                        extracted.Kind,
                        extracted.MetaSummary,
                        href));
                    return p with { Sources = sources, UpdatedAt = now };
                }).ToList();
            }

            await SaveMutationAsync(db, studioRow, state with { LibraryItems = libItems, Projects = projects }, ct);

            return Results.Ok(new StudyDocumentDetailDto(
                entity.Id, entity.Title, entity.FileName, entity.Kind, entity.Collection, entity.MimeType,
                entity.SizeBytes, entity.PageCount, entity.ExtractedText, entity.LinkedProjectId, entity.CreatedAt));
        }).DisableAntiforgery()
          .WithSummary("Importer un document personnel (PDF, Markdown, texte, code) avec extraction paginée [p. N]");

        studio.MapDelete("/documents/{docId:guid}", async Task<IResult> (
            Guid docId,
            ClaimsPrincipal user,
            ApiServiceContext db,
            CancellationToken ct) =>
        {
            var userId = TryUserId(user);
            if (userId is null) return Results.Unauthorized();

            var doc = await db.StudyDocuments.FirstOrDefaultAsync(d => d.Id == docId && d.UserId == userId.Value, ct);
            if (doc is null) return Results.NotFound();

            if (!string.IsNullOrWhiteSpace(doc.StoragePath) && File.Exists(doc.StoragePath))
            {
                try { File.Delete(doc.StoragePath); } catch { }
            }

            db.StudyDocuments.Remove(doc);

            // Retirer également la fiche correspondante de la bibliothèque synchronisée si présente
            var studioRow = await db.StudyStudios.FirstOrDefaultAsync(s => s.UserId == userId.Value, ct);
            if (studioRow is not null)
            {
                var state = StudyStudioLogic.Deserialize(studioRow.StateJson);
                var docHref = $"/app/bibliotheque?doc={docId:D}";
                var remainingLib = state.LibraryItems
                    .Where(i => !string.Equals(i.Href, docHref, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                studioRow.StateJson = StudyStudioLogic.Serialize(state with { LibraryItems = remainingLib });
                studioRow.Revision += 1;
                studioRow.UpdatedAt = DateTime.UtcNow;
            }

            await db.SaveChangesAsync(ct);
            return Results.Ok(new { deleted = docId });
        }).WithSummary("Supprimer un document importé et son fichier source");
    }

    private static async Task<(UserStudyStudio Row, StudyStudioStateDto State)> LoadOrCreateAsync(
        ApiServiceContext db,
        Guid userId,
        CancellationToken ct)
    {
        var row = await db.StudyStudios.FirstOrDefaultAsync(s => s.UserId == userId, ct);
        if (row is not null)
            return (row, StudyStudioLogic.Deserialize(row.StateJson));

        var fresh = StudyStudioStateDto.Empty;
        row = new UserStudyStudio
        {
            UserId = userId,
            StateJson = StudyStudioLogic.Serialize(fresh),
            Revision = 0,
            UpdatedAt = DateTime.UtcNow
        };
        db.StudyStudios.Add(row);
        return (row, fresh);
    }

    private static async Task SaveMutationAsync(
        ApiServiceContext db,
        UserStudyStudio row,
        StudyStudioStateDto updated,
        CancellationToken ct)
    {
        row.StateJson = StudyStudioLogic.Serialize(updated);
        row.Revision += 1;
        row.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    private static Guid? TryUserId(ClaimsPrincipal user)
    {
        var raw = user.FindFirst("sub")?.Value ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(raw, out var id) ? id : null;
    }
}
