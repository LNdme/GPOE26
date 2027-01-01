using System.Text;
using Chat.Data;
using Chat.Endpoints;
using Chat.Service;
using GPOE26.ActivityEvents;
using GPOE26.Agent.Abstractions;
using GPOE26.Agent.Execution;
using GPOE26.Models;
using GPOE26.Agent.Runtime.Maf;
using GPOE26.Agent.Runtime.Mcp;
using GPOE26.ServiceDefaults.Llm;
using GPOE26.ServiceDefaults.Storage;
using GPOE26.Workspaces.Abstractions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.Services.AddObjectStorage(builder.Configuration, builder.Environment);
builder.Services.AddControllers();
builder.Services.AddOpenApi();




builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Chat API",
        Description = "Tuteur IA, assistant enseignant et mémoire des agents",
        Version = "v1"
    });
    // Indiquer à Swagger que les endpoints nécessitent un Bearer token

});

// ─── Tuteur IA de l'espace d'apprentissage : discussions conservées en base ───
var chatConnStr = builder.Configuration.GetConnectionString("ChatDB")
    ?? throw new InvalidOperationException("No connection string for ChatDB");
builder.Services.AddDbContext<TutorContext>(options => options.UseNpgsql(chatConnStr));

// LLM compatible OpenAI (OpenRouter par défaut, modèles gratuits avec repli) : section "LLM"
builder.AddLlmClient();

// Services Cours (contenu du cours), User (abonnement) et Quiz (progression), appelés avec le JWT de l'élève.
// Délai court : un service lent ne doit pas bloquer le tuteur (le délai par défaut de HttpClient est de 100 s).
builder.Services.AddHttpContextAccessor();
builder.Services.AddMemoryCache();
var platformTimeout = TimeSpan.FromSeconds(builder.Configuration.GetValue("Services:TimeoutSeconds", 10));
builder.Services.AddHttpClient("cours", c => { c.BaseAddress = new Uri(builder.Configuration["Services:Cours"] ?? "http://localhost:5188"); c.Timeout = platformTimeout; });
builder.Services.AddHttpClient("user", c => { c.BaseAddress = new Uri(builder.Configuration["Services:User"] ?? "http://localhost:5197"); c.Timeout = platformTimeout; });
builder.Services.AddHttpClient("quiz", c => { c.BaseAddress = new Uri(builder.Configuration["Services:Quiz"] ?? "http://localhost:5163"); c.Timeout = platformTimeout; });
// Site de l'établissement (actualités, événements…) : lu par l'agent de l'administration avec le jeton de la personne
builder.Services.AddHttpClient("site", c => { c.BaseAddress = new Uri(builder.Configuration["Services:ApiService"] ?? "http://localhost:5455"); c.Timeout = platformTimeout; });
// Contenu intégral d'articles arXiv (extraction PDF + sommaire) : délai plus long que les appels courts
builder.Services.AddHttpClient("explorer-site", c => { c.BaseAddress = new Uri(builder.Configuration["Services:ApiService"] ?? "http://localhost:5455"); c.Timeout = TimeSpan.FromSeconds(45); });
builder.Services.AddScoped<PlatformClients>();
builder.Services.AddScoped<AiQuota>();
builder.Services.AddHostedService<TutorImageCleanup>();
builder.Services.AddHttpClient<McpAuthorizationClient>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["Services:User"] ?? "http://localhost:5197");
    client.Timeout = TimeSpan.FromSeconds(5);
});
builder.Services.AddWorkspaceContextValidation(new Uri(
    builder.Configuration["Services:User"] ?? "http://localhost:5197"));
builder.Services.AddScoped<IMcpPermissionGrantStore>(services =>
    services.GetRequiredService<McpAuthorizationClient>());
builder.Services.AddScoped<IMcpServerProcessOptionsStore>(services =>
    services.GetRequiredService<McpAuthorizationClient>());
builder.Services.AddScoped<TutorCourseToolContext>();
builder.Services.AddScoped<IStudyStudioAgentBackend, HttpStudyStudioAgentBackend>();
builder.Services.AddScoped<TutorCourseToolExecutor>();
builder.Services.AddScoped<IAgentToolExecutor>(sp => sp.GetRequiredService<TutorCourseToolExecutor>());
builder.Services.AddScoped<TutorConversationService>();
builder.Services.AddSingleton<IAgentProfileCatalog>(_ => AgentProfileCatalog.CreateDefault());
builder.Services.AddSingleton<IAgentProfileRouter, AgentProfileRouter>();
var mcpExtensionOptions = builder.Configuration.GetSection("Mcp").Get<McpExtensionCatalogOptions>()
    ?? new McpExtensionCatalogOptions();
