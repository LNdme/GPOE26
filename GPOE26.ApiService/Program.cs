using System.Security.Claims;
using System.Text;
using GPOE26.ApiService.Data;
using GPOE26.ApiService.Explorer;
using GPOE26.ApiService.Model;
using GPOE26.ApiService.Studio;
using GPOE26.ServiceDefaults.Llm;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;

var builder = WebApplication.CreateBuilder(args);



var lyceeConnStr = builder.Configuration.GetConnectionString("LyceeDB")
    ?? throw new InvalidOperationException("No connection string for LyceeDB");

builder.Services.AddDbContext<ApiServiceContext>(options =>
    options.UseNpgsql(lyceeConnStr));

builder.Services.Configure<ArxivExplorerOptions>(builder.Configuration.GetSection("ArxivExplorer"));
builder.Services.AddSingleton<ArxivFeedCache>();
builder.Services.AddSingleton<ArxivThumbnailCache>();
builder.Services.AddSingleton<PaperContentCache>();
builder.Services.AddSingleton<ResearcherCache>();
builder.Services.AddHttpClient("arxiv-api", client =>
{
    client.BaseAddress = new Uri("https://export.arxiv.org/");
    client.Timeout = TimeSpan.FromSeconds(30);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("GPOE26-Explorer/1.0");
});
builder.Services.AddHttpClient("arxiv-web", client =>
{
    client.BaseAddress = new Uri("https://arxiv.org/");
    client.Timeout = TimeSpan.FromSeconds(45);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("GPOE26-Explorer/1.0");
});
builder.Services.AddHttpClient("openalex", client =>
{
    client.BaseAddress = new Uri("https://api.openalex.org/");
    client.Timeout = TimeSpan.FromSeconds(10);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("GPOE26-ResearcherProfiles/1.0 (mailto:contact@gpoe26.local)");
});
builder.Services.AddHttpClient<ArxivThumbnailResolver>(client =>
{
    client.BaseAddress = new Uri("https://arxiv.org/");
    client.Timeout = TimeSpan.FromSeconds(5);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("GPOE26-Explorer/1.0");
});
builder.Services.AddHttpClient<ArxivExplorerService>(client =>
{
    client.BaseAddress = new Uri("https://export.arxiv.org/");
    client.Timeout = TimeSpan.FromSeconds(30);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("GPOE26-Explorer/1.0");
});
builder.Services.AddHttpClient<HostedArxivRanker>(client =>
    client.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddSingleton<LocalArxivRanker>();
builder.Services.AddScoped<IArxivRanker, HybridArxivRanker>();
builder.Services.AddScoped<ResearcherProfileService>();
builder.Services.AddScoped<PaperContentService>();
builder.AddLlmClient();
builder.Services.AddHttpClient<ArxivRecommendationContextClient>(client =>
{
    if (Uri.TryCreate(builder.Configuration["Services:User"], UriKind.Absolute, out var userEndpoint))
        client.BaseAddress = userEndpoint;
    client.Timeout = TimeSpan.FromSeconds(5);
});

// âœ… AJOUT: Configuration CORS
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", policy =>
    {
        policy.AllowAnyOrigin()
              .AllowAnyMethod()
              .AllowAnyHeader();
    });
});












builder.AddServiceDefaults();








// ─── JWT (émis par le service User) ───────────────────────────────────────────
// Le contenu du site se lit librement, mais seul un administrateur peut le créer, le modifier ou le supprimer.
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
            ClockSkew = TimeSpan.Zero,
            // Les claims gardent leur nom court du JWT ("sub", "role"…)
            RoleClaimType = "role",
            NameClaimType = "username"
        };
        options.MapInboundClaims = false;
    });
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(ContentPolicy.Admin, p => p.RequireClaim("admin", "true"))
    // Contenu éditorial : administrateurs et éditeurs du site (claim "site_editor")
    .AddPolicy(ContentPolicy.Editor, p => p.RequireAssertion(ctx => ContentPolicy.CanEdit(ctx.User)));

// Add services to the container.
builder.Services.AddProblemDetails();

// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

var brandName = builder.Configuration["Branding:Name"] ?? "GPOE26";
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = $"{brandName} API", Description = "API plateforme, catalogue et Explorer arXiv", Version = "v1" });
});












var app = builder.Build();

