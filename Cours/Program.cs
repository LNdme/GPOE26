using Microsoft.Extensions.Http.Resilience;
using System.Security.Claims;
using System.Text;
using Cours.Data;
using Cours.DTOs;
using Cours.Endpoints;
using Cours.Helpers;
using Cours.Model;
using Cours.Service;
using GPOE26.ServiceDefaults.Llm;
using GPOE26.ServiceDefaults.Storage;
using GPOE26.Workspaces.Abstractions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;

var builder = WebApplication.CreateBuilder(args);

// ─── Aspire ───────────────────────────────────────────────────────────────────
builder.AddServiceDefaults();

// ─── Base de données ──────────────────────────────────────────────────────────
var coursConnStr = builder.Configuration.GetConnectionString("CoursDB")
    ?? throw new InvalidOperationException("No connection string for CoursDB");

builder.Services.AddDbContext<CoursContext>(options =>
    options.UseNpgsql(coursConnStr));

// ─── Services ─────────────────────────────────────────────────────────────────
builder.Services.AddObjectStorage(builder.Configuration, builder.Environment);
builder.Services.AddScoped<PdfExtractorService>();
builder.Services.AddScoped<PdfStructuringService>();
builder.Services.AddScoped<CourseImportService>();
builder.Services.AddSingleton<PdfStructuringQueue>();
builder.Services.AddHostedService<PdfStructuringWorker>();
builder.AddLlmClient();

// Service User : classes de l'utilisateur, pour le partage des cours (JWT de l'appelant transmis)
builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient<UserDirectoryClient>(client =>
        client.BaseAddress = new Uri(builder.Configuration["Services:User"] ?? "http://localhost:5197"))
    .AddStandardResilienceHandler();
builder.Services.AddOpenApi();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Cours API",
        Description = "Gestion des cours — texte structuré et PDF",
        Version = "v1"
    });
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        In = ParameterLocation.Header,
        Description = "Entrez : Bearer {votre_token}",
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer"
    });
});

// ─── JWT ──────────────────────────────────────────────────────────────────────
var jwtKey = GPOE26.ServiceDefaults.JwtSigningKey.Require(builder.Configuration, builder.Environment);

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
            ValidateIssuer = true,
            ValidIssuer = builder.Configuration["Jwt:Issuer"],
            ValidateAudience = true,
            ValidAudience = builder.Configuration["Jwt:Audience"],
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero
        };
    });

builder.Services.AddAuthorization();
builder.Services.AddControllers();
builder.Services.AddWorkspaceContextValidation(new Uri(
    builder.Configuration["Services:User"] ?? "http://localhost:5197"));

var app = builder.Build();

