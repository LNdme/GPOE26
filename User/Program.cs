using GPOE26.ActivityEvents;
using GPOE26.Identity;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using System.Security.Claims;
using System.Text;
using User.Data;
using User.DTOs;
using GPOE26.Workspaces.Abstractions;
using User.Endpoints;
using User.Helper;
using User.Model;
using User.Service;

var builder = WebApplication.CreateBuilder(args);



// ─── Aspire ───────────────────────────────────────────────────────────────────
builder.AddServiceDefaults();

// ─── Base de données ──────────────────────────────────────────────────────────
// ⚠️ BUG CORRIGÉ : on n'utilise plus GetConnectionString + AddDbContext manuellement.
//
// Avant (incorrect avec Aspire) :
//   var lol = builder.Configuration.GetConnectionString("UserDB");
//   builder.Services.AddDbContext<UserContext>(op => op.UseNpgsql(lol));
//
// Après (correct) :
var userConnStr = builder.Configuration.GetConnectionString("UserDB")
    ?? throw new InvalidOperationException("No connection string for UserDB");

builder.Services.AddDbContext<UserContext>(options =>
    options.UseNpgsql(userConnStr));



/*
var lol = builder.Configuration.GetConnectionString("UserDB");
builder.Services.AddDbContext<UserContext>(op => op.UseNpgsql(lol));
*/




// Add services to the container.

//builder.Services.AddControllers();
builder.Services.ConfigureHttpJsonOptions(options => {
    options.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
});
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "User API", Description = "API de gestion des comptes", Version = "v1" });
});



builder.Services.AddScoped<Jwtservice>();
builder.Services.AddScoped<SubscriptionService>();
builder.Services.AddScoped<ProfileService>();   // profil et jeton : droits et casquettes (lot P3)
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient<PlanCatalogClient>(client =>
    client.BaseAddress = new Uri(builder.Configuration["Services:ApiService"] ?? "http://localhost:5455"));
builder.Services.AddScoped<ClassroomService>();
builder.Services.AddScoped<SpaceService>();
builder.Services.AddScoped<AccessCodeService>();
builder.Services.AddScoped<VisibilityService>();   // lot J3 : qui voit quoi, retraits de partage
builder.Services.AddScoped<WorkspaceService>();
builder.Services.Configure<EmailOptions>(builder.Configuration.GetSection("Email"));
builder.Services.AddSingleton<IEmailSender, SmtpOrLoggingEmailSender>();
builder.Services.AddScoped<AccountRecoveryService>();
builder.Services.AddDataProtection();
builder.Services.AddScoped<McpAuthorizationService>();
builder.Services.AddScoped<GPOE26.Agent.Abstractions.IMcpPermissionGrantStore>(
    services => services.GetRequiredService<McpAuthorizationService>());
builder.Services.AddScoped<GPOE26.Agent.Abstractions.IMcpServerProcessOptionsStore>(
    services => services.GetRequiredService<McpAuthorizationService>());
builder.Services.AddActivityOutbox<UserContext>(builder.Configuration, producerName: "user-service");
builder.Services.AddIdentityV2<UserContext>(builder.Configuration);

// Applique les [Required], [MinLength]… des DTOs aux Minimal APIs (sinon ils sont ignorés)
builder.Services.AddValidation();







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
            ClockSkew = TimeSpan.Zero,
            // Les claims gardent leur nom court du JWT ("sub", "role"…)
            RoleClaimType = "role",
            NameClaimType = "username"
        };
        options.MapInboundClaims = false;
    });

builder.Services.AddRolePolicies();




var app = builder.Build();

app.MapDefaultEndpoints();

// Configure the HTTP request pipeline.


// Création / mise à niveau du schéma au démarrage (idempotent, cf. Data/UserSchema.cs).
// En prod, préférer une migration explicite dans le pipeline CI/CD.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<UserContext>();
    await UserSchema.EnsureAsync(db);
    await UserSeeder.SeedAsync(db, app.Environment.IsDevelopment());
    await AdminBootstrap.PromoteConfiguredAdminsAsync(db, app.Configuration, app.Logger);
    // Après le jeu de démonstration, pour qu'il soit repris comme le reste
    await UserDataMigrations.RunAsync(db, app.Logger);
    // Les classes créées ou déplacées ci-dessus rejoignent leur espace de travail sans attendre le prochain démarrage
    await UserSchema.AlignWorkspacesAsync(db);
    // Lot P4 : nettoyage des abonnements « en attente de paiement » orphelins de plus de 30 jours
    var subs = scope.ServiceProvider.GetRequiredService<SubscriptionService>();
    var removedPending = await subs.CleanupStalePendingAsync();
    if (removedPending > 0)
        app.Logger.LogInformation("Nettoyage P4 : {Count} abonnement(s) en attente de paiement (> 30 j) supprimé(s).", removedPending);
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    // ⚠️ BUG CORRIGÉ : AddSwaggerGen était enregistré mais UseSwagger/UseSwaggerUI
    // étaient absents du pipeline → /swagger était inaccessible
    app.UseSwagger();
    app.UseSwaggerUI(c =>
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "User API V1"));
}