// Création / mise à niveau idempotente du schéma au démarrage (audit G1 — remplace EnsureCreatedAsync)
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ApiServiceContext>();
    await SiteSchema.EnsureAsync(db);
    await ApiSeeder.SeedAsync(db);
    await ApiSeeder.SeedPlansAsync(db);
}

app.UseCors("AllowAll");
app.UseStaticFiles(); // Added to serve uploaded images (e.g. from /uploads)
app.MapDefaultEndpoints();

app.MapGet("/api/branding", (Microsoft.Extensions.Options.IOptions<GPOE26.ServiceDefaults.Branding.PlatformBrandingOptions> branding) =>
    Results.Ok(branding.Value))
    .WithTags("Platform")
    .WithSummary("Identité configurable de la plateforme (nom, accroche, contact)");

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwagger();
    app.UseSwaggerUI(c =>
        c.SwaggerEndpoint("/swagger/v1/swagger.json", $"{brandName} API V1"));
}

// En développement, les services s'appellent en HTTP avec un JWT : une redirection vers HTTPS
// ferait retirer l'en-tête Authorization par HttpClient, et chaque écriture finirait en 401.
if (!app.Environment.IsDevelopment())
    app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();

// ── Image Upload Endpoint ─────────────────────────────────────────────────────
app.MapPost("/api/upload", async (IFormFile file, IWebHostEnvironment env) =>
{
    if (file is null || file.Length == 0)
        return Results.BadRequest("Aucun fichier n'a été fourni.");

    // Validate size (e.g., 5MB max)
    if (file.Length > 5 * 1024 * 1024)
        return Results.BadRequest("Le fichier est trop volumineux (max 5MB).");

    // Format reconnu au contenu, pas à l'extension : un « .jfif » est un JPEG, une photo iPhone est en HEIC
    var header = new byte[GPOE26.ApiService.Services.ImageFormat.HeaderLength];
    int read;
    await using (var probe = file.OpenReadStream())
        read = await probe.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false);
    var ext = GPOE26.ApiService.Services.ImageFormat.ExtensionOf(header.AsSpan(0, read));
    if (ext is null)
        return Results.BadRequest(GPOE26.ApiService.Services.ImageFormat.RejectionMessage(header.AsSpan(0, read)));

    // Ensure directory exists
    var uploadFolder = Path.Combine(env.WebRootPath ?? Path.Combine(Directory.GetCurrentDirectory(), "wwwroot"), "uploads", "images");
    Directory.CreateDirectory(uploadFolder);

    // Generate unique name
    var uniqueName = $"{Guid.NewGuid()}{ext}";
    var filePath = Path.Combine(uploadFolder, uniqueName);

    // Save file
    using (var stream = new FileStream(filePath, FileMode.Create))
    {
        await file.CopyToAsync(stream);
    }

    // Return the relative URL
    var relativeUrl = $"/uploads/images/{uniqueName}";
    return Results.Ok(new { url = relativeUrl });
})
.DisableAntiforgery()
.RequireAuthorization(ContentPolicy.Editor)
.WithSummary("Uploader une image");

// ── Contenu de démonstration ──────────────────────────────────────────────────
// Complète le site avec une équipe, des actualités, des événements et des activités fictifs.
// Rien n'est remplacé ni dupliqué : seuls les éléments absents sont ajoutés.
app.MapPost("/api/admin/demo-content", async (ApiServiceContext db) =>
        TypedResults.Ok(await GPOE26.ApiService.Data.DemoContent.AddMissingAsync(db)))
    .RequireAuthorization(ContentPolicy.Admin)
    .WithSummary("Ajouter le contenu de démonstration manquant");

// ── Routes ────────────────────────────────────────────────────────────────────

var news = app.MapGroup("/api/news");
var events = app.MapGroup("/api/events");
var speeches = app.MapGroup("/api/speeches");
var activities = app.MapGroup("/api/activities");
var hierarchy = app.MapGroup("/api/hierarchy");
var contacts = app.MapGroup("/api/contact");
var plans = app.MapGroup("/api/plans");
var explorer = app.MapGroup("/api/explore").RequireAuthorization();