app.MapDefaultEndpoints();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<CoursContext>();
    await db.Database.ExecuteSqlRawAsync(
        @"CREATE TABLE IF NOT EXISTS ""Courses"" (
            ""Id"" uuid NOT NULL,
            ""Title"" character varying(200) NOT NULL,
            ""Subject"" character varying(100) NOT NULL,
            ""Description"" text,
            ""ContentType"" text NOT NULL DEFAULT 'Text',
            ""PdfPath"" text,
            ""ExtractedText"" text,
            ""OwnerId"" uuid NOT NULL,
            ""CreatedAt"" timestamp with time zone NOT NULL,
            ""UpdatedAt"" timestamp with time zone NOT NULL,
            CONSTRAINT ""PK_Courses"" PRIMARY KEY (""Id"")
        )");
    await db.Database.ExecuteSqlRawAsync(
        @"CREATE INDEX IF NOT EXISTS ""IX_Courses_OwnerId"" ON ""Courses"" (""OwnerId"")");
    await db.Database.ExecuteSqlRawAsync(
        @"CREATE INDEX IF NOT EXISTS ""IX_Courses_OwnerId_Subject"" ON ""Courses"" (""OwnerId"", ""Subject"")");
    await db.Database.ExecuteSqlRawAsync(
        @"ALTER TABLE ""Courses"" ADD COLUMN IF NOT EXISTS ""SourceUrl"" text");
    await db.Database.ExecuteSqlRawAsync(
        @"CREATE TABLE IF NOT EXISTS ""CourseSections"" (
            ""Id"" uuid NOT NULL,
            ""CourseId"" uuid NOT NULL,
            ""Type"" text NOT NULL DEFAULT 'Paragraph',
            ""Content"" text NOT NULL,
            ""Order"" integer NOT NULL DEFAULT 0,
            ""Level"" integer NOT NULL DEFAULT 0,
            CONSTRAINT ""PK_CourseSections"" PRIMARY KEY (""Id""),
            CONSTRAINT ""FK_CourseSections_Courses_CourseId"" FOREIGN KEY (""CourseId"") REFERENCES ""Courses"" (""Id"") ON DELETE CASCADE
        )");
    await db.Database.ExecuteSqlRawAsync(
        @"CREATE TABLE IF NOT EXISTS ""CourseSources"" (
            ""Id"" uuid NOT NULL,
            ""CourseId"" uuid NOT NULL REFERENCES ""Courses"" (""Id"") ON DELETE CASCADE,
            ""Kind"" text NOT NULL,
            ""Title"" character varying(200) NOT NULL,
            ""Identifier"" text,
            ""Url"" text,
            ""FilePath"" text,
            ""ExtractedText"" text,
            ""Content"" text,
            ""Attribution"" text,
            ""TranscriptionStatus"" text,
            ""ImportedAt"" timestamp with time zone NOT NULL,
            CONSTRAINT ""PK_CourseSources"" PRIMARY KEY (""Id"")
        )");
    await db.Database.ExecuteSqlRawAsync(
        @"ALTER TABLE ""CourseSources"" ADD COLUMN IF NOT EXISTS ""TranscriptionStatus"" text");
    await db.Database.ExecuteSqlRawAsync(
        @"CREATE INDEX IF NOT EXISTS ""IX_CourseSources_CourseId_ImportedAt"" ON ""CourseSources"" (""CourseId"", ""ImportedAt"")");
    await db.Database.ExecuteSqlRawAsync(
        @"INSERT INTO ""CourseSources"" (""Id"", ""CourseId"", ""Kind"", ""Title"", ""Identifier"", ""Url"", ""FilePath"", ""ExtractedText"", ""Content"", ""Attribution"", ""ImportedAt"")
          SELECT gen_random_uuid(), c.""Id"", CASE WHEN c.""PdfPath"" IS NOT NULL THEN 'Pdf' ELSE 'Link' END,
                 COALESCE(NULLIF(c.""Title"", ''), 'Document importé'), c.""SourceUrl"", c.""SourceUrl"", c.""PdfPath"",
                 c.""ExtractedText"", NULL, c.""SourceUrl"", c.""CreatedAt""
          FROM ""Courses"" c
          WHERE (c.""SourceUrl"" IS NOT NULL OR c.""PdfPath"" IS NOT NULL)
            AND NOT EXISTS (SELECT 1 FROM ""CourseSources"" s WHERE s.""CourseId"" = c.""Id"")");
    await db.Database.ExecuteSqlRawAsync(
        @"CREATE INDEX IF NOT EXISTS ""IX_CourseSections_CourseId_Order"" ON ""CourseSections"" (""CourseId"", ""Order"")");
    // Partage des cours avec les classes (phase 1 bis)
    await db.Database.ExecuteSqlRawAsync(
        @"ALTER TABLE ""Courses"" ADD COLUMN IF NOT EXISTS ""Status"" text NOT NULL DEFAULT 'Draft'");
    await db.Database.ExecuteSqlRawAsync(
        @"ALTER TABLE ""Courses"" ADD COLUMN IF NOT EXISTS ""ClassroomIds"" uuid[] NOT NULL DEFAULT ARRAY[]::uuid[]");
    await db.Database.ExecuteSqlRawAsync(
        @"ALTER TABLE ""Courses"" ADD COLUMN IF NOT EXISTS ""PublishedAt"" timestamp with time zone");
    await db.Database.ExecuteSqlRawAsync(
        @"ALTER TABLE ""Courses"" ADD COLUMN IF NOT EXISTS ""WorkspaceId"" uuid");
    await db.Database.ExecuteSqlRawAsync(
        @"CREATE INDEX IF NOT EXISTS ""IX_Courses_WorkspaceId"" ON ""Courses"" (""WorkspaceId"")");
    await db.Database.ExecuteSqlRawAsync(
        @"CREATE INDEX IF NOT EXISTS ""IX_Courses_ClassroomIds"" ON ""Courses"" USING gin (""ClassroomIds"")");
    await db.Database.ExecuteSqlRawAsync(
        @"ALTER TABLE ""Courses"" ADD COLUMN IF NOT EXISTS ""StructuringStatus"" text");
    // Bibliothèque d'établissement (phase 2, lot 8)
    await db.Database.ExecuteSqlRawAsync(
        @"ALTER TABLE ""Courses"" ADD COLUMN IF NOT EXISTS ""LibraryOrganizationIds"" uuid[] NOT NULL DEFAULT ARRAY[]::uuid[]");
    await db.Database.ExecuteSqlRawAsync(
        @"ALTER TABLE ""Courses"" ADD COLUMN IF NOT EXISTS ""SourceCourseId"" uuid");
    await db.Database.ExecuteSqlRawAsync(
        @"CREATE INDEX IF NOT EXISTS ""IX_Courses_LibraryOrganizationIds"" ON ""Courses"" USING gin (""LibraryOrganizationIds"")");
    await db.Database.ExecuteSqlRawAsync(
        @"CREATE TABLE IF NOT EXISTS ""CourseLabSuggestions"" (
            ""Id"" uuid NOT NULL,
            ""CourseId"" uuid NOT NULL REFERENCES ""Courses"" (""Id"") ON DELETE CASCADE,
            ""Anchor"" text NOT NULL,
            ""Title"" text NOT NULL,
            ""Reason"" text NOT NULL,
            ""Block"" text NOT NULL,
            ""Status"" text NOT NULL,
            ""CreatedAt"" timestamp with time zone NOT NULL,
            CONSTRAINT ""PK_CourseLabSuggestions"" PRIMARY KEY (""Id"")
        )");
    await db.Database.ExecuteSqlRawAsync(
        @"CREATE INDEX IF NOT EXISTS ""IX_CourseLabSuggestions_CourseId_Status"" ON ""CourseLabSuggestions"" (""CourseId"", ""Status"")");
    await db.Database.ExecuteSqlRawAsync(
        @"CREATE TABLE IF NOT EXISTS ""CourseFeedback"" (
            ""CourseId"" uuid NOT NULL REFERENCES ""Courses"" (""Id"") ON DELETE CASCADE,
            ""UserId"" uuid NOT NULL,
            ""Useful"" boolean NOT NULL,
            ""UpdatedAt"" timestamp with time zone NOT NULL,
            CONSTRAINT ""PK_CourseFeedback"" PRIMARY KEY (""CourseId"", ""UserId"")
        )");
    await db.Database.ExecuteSqlRawAsync(
        @"CREATE TABLE IF NOT EXISTS ""CourseVersions"" (
            ""Id"" uuid NOT NULL PRIMARY KEY,
            ""CourseId"" uuid NOT NULL REFERENCES ""Courses"" (""Id"") ON DELETE CASCADE,
            ""VersionNumber"" integer NOT NULL,
            ""Title"" character varying(200) NOT NULL,
            ""Subject"" character varying(100) NOT NULL,
            ""Description"" text NULL,
            ""SnapshotMarkdown"" text NOT NULL,
            ""ChangeSummary"" character varying(400) NULL,
            ""CreatedByUserId"" uuid NOT NULL,
            ""CreatedAt"" timestamp with time zone NOT NULL
        )");
    await db.Database.ExecuteSqlRawAsync(
        @"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_CourseVersions_CourseId_VersionNumber"" ON ""CourseVersions"" (""CourseId"", ""VersionNumber"")");
    await db.Database.ExecuteSqlRawAsync(
        @"CREATE TABLE IF NOT EXISTS ""CourseAnnotations"" (
            ""Id"" uuid NOT NULL PRIMARY KEY,
            ""CourseId"" uuid NOT NULL REFERENCES ""Courses"" (""Id"") ON DELETE CASCADE,
            ""UserId"" uuid NOT NULL,
            ""PageNumber"" integer NULL,
            ""AnchorText"" character varying(1000) NULL,
            ""Note"" character varying(4000) NOT NULL,
            ""Color"" character varying(24) NOT NULL,
            ""CreatedAt"" timestamp with time zone NOT NULL,
            ""UpdatedAt"" timestamp with time zone NOT NULL
        )");
    await db.Database.ExecuteSqlRawAsync(
        @"CREATE INDEX IF NOT EXISTS ""IX_CourseAnnotations_CourseId_UserId_PageNumber"" ON ""CourseAnnotations"" (""CourseId"", ""UserId"", ""PageNumber"")");
    await CoursSeeder.SeedAsync(db);
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwagger();
    app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "Cours API V1"));
}