// En développement, les services s'appellent en HTTP avec un JWT : une redirection vers HTTPS
// ferait retirer l'en-tête Authorization par HttpClient, et chaque appel finirait en 401.
if (!app.Environment.IsDevelopment())
    app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();








// ─── Minimal API ──────────────────────────────────────────────────────────────
var auth = app.MapGroup("/auth").WithTags("Auth");

// ── POST /auth/register ───────────────────────────────────────────────────────
// Inscription universelle : les capacités sont attribuées après l'inscription dans les espaces.
auth.MapPost("/register", async (RegisterRequest req, UserContext db, Jwtservice jwt, ProfileService profiles,
    SubscriptionService subs, WorkspaceService workspaces, IOutboxWriter outbox) =>
{
    var role = RegistrationRules.ResolveNewAccountRole(req.Role);

    // Vérifications unicité
    if (await db.AppUsers.AnyAsync(u => u.Email == req.Email.ToLower()))
        return Results.Conflict(new { message = "Un compte avec cet email existe déjà." });

    if (await db.AppUsers.AnyAsync(u => u.Username == req.Username))
        return Results.Conflict(new { message = "Ce nom d'utilisateur est déjà pris." });

    // Les classes se rejoignent avec un code personnel (page « J'ai un code »), plus avec un code de classe commun
    if (!string.IsNullOrWhiteSpace(req.InviteCode))
        return Results.BadRequest(new { message = "Les codes de classe ne servent plus : entrez avec le code personnel (GP-…) que vous a donné votre établissement ou votre enseignant, sur la page « J'ai un code »." });

    if (req.StartTrial)
        return Results.BadRequest(new { message = "L'accès d'un espace doit être activé après l'inscription." });

    Guid? keyOrganizationId = null;
    if (req.SubscriptionKey is not null)
    {
        var (error, key) = await subs.CheckKeyAsync(req.SubscriptionKey, role);
        if (error != RedeemError.None)
            return Results.BadRequest(new { message = SubscriptionService.Message(error) });
        keyOrganizationId = key?.Subscription.OrganizationId;
    }


    var user = new AppUser
    {
        Email = req.Email.ToLower(),
        Username = req.Username,
        PasswordHash = BCrypt.Net.BCrypt.HashPassword(req.Password),
        Role = role,
        Level = req.Level,
        Specialite = null,
        Filiere = req.Filiere,
        Stage = req.Stage,
        Language = req.Language,
        SubSystem = req.SubSystem,
        ExamTarget = req.ExamTarget,
        ExamDate = req.ExamDate,
        FocusSubjects = req.FocusSubjects ?? new(),
        DailyStudyMinutes = req.DailyStudyMinutes,
        TeachingSubjects = new(),
        TeachingContext = null,
        OrganizationName = null,
        // Établissement de la clé, connu dès maintenant (la clé est activée plus bas)
        OrganizationId = keyOrganizationId,
        LinkCode = await ParentEndpoints.UniqueLinkCodeAsync(db),
        LastLoginAt = DateTime.UtcNow   // l'inscription ouvre la première session
    };
    LearningContextRules.ApplyAtRegistration(user, req.Country, req.TimeZone, req.EducationSystem, req.LevelBand, req.Goal);
    db.AppUsers.Add(user);
    await db.SaveChangesAsync();
    var activeWorkspace = await workspaces.EnsurePersonalWorkspaceAsync(user.Id);

    if (req.SubscriptionKey is not null)
        await subs.RedeemAsync(user, req.SubscriptionKey);

    if (user.OrganizationId is { } organizationId)
    {
        activeWorkspace = (await workspaces.GetMineAsync(user.Id))
            .FirstOrDefault(workspace => workspace.OrganizationId == organizationId)
            ?? activeWorkspace;
    }

    outbox.Stage(
        eventType: ActivityEventTypes.UserRegisteredV1,
        aggregateType: "User",
        aggregateId: user.Id.ToString(),
        payload: new
        {
            method = "local",
            role = user.Role.ToString(),
            hasEmail = !string.IsNullOrWhiteSpace(user.Email)
        },
        userId: user.Id,
        workspaceId: activeWorkspace.Id);

    await db.SaveChangesAsync();

    return Results.Created("/auth/me", await profiles.AuthAsync(user, activeWorkspace: activeWorkspace));
})
.WithSummary("Créer un compte")
.Produces<AuthResponse>(201)
.Produces(409)
.Produces(400);