explorer.MapPost("/search", async Task<IResult> (
    ArxivSearchRequest request,
    ArxivExplorerService service,
    ArxivRecommendationContextClient recommendationContext,
    HttpContext httpContext,
    CancellationToken cancellationToken) =>
{
    try
    {
        var bearerToken = httpContext.Request.Headers.Authorization
            .ToString()
            .Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)
            .ElementAtOrDefault(1);
        var context = string.Equals(request.Mode, "recommended", StringComparison.OrdinalIgnoreCase)
            ? await recommendationContext.GetAsync(bearerToken, request.UseHistory, cancellationToken)
            : new ArxivRecommendationContextResult(null, null);
        return Results.Ok(await service.SearchAsync(request, context.Context, context.Error, cancellationToken));
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }
    catch (HttpRequestException)
    {
        return Results.Problem("Le catalogue arXiv est momentanément indisponible.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        return Results.Problem("La recherche arXiv a dépassé le délai autorisé.", statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch (System.Xml.XmlException)
    {
        return Results.Problem("Le catalogue arXiv a renvoyé une réponse invalide.", statusCode: StatusCodes.Status502BadGateway);
    }
});

explorer.MapExplorerExtendedEndpoints();
app.MapStudyStudioEndpoints();

// FORMULES D'ABONNEMENT (lecture seule : ce service n'a pas d'authentification)
plans.MapGet("", async (ApiServiceContext db) =>
    TypedResults.Ok(await db.SubscriptionPlans.AsNoTracking().Where(p => p.IsActive).OrderBy(p => p.DisplayOrder).ToListAsync()))
    .WithSummary("Formules d'abonnement : prix, catégorie et fonctionnalités");
plans.MapGet("/{code}", async Task<IResult> (string code, ApiServiceContext db) =>
    await db.SubscriptionPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Code == code) is { } plan
        ? TypedResults.Ok(plan)
        : TypedResults.NotFound())
    .WithSummary("Une formule d'abonnement");

// NEWS
news.MapGet("", NewsGetAll);
news.MapGet("/{id:guid}", NewsGetById);
news.MapGet("/slug/{slug}", NewsGetBySlug);
news.MapPost("", NewsCreate).RequireAuthorization(ContentPolicy.Editor);
news.MapPut("/{id:guid}", NewsUpdate).RequireAuthorization(ContentPolicy.Editor);
news.MapDelete("/{id:guid}", NewsDelete).RequireAuthorization(ContentPolicy.Editor);
news.MapPatch("/{id:guid}/publish", NewsPublish).RequireAuthorization(ContentPolicy.Editor);

// EVENTS
events.MapGet("", EventsGetAll);
events.MapGet("/upcoming", EventsGetUpcoming);
events.MapGet("/{id:guid}", EventsGetById);
events.MapPost("", EventsCreate).RequireAuthorization(ContentPolicy.Editor);
events.MapPut("/{id:guid}", EventsUpdate).RequireAuthorization(ContentPolicy.Editor);
events.MapDelete("/{id:guid}", EventsDelete).RequireAuthorization(ContentPolicy.Editor);

// SPEECHES
speeches.MapGet("", SpeechesGetAll);
speeches.MapGet("/latest", SpeechesGetLatest);
speeches.MapGet("/{id:guid}", SpeechesGetById);
speeches.MapPost("", SpeechesCreate).RequireAuthorization(ContentPolicy.Editor);
speeches.MapPut("/{id:guid}", SpeechesUpdate).RequireAuthorization(ContentPolicy.Editor);
speeches.MapDelete("/{id:guid}", SpeechesDelete).RequireAuthorization(ContentPolicy.Editor);

// ACTIVITIES
activities.MapGet("", ActivitiesGetAll);
activities.MapGet("/{id:guid}", ActivitiesGetById);
activities.MapPost("", ActivitiesCreate).RequireAuthorization(ContentPolicy.Editor);
activities.MapPut("/{id:guid}", ActivitiesUpdate).RequireAuthorization(ContentPolicy.Editor);
activities.MapDelete("/{id:guid}", ActivitiesDelete).RequireAuthorization(ContentPolicy.Editor);

// HIERARCHY
hierarchy.MapGet("", HierarchyGetAll);
hierarchy.MapGet("/{id:int}", HierarchyGetById);
hierarchy.MapGet("/role/{role}", HierarchyGetByRole);
hierarchy.MapPost("", HierarchyCreate).RequireAuthorization(ContentPolicy.Editor);
hierarchy.MapPut("/{id:int}", HierarchyUpdate).RequireAuthorization(ContentPolicy.Editor);
hierarchy.MapDelete("/{id:int}", HierarchyDelete).RequireAuthorization(ContentPolicy.Editor);