// En développement, les services s'appellent en HTTP avec un JWT : une redirection vers HTTPS
// ferait retirer l'en-tête Authorization par HttpClient, et chaque appel finirait en 401.
if (!app.Environment.IsDevelopment())
    app.UseHttpsRedirection();
app.UseAuthentication();   // ← AJOUT : sans ceci, le JWT n'est jamais lu → 401
app.UseAuthorization();
app.MapControllers();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/uploads/cours", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    await next();
});
app.UseStaticFiles();

app.MapCourseSourceEndpoints();
app.MapLivingContentEndpoints();

// ─── Groupe /cours ────────────────────────────────────────────────────────────
var cours = app.MapGroup("/cours")
    .WithTags("Cours")
    .RequireAuthorization()
    .RequireWorkspaceContext();

// ── GET /cours ────────────────────────────────────────────────────────────────
cours.MapGet("", async (
    ClaimsPrincipal principal,
    CoursContext db,
    string? subject) =>
{
    var ownerId = ClaimsHelper.GetUserId(principal);
    if (ownerId is null) return Results.Unauthorized();

    var workspace = principal.GetWorkspaceContext();
    var query = db.Courses.OwnedByInWorkspace(ownerId.Value, workspace);

    if (!string.IsNullOrWhiteSpace(subject))
        query = query.Where(c => c.Subject == subject);

    var results = await query
        .OrderByDescending(c => c.UpdatedAt)
        .Select(c => new CourseSummaryDto(c))
        .ToListAsync();

    return Results.Ok(results);
})
.WithSummary("Liste de mes cours")
.Produces<List<CourseSummaryDto>>();

// ── GET /cours/shared ─────────────────────────────────────────────────────────
// Cours publiés pour les classes de l'élève (gratuits dans le modèle freemium).
cours.MapGet("/shared", async (CoursContext db, UserDirectoryClient users, string? subject) =>
{
    var classIds = (await users.MyClassroomIdsAsync()).ToList();
    if (classIds.Count == 0) return Results.Ok(new List<CourseSummaryDto>());

    var query = db.Courses.Where(c => c.Status == CourseStatus.Published && c.ClassroomIds.Any(id => classIds.Contains(id)));
    if (!string.IsNullOrWhiteSpace(subject))
        query = query.Where(c => c.Subject == subject);

    var results = await query
        .OrderByDescending(c => c.PublishedAt)
        .Select(c => new CourseSummaryDto(c))
        .ToListAsync();
    return Results.Ok(results);
})
.WithSummary("Cours partagés avec mes classes")
.Produces<List<CourseSummaryDto>>();

// ── GET /cours/classrooms/{classroomId} ───────────────────────────────────────
// Cours publiés pour une classe, quel qu'en soit l'enseignant : pour ses enseignants et les gestionnaires de
// l'établissement (lot 12 : notions fragiles relevées par le tuteur sur les cours de la classe, jamais sur le
// travail personnel des élèves).
cours.MapGet("/classrooms/{classroomId:guid}", async (Guid classroomId, CoursContext db, UserDirectoryClient users) =>
{
    var classroom = await users.ClassroomAsync(classroomId);
    if (classroom is null || !(classroom.MyRole == "Teacher" || classroom.IsManager))
        return Results.NotFound(new { message = "Classe introuvable." });

    var results = await db.Courses
        .Where(c => c.Status == CourseStatus.Published && c.ClassroomIds.Contains(classroomId))
        .OrderBy(c => c.Subject).ThenBy(c => c.Title)
        .Select(c => new CourseSummaryDto(c))
        .ToListAsync();
    return Results.Ok(results);
})
.WithSummary("Cours publiés pour une classe (ses enseignants et gestionnaires)")
.Produces<List<CourseSummaryDto>>()
.Produces(404);

// ── GET /cours/{id} ───────────────────────────────────────────────────────────
// L'auteur, ou un membre d'une classe avec laquelle le cours est publié.
cours.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal principal, CoursContext db, UserDirectoryClient users) =>
{
    var userId = ClaimsHelper.GetUserId(principal);
    if (userId is null) return Results.Unauthorized();
    var workspace = principal.GetWorkspaceContext();

    var course = await db.Courses
        .Include(c => c.Sections.OrderBy(s => s.Order))
        .Include(c => c.Sources)
        .FirstOrDefaultAsync(c => c.Id == id);

    return !await CanReadAsync(course, userId.Value, users, workspace)
        ? Results.NotFound(new { message = "Cours introuvable." })
        : Results.Ok(new CourseDto(course!));
})
.WithSummary("Détail d'un cours")
.Produces<CourseDto>()
.Produces(404);