// ── POST /auth/login ──────────────────────────────────────────────────────────
auth.MapPost("/login", async (
    LoginRequest req,
    UserContext db,
    Jwtservice jwt,
    ProfileService profiles,
    SubscriptionService subs,
    WorkspaceService workspaces,
    IOutboxWriter outbox) =>
{
    // Adresse e-mail ou nom d'utilisateur (élève entré par son code, sans adresse)
    var login = req.Email.Trim();
    // Le nom d'utilisateur est retrouvé tel quel, sinon sans tenir compte des majuscules s'il n'y a qu'un compte possible.
    var user = login.Contains('@')
        ? await db.AppUsers.FirstOrDefaultAsync(u => u.Email == login.ToLower())
        : await db.AppUsers.FirstOrDefaultAsync(u => u.Username == login)
          ?? (await db.AppUsers.Where(u => u.Username.ToLower() == login.ToLower()).Take(2).ToListAsync()) switch
             {
                 [var only] => only,
                 _ => null
             };

    // Message identique que l'email soit inconnu ou que le mdp soit faux
    // → ne pas indiquer à un attaquant lequel des deux est incorrect
    if (user is null || string.IsNullOrEmpty(user.PasswordHash) || !BCrypt.Net.BCrypt.Verify(req.Password, user.PasswordHash))
        return Results.Unauthorized();

    user.LastLoginAt = DateTime.UtcNow;
    outbox.Stage(
        eventType: ActivityEventTypes.UserLoggedInV1,
        aggregateType: "User",
        aggregateId: user.Id.ToString(),
        payload: new
        {
            method = "local",
            identifierKind = login.Contains('@') ? "email" : "username"
        },
        userId: user.Id);
    await db.SaveChangesAsync();
    var activeWorkspace = await workspaces.DefaultForAsync(user);

    return Results.Ok(await profiles.AuthAsync(user, activeWorkspace: activeWorkspace));
})
.WithSummary("Se connecter")
.Produces<AuthResponse>()
.Produces(401);

// ── POST /auth/refresh ────────────────────────────────────────────────────────
// Prolonge la session : un jeton encore valide est échangé contre un neuf, sans ressaisir le mot de passe.
// Sans cela, la session tombait 60 minutes après la connexion, même en pleine épreuve.
// Le rôle, les droits et la formule sont relus en base : un changement s'applique au renouvellement suivant.
// La session reste bornée (Jwt:MaxSessionHours) : au-delà, il faut se reconnecter.
auth.MapPost("/refresh", async (ClaimsPrincipal principal, UserContext db, Jwtservice jwt, ProfileService profiles, SubscriptionService subs,
    WorkspaceService workspaces) =>
{
    var user = await db.CurrentUserAsync(principal);
    if (user is null) return Results.Unauthorized();

    var signedInAt = Jwtservice.SignedInAt(principal) ?? DateTime.UtcNow;
    if (!Jwtservice.CanRenew(signedInAt, DateTime.UtcNow, jwt.MaxSession))
        return Results.Unauthorized();

    // Le même espace de travail qu'avant le renouvellement, tant que la personne en est membre
    var current = principal.TryGetWorkspaceContext(out var context) ? context!.WorkspaceId : (Guid?)null;
    var activeWorkspace = await workspaces.CurrentOrDefaultAsync(user, current);
    return Results.Ok(await profiles.AuthAsync(user, signedInAt, activeWorkspace));
})
.RequireAuthorization()
.WithSummary("Prolonger la session (jeton neuf, profil à jour)")
.Produces<AuthResponse>()
.Produces(401);

// ── GET /auth/me ──────────────────────────────────────────────────────────────
// Endpoint protégé : le client envoie le JWT dans le header Authorization: Bearer <token>
// On lit les claims du token pour retrouver l'utilisateur
auth.MapGet("/me", async (ClaimsPrincipal principal, UserContext db, ProfileService profiles) =>
{
    var user = await db.CurrentUserAsync(principal);
    return user is null
        ? Results.NotFound()
        : Results.Ok(await profiles.ProfileAsync(user));
})
.RequireAuthorization()
.WithSummary("Profil de l'utilisateur connecté")
.Produces<UserProfileDto>()
.Produces(401);

// ─── Classes, parents, abonnements, administration ────────────────────────────
app.MapIdentityV2Endpoints();
app.MapAccountRecoveryEndpoints();
app.MapClassroomEndpoints();
app.MapParentEndpoints();
app.MapSharingEndpoints();   // lot J3 : /me/history, /me/sharing
app.MapSubscriptionEndpoints();
app.MapAdminEndpoints();
app.MapProfileEndpoints();
app.MapRecommendationEndpoints();
app.MapOrganizationEndpoints();
app.MapStudentEndpoints();
app.MapAccessCodeEndpoints();
app.MapWorkspaceEndpoints();
app.MapMcpRuntimeEndpoints();





app.Run();