// CONTACTS
contacts.MapGet("", async (ApiServiceContext db) =>
    TypedResults.Ok(await db.Contacts.FirstOrDefaultAsync()));
contacts.MapPost("", async (Contact contact, ApiServiceContext db) =>
{
    var existing = await db.Contacts.FirstOrDefaultAsync();
    if (existing is not null)
    {
        existing.Name = contact.Name;
        existing.Address = contact.Address;
        existing.Email = contact.Email;
        existing.Phone = contact.Phone;
        existing.City = contact.City;
    }
    else
    {
        db.Contacts.Add(contact);
    }
    await db.SaveChangesAsync();
    return TypedResults.Ok(contact);
}).RequireAuthorization(ContentPolicy.Admin);
contacts.MapPut("/{id:int}", UpdateContact).RequireAuthorization(ContentPolicy.Admin);

contacts.MapDelete("/{id:int}", DeleteContact).RequireAuthorization(ContentPolicy.Admin);

app.Run();


static async Task<IResult> UpdateContact(int id, Contact updated, ApiServiceContext db)
{
    var existing = await db.Contacts.FindAsync(id);
    if (existing is null) return TypedResults.NotFound();
    existing.Name = updated.Name;
    existing.Address = updated.Address;
    existing.Email = updated.Email;
    existing.Phone = updated.Phone;
    existing.City = updated.City;
    await db.SaveChangesAsync();
    return TypedResults.Ok(existing);
}

static async Task<IResult> DeleteContact(int id, ApiServiceContext db)
{
    var existing = await db.Contacts.FindAsync(id);
    if (existing is null) return TypedResults.NotFound();
    db.Contacts.Remove(existing);
    await db.SaveChangesAsync();
    return TypedResults.NoContent();
}
// ══════════════════════════════════════════════════════════════════════════════
// NEWS HANDLERS
// ══════════════════════════════════════════════════════════════════════════════

static async Task<IResult> NewsGetAll(
    ApiServiceContext db,
    ClaimsPrincipal user,
    string? category = null,
    bool? published = null,
    int page = 1,
    int pageSize = 10)
{
    // Pagination bornée : page=0 donnait un décalage négatif (erreur), pageSize=100000 vidait la table d'un coup
    page = Math.Max(1, page);
    pageSize = Math.Clamp(pageSize, 1, 50);

    var query = db.NewsArticles.AsQueryable();

    if (!string.IsNullOrEmpty(category))
        query = query.Where(n => n.Category == category);

    // Les brouillons ne sont visibles que des administrateurs et éditeurs
    if (!ContentPolicy.CanEdit(user))
        published = true;
    if (published.HasValue)
        query = query.Where(n => n.IsPublished == published.Value);

    var total = await query.CountAsync();
    var items = await query
        .OrderByDescending(n => n.PublishedAt)
        .Skip((page - 1) * pageSize)
        .Take(pageSize)
        .ToListAsync();

    return TypedResults.Ok(new { total, page, pageSize, items });
}

static async Task<IResult> NewsGetById(Guid id, ApiServiceContext db, ClaimsPrincipal user)
{
    var article = await db.NewsArticles.FindAsync(id);
    return article is null || (!article.IsPublished && !ContentPolicy.CanEdit(user))
        ? TypedResults.NotFound()
        : TypedResults.Ok(article);
}

static async Task<IResult> NewsGetBySlug(string slug, ApiServiceContext db, ClaimsPrincipal user)
{
    var article = await db.NewsArticles.FirstOrDefaultAsync(n => n.Slug == slug);
    return article is null || (!article.IsPublished && !ContentPolicy.CanEdit(user))
        ? TypedResults.NotFound()
        : TypedResults.Ok(article);
}

static async Task<IResult> NewsCreate(NewArticle article, ApiServiceContext db)
{
    article.Id = Guid.NewGuid();
    article.CreatedAt = DateTime.UtcNow;
    article.UpdatedAt = DateTime.UtcNow;
    // Une date sans fuseau est refusée par PostgreSQL (timestamptz) : même traitement qu'à la modification
    article.PublishedAt = DateTime.SpecifyKind(article.PublishedAt, DateTimeKind.Utc);

    if (string.IsNullOrEmpty(article.Slug))
        article.Slug = GenerateSlug(article.Title);

    db.NewsArticles.Add(article);
    await db.SaveChangesAsync();
    return TypedResults.Created($"/api/news/{article.Id}", article);
}