cours.MapGet("/{id:guid}/sources/{sourceId:guid}/file", async (
    Guid id,
    Guid sourceId,
    ClaimsPrincipal principal,
    CoursContext db,
    UserDirectoryClient users,
    IWebHostEnvironment env) =>
{
    var userId = ClaimsHelper.GetUserId(principal);
    if (userId is null) return Results.Unauthorized();
    var course = await db.Courses.Include(item => item.Sources)
        .FirstOrDefaultAsync(item => item.Id == id);
    if (!await CanReadAsync(course, userId.Value, users, principal.GetWorkspaceContext()))
        return Results.NotFound(new { message = "Cours introuvable." });
    var source = course!.Sources.FirstOrDefault(item => item.Id == sourceId && item.FilePath is not null);
    if (source is null) return Results.NotFound(new { message = "Fichier source introuvable." });

    var root = Path.GetFullPath(env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot"));
    var path = Path.GetFullPath(Path.Combine(root, source.FilePath!));
    if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        !File.Exists(path))
        return Results.NotFound(new { message = "Fichier source introuvable." });

    return Results.File(path, "application/pdf", fileDownloadName: $"{source.Title}.pdf");
})
.WithSummary("Télécharger un PDF source pour un membre autorisé à lire le cours")
.Produces(200)
.Produces(404);

// ── Avis « Ce cours vous a-t-il été utile ? » ─────────────────────────────────
// Un lecteur donne, change ou retire son avis ; l'auteur voit les totaux (jamais qui a répondu quoi).
cours.MapGet("/{id:guid}/feedback", async (Guid id, ClaimsPrincipal principal, CoursContext db, UserDirectoryClient users) =>
{
    var userId = ClaimsHelper.GetUserId(principal);
    if (userId is null) return Results.Unauthorized();
    var course = await db.Courses.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id);
    if (!await CanReadAsync(course, userId.Value, users, principal.GetWorkspaceContext())) return Results.NotFound(new { message = "Cours introuvable." });
    return Results.Ok(await FeedbackAsync(db, course!, userId.Value));
})
.WithSummary("Avis « utile » : le mien, et les totaux pour l'auteur")
.Produces<CourseFeedbackDto>();

cours.MapPut("/{id:guid}/feedback", async (Guid id, CourseFeedbackRequest req, ClaimsPrincipal principal, CoursContext db, UserDirectoryClient users) =>
{
    var userId = ClaimsHelper.GetUserId(principal);
    if (userId is null) return Results.Unauthorized();
    var course = await db.Courses.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id);
    if (!await CanReadAsync(course, userId.Value, users, principal.GetWorkspaceContext())) return Results.NotFound(new { message = "Cours introuvable." });
    if (course!.OwnerId == userId) return Results.BadRequest(new { message = "L'auteur d'un cours ne donne pas d'avis sur son propre cours." });

    var feedback = await db.Feedback.FindAsync(id, userId.Value);
    if (feedback is null) db.Feedback.Add(feedback = new CourseFeedback { CourseId = id, UserId = userId.Value });
    feedback.Useful = req.Useful;
    feedback.UpdatedAt = DateTime.UtcNow;
    await db.SaveChangesAsync();
    return Results.Ok(await FeedbackAsync(db, course, userId.Value));
})
.WithSummary("Donner ou changer son avis « utile »")
.Produces<CourseFeedbackDto>();

cours.MapDelete("/{id:guid}/feedback", async (Guid id, ClaimsPrincipal principal, CoursContext db) =>
{
    var userId = ClaimsHelper.GetUserId(principal);
    if (userId is null) return Results.Unauthorized();
    await db.Feedback.Where(f => f.CourseId == id && f.UserId == userId).ExecuteDeleteAsync();
    return Results.NoContent();
})
.WithSummary("Retirer son avis « utile »");

// ── POST /cours ───────────────────────────────────────────────────────────────
cours.MapPost("", async (
    CreateCourseRequest req,
    ClaimsPrincipal principal,
    CoursContext db) =>
{
    var ownerId = ClaimsHelper.GetUserId(principal);
    if (ownerId is null) return Results.Unauthorized();
    var workspace = principal.GetWorkspaceContext();
    if (!workspace.HasAnyRole(
            WorkspaceRoles.Owner,
            WorkspaceRoles.Admin,
            WorkspaceRoles.Guardian,
            WorkspaceRoles.Instructor))
        return Results.Forbid();

    var course = new Course
    {
        Title = req.Title.Length > 200 ? req.Title[..200] : req.Title,
        Subject = req.Subject.Length > 100 ? req.Subject[..100] : req.Subject,
        Description = req.Description,
        OwnerId = ownerId.Value,
        WorkspaceId = workspace.WorkspaceId,
        ContentType = ContentType.Text,
    };

    // Ajouter les sections
    if (req.Sections is { Count: > 0 })
    {
        course.Sections = req.Sections.Select(s => new CourseSection
        {
            CourseId = course.Id,
            Type = s.Type,
            Content = s.Content,
            Order = s.Order,
            Level = s.Level
        }).ToList();
    }

    // Calculer ExtractedText à partir des sections
    course.RebuildExtractedText();

    db.Courses.Add(course);
    await db.SaveChangesAsync();

    return Results.Created($"/cours/{course.Id}", new CourseDto(course));
})
.WithSummary("Créer un cours (structuré)")
.Produces<CourseDto>(201)
.Produces(400);