var mcpManifests = mcpExtensionOptions.Extensions.Select(extension => extension.ToManifest()).ToArray();
builder.Services.AddSingleton<IAgentExtensionRegistry>(_ => new AgentExtensionRegistry(mcpManifests));
builder.Services.AddSingleton<MafAgentRuntime>();
builder.Services.AddSingleton<IAgentRuntime>(sp => new ObservedAgentRuntime(
    sp.GetRequiredService<MafAgentRuntime>(),
    sp.GetRequiredService<ILogger<ObservedAgentRuntime>>()));
builder.Services.Configure<McpDockerSandboxOptions>(builder.Configuration.GetSection("McpSandbox"));
builder.Services.Configure<CodeSandboxOptions>(builder.Configuration.GetSection("CodeSandbox"));
builder.Services.AddSingleton<IPythonCodeSandbox, DockerPythonSandbox>();
builder.Services.AddSingleton<IMcpDockerEgressNetworkManager, DockerMcpEgressNetworkManager>();
builder.Services.AddSingleton<IMcpSandboxClientFactory, DockerMcpSandboxClientFactory>();
builder.Services.AddScoped<IMcpReadOnlyAdapter, ReadOnlyMcpProcessAdapter>();

// Mémoire des agents : relue à chaque question, consolidée en arrière-plan après chaque échange
builder.Services.AddScoped<AgentMemoryStore>();
builder.Services.AddScoped<AgentContextService>();
builder.Services.AddScoped<CourseIndex>();   // passages des cours pour le tuteur (H12)
builder.Services.AddSingleton<AgentReflectionQueue>();
builder.Services.AddHostedService<AgentReflectionWorker>();
builder.Services.AddHostedService<TutorReflectionScheduler>();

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
            RoleClaimType = "role",
            NameClaimType = "username"
        };
        options.MapInboundClaims = false;
    });
builder.Services.AddAuthorization();

// Brouillon de cours (/chat/draft) : passe par GatewayLlmService (derrière FeatureFlags:ModelsGateway)
// avec repli transparent sur CompatibleLlmService pendant la coexistence.
builder.Services.AddActivityOutbox<TutorContext>(builder.Configuration, producerName: "chat-service");
builder.Services.AddActivityAnalytics<TutorContext>();
builder.Services.AddModelsGateway<TutorContext>(builder.Configuration);
builder.Services.AddAgentExecution<TutorContext>(builder.Configuration);
builder.Services.AddScoped<CompatibleLlmService>();
builder.Services.AddScoped<ILlmService, GatewayLlmService>();

var app = builder.Build();
// Version de chaque consigne (Chat/Agents/Prompts) : relie un comportement observé à un texte précis
app.Logger.LogInformation("Consignes des agents : {Versions}", Chat.Agents.PromptLibrary.Describe());

app.MapDefaultEndpoints();

using (var scope = app.Services.CreateScope())
{
    await TutorSchema.EnsureAsync(scope.ServiceProvider.GetRequiredService<TutorContext>());
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwagger();
    app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "Chat API V1"));
}

// Un service dont dépend la réponse ne répond pas : 503 et un message honnête (pas « réservé aux abonnés »)
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (PlatformUnavailableException ex) when (!context.Response.HasStarted)
    {
        app.Logger.LogWarning(ex.InnerException, "Service indisponible : {Message}", ex.Message);
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new { message = ex.Message });
    }
});
// En développement, les services s'appellent en HTTP avec un JWT : une redirection vers HTTPS
// ferait retirer l'en-tête Authorization par HttpClient, et chaque appel finirait en 401.
if (!app.Environment.IsDevelopment())
    app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapTutorEndpoints();
app.MapPaperAssistantEndpoints();
app.MapProjectAssistantEndpoints();
app.MapAgentEndpoints();
app.MapInsightEndpoints();
app.MapSiteAgentEndpoints();
app.MapModelsGatewayEndpoints();
app.MapAgentExecutionEndpoints();
app.MapAnalyticsEndpoints();

app.Run();