static async Task<IResult> NewsUpdate(Guid id, NewArticle updated, ApiServiceContext db)
{
    var article = await db.NewsArticles.FindAsync(id);
    if (article is null) return TypedResults.NotFound();

    article.Title = updated.Title;
    article.Content = updated.Content;
    article.Excerpt = updated.Excerpt;
    article.Category = updated.Category;
    article.IsPublished = updated.IsPublished;
    article.PublishedAt = DateTime.SpecifyKind(updated.PublishedAt, DateTimeKind.Utc);
    article.ImageUrl = updated.ImageUrl;
    article.UpdatedAt = DateTime.UtcNow;

    await db.SaveChangesAsync();
    return TypedResults.Ok(article);
}

static async Task<IResult> NewsDelete(Guid id, ApiServiceContext db)
{
    var article = await db.NewsArticles.FindAsync(id);
    if (article is null) return TypedResults.NotFound();

    db.NewsArticles.Remove(article);
    await db.SaveChangesAsync();
    return TypedResults.NoContent();
}

static async Task<IResult> NewsPublish(Guid id, ApiServiceContext db)
{
    var article = await db.NewsArticles.FindAsync(id);
    if (article is null) return TypedResults.NotFound();

    article.IsPublished = true;
    article.PublishedAt = DateTime.UtcNow;
    article.UpdatedAt = DateTime.UtcNow;

    await db.SaveChangesAsync();
    return TypedResults.Ok(article);
}

// ══════════════════════════════════════════════════════════════════════════════
// EVENTS HANDLERS
// ══════════════════════════════════════════════════════════════════════════════

// Un événement non public (réunion interne, conseil de classe…) n'est visible que des administrateurs et éditeurs :
// IsPublic n'était jamais filtré, et ces événements s'affichaient sur le site public.
static async Task<IResult> EventsGetAll(ApiServiceContext db, ClaimsPrincipal user, string? type = null)
{
    var query = db.Events.AsQueryable();
    if (!ContentPolicy.CanEdit(user))
        query = query.Where(e => e.IsPublic);
    if (!string.IsNullOrEmpty(type))
        query = query.Where(e => e.Type == type);

    return TypedResults.Ok(await query.OrderBy(e => e.StartDate).ToListAsync());
}

static async Task<IResult> EventsGetUpcoming(ApiServiceContext db, ClaimsPrincipal user, int limit = 5)
{
    var now = DateTime.UtcNow;
    var query = db.Events.Where(e => e.StartDate >= now);
    if (!ContentPolicy.CanEdit(user))
        query = query.Where(e => e.IsPublic);

    var events = await query
        .OrderBy(e => e.StartDate)
        .Take(Math.Clamp(limit, 1, 50))
        .ToListAsync();

    return TypedResults.Ok(events);
}

static async Task<IResult> EventsGetById(Guid id, ApiServiceContext db, ClaimsPrincipal user)
{
    var ev = await db.Events.FindAsync(id);
    return ev is null || (!ev.IsPublic && !ContentPolicy.CanEdit(user)) ? TypedResults.NotFound() : TypedResults.Ok(ev);
}

static async Task<IResult> EventsCreate(SchoolEvent ev, ApiServiceContext db)
{
    ev.Id = Guid.NewGuid();
    ev.CreatedAt = DateTime.UtcNow;
    ev.StartDate = DateTime.SpecifyKind(ev.StartDate, DateTimeKind.Utc);
    if (ev.EndDate.HasValue)
        ev.EndDate = DateTime.SpecifyKind(ev.EndDate.Value, DateTimeKind.Utc);
    db.Events.Add(ev);
    await db.SaveChangesAsync();
    return TypedResults.Created($"/api/events/{ev.Id}", ev);
}