// ── POST /cours/{id}/upload ───────────────────────────────────────────────────
cours.MapPost("/{id:guid}/upload", async (
    Guid id,
    IFormFile file,
    ClaimsPrincipal principal,
    CoursContext db,
    PdfStructuringService structuring,
    PdfStructuringQueue queue,
    LlmClient llm,
    IWebHostEnvironment env,
    CancellationToken cancellationToken) =>
{
    var ownerId = ClaimsHelper.GetUserId(principal);
    if (ownerId is null) return Results.Unauthorized();
    var workspace = principal.GetWorkspaceContext();
    if (!workspace.CanManageCourses()) return Results.Forbid();

    var course = await db.Courses
        .Include(c => c.Sections)
        .Include(c => c.Sources)
        .OwnedByInWorkspace(ownerId.Value, workspace)
        .FirstOrDefaultAsync(c => c.Id == id);

    if (course is null)
        return Results.NotFound(new { message = "Cours introuvable." });

    if (!file.ContentType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest(new { message = "Seuls les fichiers PDF sont acceptés." });

    if (file.Length == 0 || file.Length > 10 * 1024 * 1024)
        return Results.BadRequest(new { message = "Le fichier ne doit pas dépasser 10 Mo." });

    var root = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
    using var memory = new MemoryStream();
    await file.CopyToAsync(memory, cancellationToken);
    var bytes = memory.ToArray();
    if (!bytes.AsSpan().StartsWith("%PDF"u8))
        return Results.BadRequest(new { message = "Le fichier ne contient pas un PDF valide." });

    var sourceId = Guid.NewGuid();
    var fingerprint = $"pdf:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))}";
    if (course.Sources.Any(source => source.Identifier == fingerprint))
        return Results.Conflict(new { message = "Ce fichier figure déjà dans le cours." });
    var fileName = $"{sourceId:N}.pdf";
    var fullPath = Path.Combine(root, "uploads", "cours", fileName);
    var relativePath = $"uploads/cours/{fileName}";
    Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
    await File.WriteAllBytesAsync(fullPath, bytes, cancellationToken);
    var isPrimaryPdf = course.PdfPath is null && course.Sources.Count == 0 &&
                       course.Sections.All(section => string.IsNullOrWhiteSpace(section.Content));

    try
    {
        PdfStructure structure;
        if (isPrimaryPdf)
        {
            course.PdfPath = relativePath;
            structure = structuring.Import(db, course, bytes, root, llm.IsConfigured);
        }
        else
        {
            structure = structuring.Analyze(bytes, sourceId, root);
        }

        var pdfSource = new CourseSource
        {
            Id = sourceId,
            CourseId = course.Id,
            Kind = CourseSourceKind.Pdf,
            Title = Path.GetFileNameWithoutExtension(file.FileName),
            Identifier = fingerprint,
            FilePath = relativePath,
            ExtractedText = structure.RawText,
            Content = structure.Markdown,
            Attribution = file.FileName,
        };
        db.CourseSources.Add(pdfSource);
        course.Sources.Add(pdfSource);
    }
    catch (Exception ex) when (ex is not OutOfMemoryException)
    {
        if (File.Exists(fullPath)) File.Delete(fullPath);
        return Results.BadRequest(new { message = "Ce PDF n'a pas pu être lu. Vérifiez qu'il n'est ni protégé ni endommagé." });
    }

    await db.SaveChangesAsync();
    if (isPrimaryPdf && llm.IsConfigured) queue.Enqueue(course.Id);

    return Results.Ok(new CourseDto(course));
})
.WithSummary("Uploader un PDF sur un cours existant")
.Produces<CourseDto>()
.Produces(400)
.Produces(404)
.DisableAntiforgery();

// ── POST /cours/import-link ───────────────────────────────────────────────────
// Page web ou PDF en ligne : le lien suffit, l'agent déduit le reste.
cours.MapPost("/import-link", async (ImportLinkRequest req, ClaimsPrincipal principal, CoursContext db, CourseImportService importer,
    PdfStructuringQueue queue, LlmClient llm, IWebHostEnvironment env, CancellationToken ct) =>
{
    var ownerId = ClaimsHelper.GetUserId(principal);
    if (ownerId is null) return Results.Unauthorized();

    try
    {
        var root = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
        var workspaceId = principal.GetWorkspaceContext().WorkspaceId;
        var course = await importer.ImportLinkAsync(db, ownerId.Value, req.Url, root, llm.IsConfigured, ct, workspaceId);
        course.Sources.Add(new CourseSource
        {
            Id = course.Id,
            CourseId = course.Id,
            Kind = course.PdfPath is null ? CourseSourceKind.Link : CourseSourceKind.Pdf,
            Title = course.Title,
            Identifier = CourseSourceRules.NormalizeUrl(course.SourceUrl),
            Url = CourseSourceRules.NormalizeUrl(course.SourceUrl),
            FilePath = course.PdfPath,
            ExtractedText = course.ExtractedText,
            Content = course.ExtractedText,
            Attribution = course.SourceUrl,
        });
        await db.SaveChangesAsync(ct);
        queue.Enqueue(course.Id);
        queue.EnqueuePhotoSource(course.Id);
        return Results.Ok(new CourseDto(course));
    }
    catch (CourseImportException ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }
})
.WithSummary("Créer un cours à partir d'un lien")
.Produces<CourseDto>()
.Produces(400);

// ── POST /cours/import-photos ─────────────────────────────────────────────────
cours.MapPost("/import-photos", async (IFormFileCollection files, ClaimsPrincipal principal, CoursContext db, CourseImportService importer,
    PdfStructuringQueue queue, LlmClient llm, IWebHostEnvironment env, CancellationToken ct) =>
{
    var ownerId = ClaimsHelper.GetUserId(principal);
    if (ownerId is null) return Results.Unauthorized();

    try
    {
        var root = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
        var workspaceId = principal.GetWorkspaceContext().WorkspaceId;
        var course = await importer.ImportPhotosAsync(db, ownerId.Value, files, root, llm.IsConfigured, ct, workspaceId);
        var sourceContent = await db.CourseSections.Where(section => section.CourseId == course.Id)
            .OrderBy(section => section.Order).Select(section => section.Content).ToListAsync(ct);
        var content = string.Join("\n\n", sourceContent);
        course.Sources.Add(new CourseSource
        {
            Id = course.Id,
            CourseId = course.Id,
            Kind = CourseSourceKind.Photos,
            Title = course.Title,
            Identifier = $"photos:{course.Id:N}",
            ExtractedText = null,
            Content = content,
            Attribution = string.Join(", ", files.Select(file => file.FileName)),
            TranscriptionStatus = "Pending",
        });
        await db.SaveChangesAsync(ct);
        if (llm.IsConfigured) queue.Enqueue(course.Id);
        queue.EnqueuePhotoSource(course.Id);
        return Results.Ok(new CourseDto(course));
    }
    catch (CourseImportException ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }
})
.WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(100_000_000))
.WithSummary("Créer un cours à partir de photos")
.Produces<CourseDto>()
.Produces(400)
.DisableAntiforgery();