static async Task<IResult> EventsUpdate(Guid id, SchoolEvent updated, ApiServiceContext db)
{
    var ev = await db.Events.FindAsync(id);
    if (ev is null) return TypedResults.NotFound();

    ev.Title = updated.Title;
    ev.Description = updated.Description;
    ev.Location = updated.Location;
    ev.StartDate = DateTime.SpecifyKind(updated.StartDate, DateTimeKind.Utc);
    ev.EndDate = updated.EndDate.HasValue ? DateTime.SpecifyKind(updated.EndDate.Value, DateTimeKind.Utc) : null;
    ev.Type = updated.Type;
    ev.IsPublic = updated.IsPublic;
    ev.ImageUrl = updated.ImageUrl;

    await db.SaveChangesAsync();
    return TypedResults.Ok(ev);
}

static async Task<IResult> EventsDelete(Guid id, ApiServiceContext db)
{
    var ev = await db.Events.FindAsync(id);
    if (ev is null) return TypedResults.NotFound();

    db.Events.Remove(ev);
    await db.SaveChangesAsync();
    return TypedResults.NoContent();
}

// ══════════════════════════════════════════════════════════════════════════════
// SPEECHES HANDLERS
// ══════════════════════════════════════════════════════════════════════════════

static async Task<IResult> SpeechesGetAll(ApiServiceContext db) =>
    TypedResults.Ok(await db.Speeches.OrderByDescending(s => s.DeliveredAt).ToListAsync());

static async Task<IResult> SpeechesGetLatest(ApiServiceContext db)
{
    var speech = await db.Speeches.OrderByDescending(s => s.DeliveredAt).FirstOrDefaultAsync();
    return speech is null ? TypedResults.NotFound() : TypedResults.Ok(speech);
}

static async Task<IResult> SpeechesGetById(Guid id, ApiServiceContext db)
{
    var speech = await db.Speeches.FindAsync(id);
    return speech is null ? TypedResults.NotFound() : TypedResults.Ok(speech);
}

static async Task<IResult> SpeechesCreate(Speech speech, ApiServiceContext db)
{
    speech.Id = Guid.NewGuid();
    speech.CreatedAt = DateTime.UtcNow;
    // Une date sans fuseau est refusée par PostgreSQL (timestamptz) : même traitement qu'à la modification
    speech.DeliveredAt = DateTime.SpecifyKind(speech.DeliveredAt, DateTimeKind.Utc);
    db.Speeches.Add(speech);
    await db.SaveChangesAsync();
    return TypedResults.Created($"/api/speeches/{speech.Id}", speech);
}

static async Task<IResult> SpeechesUpdate(Guid id, Speech updated, ApiServiceContext db)
{
    var speech = await db.Speeches.FindAsync(id);
    if (speech is null) return TypedResults.NotFound();

    speech.Title = updated.Title;
    speech.Content = updated.Content;
    speech.Excerpt = updated.Excerpt;
    speech.Occasion = updated.Occasion;
    speech.DeliveredAt = DateTime.SpecifyKind(updated.DeliveredAt, DateTimeKind.Utc);
    speech.AuthorName = updated.AuthorName;
    speech.AuthorRole = updated.AuthorRole;
    speech.AvatarUrl = updated.AvatarUrl;

    await db.SaveChangesAsync();
    return TypedResults.Ok(speech);
}

static async Task<IResult> SpeechesDelete(Guid id, ApiServiceContext db)
{
    var speech = await db.Speeches.FindAsync(id);
    if (speech is null) return TypedResults.NotFound();

    db.Speeches.Remove(speech);
    await db.SaveChangesAsync();
    return TypedResults.NoContent();
}

// ══════════════════════════════════════════════════════════════════════════════
// ACTIVITIES HANDLERS
// ══════════════════════════════════════════════════════════════════════════════

static async Task<IResult> ActivitiesGetAll(ApiServiceContext db, ClaimsPrincipal user, string? category = null, bool includeInactive = false)
{
    var query = db.Activities.AsQueryable();
    if (!string.IsNullOrEmpty(category))
        query = query.Where(a => a.Category == category);

    // Les activités suspendues restent visibles dans l'administration
    if (!(includeInactive && ContentPolicy.CanEdit(user)))
        query = query.Where(a => a.IsActive);

    return TypedResults.Ok(await query.OrderBy(a => a.Name).ToListAsync());
}

static async Task<IResult> ActivitiesGetById(Guid id, ApiServiceContext db)
{
    var activity = await db.Activities.FindAsync(id);
    return activity is null ? TypedResults.NotFound() : TypedResults.Ok(activity);
}

static async Task<IResult> ActivitiesCreate(SchoolActivity activity, ApiServiceContext db)
{
    activity.Id = Guid.NewGuid();
    activity.CreatedAt = DateTime.UtcNow;
    db.Activities.Add(activity);
    await db.SaveChangesAsync();
    return TypedResults.Created($"/api/activities/{activity.Id}", activity);
}

static async Task<IResult> ActivitiesUpdate(Guid id, SchoolActivity updated, ApiServiceContext db)
{
    var activity = await db.Activities.FindAsync(id);
    if (activity is null) return TypedResults.NotFound();

    activity.Name = updated.Name;
    activity.Description = updated.Description;
    activity.Category = updated.Category;
    activity.Schedule = updated.Schedule;
    activity.ResponsibleTeacher = updated.ResponsibleTeacher;
    activity.ImageUrl = updated.ImageUrl;
    activity.IsActive = updated.IsActive;

    await db.SaveChangesAsync();
    return TypedResults.Ok(activity);
}

static async Task<IResult> ActivitiesDelete(Guid id, ApiServiceContext db)
{
    var activity = await db.Activities.FindAsync(id);
    if (activity is null) return TypedResults.NotFound();

    db.Activities.Remove(activity);
    await db.SaveChangesAsync();
    return TypedResults.NoContent();
}

// ══════════════════════════════════════════════════════════════════════════════
// HIERARCHY HANDLERS
// ══════════════════════════════════════════════════════════════════════════════

static async Task<IResult> HierarchyGetAll(ApiServiceContext db) =>
    TypedResults.Ok(await db.Hierarchies.OrderBy(h => h.Role).ToListAsync());

static async Task<IResult> HierarchyGetById(int id, ApiServiceContext db)
{
    var member = await db.Hierarchies.FindAsync(id);
    return member is null ? TypedResults.NotFound() : TypedResults.Ok(member);
}

static async Task<IResult> HierarchyGetByRole(string role, ApiServiceContext db)
{
    var members = await db.Hierarchies
        .Where(h => h.Role.ToLower() == role.ToLower())
        .ToListAsync();
    return TypedResults.Ok(members);
}

static async Task<IResult> HierarchyCreate(Hierarchy member, ApiServiceContext db)
{
    db.Hierarchies.Add(member);
    await db.SaveChangesAsync();
    return TypedResults.Created($"/api/hierarchy/{member.Id}", member);
}

static async Task<IResult> HierarchyUpdate(int id, Hierarchy updated, ApiServiceContext db)
{
    var member = await db.Hierarchies.FindAsync(id);
    if (member is null) return TypedResults.NotFound();

    member.Role = updated.Role;
    member.Description = updated.Description;
    member.Department = updated.Department;
    member.Specialization = updated.Specialization;
    member.Name = updated.Name;
    member.PreName = updated.PreName;
    member.Email = updated.Email;
    member.Citation = updated.Citation;
    member.ImageUrl = updated.ImageUrl;

    await db.SaveChangesAsync();
    return TypedResults.Ok(member);
}

static async Task<IResult> HierarchyDelete(int id, ApiServiceContext db)
{
    var member = await db.Hierarchies.FindAsync(id);
    if (member is null) return TypedResults.NotFound();

    db.Hierarchies.Remove(member);
    await db.SaveChangesAsync();
    return TypedResults.NoContent();
}

// ══════════════════════════════════════════════════════════════════════════════
// UTILS
// ══════════════════════════════════════════════════════════════════════════════

static string GenerateSlug(string title) =>
    title.ToLower()
         .Replace(" ", "-")
         .Replace("é", "e").Replace("è", "e").Replace("ê", "e")
         .Replace("à", "a").Replace("â", "a")
         .Replace("ù", "u").Replace("û", "u")
         .Replace("ô", "o").Replace("î", "i")
         .Replace("ç", "c");

/// <summary>Politiques d'écriture du contenu du site.</summary>
static class ContentPolicy
{
    /// <summary>Coordonnées de l'établissement : administrateurs seulement.</summary>
    public const string Admin = "ContentAdmin";

    /// <summary>Actualités, événements, activités, équipe, images : administrateurs et éditeurs.</summary>
    public const string Editor = "ContentEditor";

    public static bool CanEdit(ClaimsPrincipal user) =>
        user.HasClaim("admin", "true") || user.HasClaim("site_editor", "true");
}