// ── Labos proposés par l'agent (réservés au propriétaire du cours) ─────────────
cours.MapGet("/{id:guid}/lab-suggestions", async (Guid id, ClaimsPrincipal principal, CoursContext db) =>
{
    var ownerId = ClaimsHelper.GetUserId(principal);
    if (ownerId is null) return Results.Unauthorized();
    if (!await db.Courses.AnyAsync(c => c.Id == id && c.OwnerId == ownerId)) return Results.Ok(new List<LabSuggestionDto>());

    var items = await db.LabSuggestions.AsNoTracking()
        .Where(s => s.CourseId == id && s.Status == CourseLabSuggestion.Pending)
        .OrderBy(s => s.CreatedAt)
        .Select(s => new LabSuggestionDto(s.Id, s.Anchor, s.Title, s.Reason, s.Block))
        .ToListAsync();
    return Results.Ok(items);
})
.WithSummary("Labos proposés pour ce cours")
.Produces<List<LabSuggestionDto>>();

static async Task<IResult> AcceptLabsAsync(Guid id, Guid? suggestionId, ClaimsPrincipal principal, CoursContext db)
{
    var ownerId = ClaimsHelper.GetUserId(principal);
    if (ownerId is null) return Results.Unauthorized();

    var course = await db.Courses.Include(c => c.Sections).Include(c => c.Sources)
        .FirstOrDefaultAsync(c => c.Id == id && c.OwnerId == ownerId);
    var section = course?.Sections.OrderBy(s => s.Order).FirstOrDefault();
    if (course is null || section is null) return Results.NotFound(new { message = "Cours introuvable." });

    var pending = await db.LabSuggestions
        .Where(s => s.CourseId == id && s.Status == CourseLabSuggestion.Pending && (suggestionId == null || s.Id == suggestionId))
        .ToListAsync();
    if (pending.Count == 0) return Results.NotFound(new { message = "Cette proposition n'est plus disponible." });

    foreach (var suggestion in pending.OrderBy(s => s.CreatedAt))
    {
        section.Content = LabProposalRules.InsertAfterSection(section.Content, suggestion.Anchor, suggestion.Block);
        suggestion.Status = CourseLabSuggestion.Accepted;
    }
    course.UpdatedAt = DateTime.UtcNow;
    course.RebuildExtractedText();
    await db.SaveChangesAsync();
    return Results.Ok(new CourseDto(course));
}

cours.MapPost("/{id:guid}/lab-suggestions/accept-all", (Guid id, ClaimsPrincipal principal, CoursContext db) => AcceptLabsAsync(id, null, principal, db))
    .WithSummary("Ajouter au cours tous les labos proposés")
    .Produces<CourseDto>();

cours.MapPost("/{id:guid}/lab-suggestions/{suggestionId:guid}/accept", (Guid id, Guid suggestionId, ClaimsPrincipal principal, CoursContext db) =>
        AcceptLabsAsync(id, suggestionId, principal, db))
    .WithSummary("Ajouter au cours un labo proposé")
    .Produces<CourseDto>();

cours.MapPost("/{id:guid}/lab-suggestions/{suggestionId:guid}/refuse", async (Guid id, Guid suggestionId, ClaimsPrincipal principal, CoursContext db) =>
{
    var ownerId = ClaimsHelper.GetUserId(principal);
    if (ownerId is null) return Results.Unauthorized();
    if (!await db.Courses.AnyAsync(c => c.Id == id && c.OwnerId == ownerId)) return Results.NotFound();

    await db.LabSuggestions.Where(s => s.Id == suggestionId && s.CourseId == id)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, CourseLabSuggestion.Refused));
    return Results.NoContent();
})
.WithSummary("Refuser un labo proposé");

// ── POST /cours/{id}/restructure ──────────────────────────────────────────────
// Relit un PDF déjà importé avec la mise en forme actuelle. Le texte retouché à la main est remplacé.
cours.MapPost("/{id:guid}/restructure", async (
    Guid id,
    ClaimsPrincipal principal,
    CoursContext db,
    PdfStructuringService structuring,
    PdfStructuringQueue queue,
    LlmClient llm,
    IWebHostEnvironment env) =>
{
    var ownerId = ClaimsHelper.GetUserId(principal);
    if (ownerId is null) return Results.Unauthorized();

    var course = await db.Courses.Include(c => c.Sections)
        .Include(c => c.Sources)
        .FirstOrDefaultAsync(c => c.Id == id && c.OwnerId == ownerId);
    if (course is null) return Results.NotFound(new { message = "Cours introuvable." });

    // Cours importé par lien ou par photos : l'agent le relit tel quel (pages restées en photo, labos à proposer)
    if (course.PdfPath is null)
    {
        var imported = course.Sections.Count == 1 && (course.SourceUrl is not null || course.Sections[0].Content.Contains("(scan)](", StringComparison.Ordinal));
        if (!imported) return Results.BadRequest(new { message = "Seul un cours importé (PDF, lien ou photos) peut être relu par l'agent." });
        if (!llm.IsConfigured) return Results.Json(new { message = "L'agent n'est pas disponible : aucune clé d'IA n'est configurée." }, statusCode: 503);

        course.StructuringStatus = PdfStructuringService.StatusPending;
        await db.SaveChangesAsync();
        queue.Enqueue(course.Id);
        return Results.Ok(new CourseDto(course));
    }

    var root = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
    var path = Path.Combine(root, course.PdfPath);
    if (!File.Exists(path)) return Results.NotFound(new { message = "Le fichier PDF d'origine est introuvable." });

    structuring.Import(db, course, await File.ReadAllBytesAsync(path), root, llm.IsConfigured);
    await db.SaveChangesAsync();
    if (llm.IsConfigured) queue.Enqueue(course.Id);
    return Results.Ok(new CourseDto(course));
})
.WithSummary("Relire un cours importé : PDF reconstruit, ou nouvelle lecture par l'agent")
.Produces<CourseDto>()
.Produces(400)
.Produces(404);

// ── PUT /cours/{id} ───────────────────────────────────────────────────────────
cours.MapPut("/{id:guid}", async (
    Guid id,
    UpdateCourseRequest req,
    ClaimsPrincipal principal,
    CoursContext db) =>
{
    var ownerId = ClaimsHelper.GetUserId(principal);
    if (ownerId is null) return Results.Unauthorized();
    var workspace = principal.GetWorkspaceContext();
    if (!workspace.CanManageCourses()) return Results.Forbid();

    var course = await db.Courses
        .Include(c => c.Sections)
        .Include(c => c.Sources)
        .OwnedByInWorkspace(ownerId.Value, workspace)
        .FirstOrDefaultAsync(c => c.Id == id);

    if (course is null)
        return Results.NotFound(new { message = "Cours introuvable." });

    // « Un cours partagé ne change jamais en silence » : capturer la version précédente avant modification
    if (course.Status == CourseStatus.Published)
        await LivingContentEndpoints.AppendSnapshotAsync(db, course, ownerId.Value, "Sauvegarde automatique avant modification");

    course.Title = req.Title.Length > 200 ? req.Title[..200] : req.Title;
    course.Subject = req.Subject.Length > 100 ? req.Subject[..100] : req.Subject;
    course.Description = req.Description;

    // Remplacer les sections — supprimer les anciennes via le DbContext pour éviter
    // le DbUpdateConcurrencyException, puis ajouter les nouvelles
    if (req.Sections is not null)
    {
        db.CourseSections.RemoveRange(course.Sections.ToList());
        

        foreach (var s in req.Sections)
        {
            db.CourseSections.Add(new CourseSection
            {
                CourseId = course.Id,
                Type = s.Type,
                Content = s.Content,
                Order = s.Order,
                Level = s.Level
            });
        }

        // Un PDF retouché à la main reste un PDF : l'IA ne repassera pas dessus
        if (course.ContentType == ContentType.Pdf)
            course.StructuringStatus = PdfStructuringService.StatusDone;
        else
            course.RebuildExtractedText();
    }

    course.UpdatedAt = DateTime.UtcNow;

    await db.SaveChangesAsync();
    return Results.Ok(new CourseDto(course));
})
.WithSummary("Remplacer un cours (structuré)")
.Produces<CourseDto>()
.Produces(404);

// ── PATCH /cours/{id} ─────────────────────────────────────────────────────────
cours.MapPatch("/{id:guid}", async (
    Guid id,
    PatchCourseRequest req,
    ClaimsPrincipal principal,
    CoursContext db) =>
{
    var ownerId = ClaimsHelper.GetUserId(principal);
    if (ownerId is null) return Results.Unauthorized();
    var workspace = principal.GetWorkspaceContext();
    if (!workspace.CanManageCourses()) return Results.Forbid();

    var course = await db.Courses
        .Include(c => c.Sections)
        .Include(c => c.Sources)
        .OwnedByInWorkspace(ownerId.Value, workspace)
        .FirstOrDefaultAsync(c => c.Id == id);

    if (course is null)
        return Results.NotFound(new { message = "Cours introuvable." });

    if (req.Title is not null) course.Title = req.Title;
    if (req.Subject is not null) course.Subject = req.Subject;
    if (req.Description is not null) course.Description = req.Description;
    course.UpdatedAt = DateTime.UtcNow;

    await db.SaveChangesAsync();
    return Results.Ok(new CourseDto(course));
})
.WithSummary("Modifier partiellement un cours (métadonnées)")
.Produces<CourseDto>()
.Produces(404);

// ── PUT /cours/{id}/sharing ───────────────────────────────────────────────────
// Publie le cours pour des classes de l'auteur, ou le repasse en brouillon.
cours.MapPut("/{id:guid}/sharing", async (Guid id, ShareCourseRequest req, ClaimsPrincipal principal,
    CoursContext db, UserDirectoryClient users) =>
{
    var ownerId = ClaimsHelper.GetUserId(principal);
    if (ownerId is null) return Results.Unauthorized();
    var workspace = principal.GetWorkspaceContext();
    if (!workspace.CanManageCourses()) return Results.Forbid();

    var course = await db.Courses.OwnedByInWorkspace(ownerId.Value, workspace)
        .Include(c => c.Sections)
        .Include(c => c.Sources)
        .FirstOrDefaultAsync(c => c.Id == id);
    if (course is null) return Results.NotFound(new { message = "Cours introuvable." });

    var classroomIds = req.ClassroomIds?.Distinct().ToList() ?? new();
    if (req.Publish && classroomIds.Count == 0)
        return Results.BadRequest(new { message = "Choisissez au moins une classe." });

    // Seul l'enseignant d'une classe peut y publier : un élève en est membre, pas propriétaire
    if (classroomIds.Count > 0)
    {
        var owned = await users.OwnedClassroomIdsAsync(ownerId.Value);
        if (classroomIds.Any(c => !owned.Contains(c)))
            return Results.BadRequest(new { message = "Vous ne pouvez partager un cours qu'avec les classes dont vous êtes l'enseignant." });
    }

    course.ClassroomIds = classroomIds;
    course.Status = req.Publish ? CourseStatus.Published : CourseStatus.Draft;
    course.PublishedAt = req.Publish ? course.PublishedAt ?? DateTime.UtcNow : null;
    course.UpdatedAt = DateTime.UtcNow;
    if (req.Publish)
        await LivingContentEndpoints.AppendSnapshotAsync(db, course, ownerId.Value, "Version publiée");
    await db.SaveChangesAsync();
    return Results.Ok(new CourseSummaryDto(course));
})
.WithSummary("Partager un cours avec ses classes")
.Produces<CourseSummaryDto>()
.Produces(400);

// ── DELETE /cours/{id} ────────────────────────────────────────────────────────
cours.MapDelete("/{id:guid}", async (
    Guid id,
    ClaimsPrincipal principal,
    CoursContext db,
    IWebHostEnvironment env) =>
{
    var ownerId = ClaimsHelper.GetUserId(principal);
    if (ownerId is null) return Results.Unauthorized();
    var workspace = principal.GetWorkspaceContext();
    if (!workspace.CanManageCourses()) return Results.Forbid();

    var course = await db.Courses
        .Include(item => item.Sources)
        .OwnedByInWorkspace(ownerId.Value, workspace)
        .FirstOrDefaultAsync(c => c.Id == id);

    if (course is null)
        return Results.NotFound(new { message = "Cours introuvable." });

    var webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
    foreach (var filePath in course.Sources.Select(source => source.FilePath).Append(course.PdfPath)
                 .Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.Ordinal))
    {
        var fullPath = Path.Combine(webRoot, filePath!);
        if (File.Exists(fullPath)) File.Delete(fullPath);
    }
    // Le dossier d'images appartient au cours, avec ou sans PDF (photos importées, copie d'un cours de la bibliothèque)
    var figures = PdfStructuringService.FiguresFolder(webRoot, course.Id);
    if (Directory.Exists(figures)) Directory.Delete(figures, recursive: true);
    foreach (var sourceId in course.Sources.Select(source => source.Id).Where(sourceId => sourceId != course.Id))
    {
        var sourceFigures = PdfStructuringService.FiguresFolder(webRoot, sourceId);
        if (Directory.Exists(sourceFigures)) Directory.Delete(sourceFigures, recursive: true);
    }

    db.Courses.Remove(course);
    await db.SaveChangesAsync();

    return Results.NoContent();
})
.WithSummary("Supprimer un cours")
.Produces(204)
.Produces(404);

cours.MapGet("/{id:guid}/images/{folderId:guid}/{file}", async Task<IResult> (
    Guid id,
    Guid folderId,
    string file,
    ClaimsPrincipal principal,
    CoursContext db,
    UserDirectoryClient users,
    IWebHostEnvironment env) =>
{
    if (!System.Text.RegularExpressions.Regex.IsMatch(file, @"^fig-\d+\.(png|jpg|gif|webp)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        return Results.NotFound();

    var userId = ClaimsHelper.GetUserId(principal);
    if (userId is null) return Results.Unauthorized();
    var course = await db.Courses.Include(item => item.Sources).FirstOrDefaultAsync(item => item.Id == id);
    if (!await CanReadAsync(course, userId.Value, users, principal.GetWorkspaceContext()) ||
        course is null || !CourseImageAccessRules.BelongsToCourse(course, folderId))
        return Results.NotFound();

    var root = Path.GetFullPath(env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot"));
    var folder = Path.GetFullPath(PdfStructuringService.FiguresFolder(root, folderId));
    var path = Path.GetFullPath(Path.Combine(folder, file));
    if (!folder.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        !path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        !File.Exists(path))
        return Results.NotFound();

    var contentType = Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        _ => "image/jpeg",
    };
    return Results.File(path, contentType);
})
.WithSummary("Image de cours pour un lecteur autorisé")
.Produces(200)
.Produces(404);

cours.MapLibraryEndpoints();

app.Run();

// L'auteur, un membre d'une classe avec laquelle le cours est publié, ou un enseignant ou gestionnaire
// d'un établissement dans la bibliothèque duquel il est déposé
// L'auteur dans l'espace de travail du cours, un membre d'une classe où il est publié, ou la bibliothèque de l'établissement
static async Task<bool> CanReadAsync(Course? course, Guid userId, UserDirectoryClient users, WorkspaceTokenContext workspace) =>
    course is not null
    && (CourseImageAccessRules.IsOwnedInWorkspace(course, userId, workspace)
        || (course.Status == CourseStatus.Published
            && course.ClassroomIds.Count > 0
            && (await users.MyClassroomIdsAsync()).Overlaps(course.ClassroomIds))
        || await LibraryEndpoints.CanReadFromLibraryAsync(course, users));

static async Task<CourseFeedbackDto> FeedbackAsync(CoursContext db, Course course, Guid userId)
{
    var mine = await db.Feedback.Where(f => f.CourseId == course.Id && f.UserId == userId)
        .Select(f => (bool?)f.Useful).FirstOrDefaultAsync();
    if (course.OwnerId != userId) return new CourseFeedbackDto(mine, null, null);

    var useful = await db.Feedback.CountAsync(f => f.CourseId == course.Id && f.Useful);
    var notUseful = await db.Feedback.CountAsync(f => f.CourseId == course.Id && !f.Useful);
    return new CourseFeedbackDto(mine, useful, notUseful);
}
