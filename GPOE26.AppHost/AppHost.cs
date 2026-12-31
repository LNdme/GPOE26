var builder = DistributedApplication.CreateBuilder(args);

// ── JWT partagé : même clé / issuer / audience pour User (émetteur) et les services qui le valident
// Pour une vraie clé : dotnet user-secrets set "Parameters:jwt-key" "<32 caractères au moins>" --project GPOE26.AppHost
// À défaut, la clé d'exemple : les services ne l'acceptent qu'en développement (JwtSigningKey).
var jwtKeyValue = builder.Configuration["Parameters:jwt-key"] is { Length: > 0 } configuredJwtKey
    ? configuredJwtKey
    : "votre_cle_secrete_tres_longue_et_aleatoire_ici_changez_moi_en_production_cle_256_bits";
var jwtIssuer   = "GPOE2026";
var jwtAudience = "GPOE2026Users";

// La clé LLM est facultative pour le démarrage local ; les fonctions IA l'exigent.
// Pour l'activer : dotnet user-secrets set "Parameters:llm-apikey" "<clé>", ou la variable d'environnement
// OPENROUTER_API_KEY (ou LLM_API_KEY) de la machine, déjà lue par start.sh.
var llmApiKey = builder.AddParameter(
    "llm-apikey",
    FirstNonEmpty(builder.Configuration["Parameters:llm-apikey"], builder.Configuration["OPENROUTER_API_KEY"], builder.Configuration["LLM_API_KEY"]),
    secret: true);
var mcpChatServiceKey = builder.AddParameter("mcp-chat-service-key", secret: true);




// ── 1 seul serveur PostgreSQL, toutes les DBs dessus ─────────────────────────
var postgres = builder.AddPostgres("postgres")
    .WithImage("pgvector/pgvector", "pg18")   // PostgreSQL 18 avec la recherche vectorielle des agents
    // Le tag pg18 n'est pas détecté par WithDataVolume ; remonter l'ancien volume au chemin attendu par PostgreSQL 18.
    .WithVolume("gpoe26.apphost-d7acfcd7e9-postgres-data", "/var/lib/postgresql")
    .WithPgAdmin(); // interface admin dispo sur http://localhost:5050

var userDb = postgres.AddDatabase("userdb");
var coursDb = postgres.AddDatabase("coursdb");
var schoolDb = postgres.AddDatabase("LyceeDB");  // ApiService
var quizDb = postgres.AddDatabase("quizdb");     // Quiz : évaluations des enseignants
var chatDb = postgres.AddDatabase("chatdb");     // Chat : discussions avec le tuteur IA






var apiService = builder.AddProject<Projects.GPOE26_ApiService>("apiservice")
    .WithHttpHealthCheck("/health")
    .WithEnvironment("LLM__ApiKey", llmApiKey)         // aperçus IA (AI Overview) d'articles scientifiques
    .WithEnvironment("Jwt__Key", jwtKeyValue)          // écriture du contenu réservée aux administrateurs
    .WithEnvironment("Jwt__Issuer", jwtIssuer)
    .WithEnvironment("Jwt__Audience", jwtAudience)
    .WithReference(schoolDb)
    .WaitFor(schoolDb);

var userService = builder.AddProject<Projects.User>("user")
    .WithEnvironment("Jwt__Key", jwtKeyValue)
    .WithEnvironment("Jwt__Issuer", jwtIssuer)
    .WithEnvironment("Jwt__Audience", jwtAudience)
    .WithEnvironment("Services__ApiService", apiService.GetEndpoint("http"))   // catalogue des formules
    // Premiers administrateurs du site (comptes déjà inscrits) :
    //   dotnet user-secrets set "Parameters:admin-emails" "a@exemple.cm;b@exemple.cm" --project GPOE26.AppHost
    .WithEnvironment("Admin__Emails", builder.Configuration["Parameters:admin-emails"] ?? "")
    .WithEnvironment("Mcp__ChatServiceKey", mcpChatServiceKey)
    .WithReference(userDb)   // ← ajoute
    .WaitFor(userDb)         // ← ajoute
    .WaitFor(apiService);

apiService
    .WithEnvironment("Services__User", userService.GetEndpoint("http"))
    .WithReference(userService);

var coursService = builder.AddProject<Projects.Cours>("cours")
    .WithEnvironment("LLM__ApiKey", llmApiKey)   // mise en forme des PDF
    .WithEnvironment("Jwt__Key", jwtKeyValue)
    .WithEnvironment("Jwt__Issuer", jwtIssuer)
    .WithEnvironment("Jwt__Audience", jwtAudience)
    .WithEnvironment("Services__User", userService.GetEndpoint("http"))   // partage des cours avec les classes
    .WithReference(coursDb)  // ← ajoute
    .WaitFor(coursDb);       // ← ajoute

var chatService = builder.AddProject<Projects.Chat>("chat")
    .WithEnvironment("LLM__ApiKey", llmApiKey)
    .WithEnvironment("Jwt__Key", jwtKeyValue)
    .WithEnvironment("Jwt__Issuer", jwtIssuer)
    .WithEnvironment("Jwt__Audience", jwtAudience)
    .WithEnvironment("Mcp__ChatServiceKey", mcpChatServiceKey)
    .WithEnvironment("Services__User", userService.GetEndpoint("http"))    // abonnement Premium
    .WithEnvironment("Services__ApiService", apiService.GetEndpoint("http"))   // contenu du site, pour l'agent de l'administration
    .WithEnvironment("Services__Cours", coursService.GetEndpoint("http"))  // contenu du cours étudié
    .WithReference(chatDb)
    .WaitFor(chatDb);

builder.AddProject<Projects.GPOE26_Agent_Worker>("agent-worker")
    .WithEnvironment("LLM__ApiKey", llmApiKey)
    .WithReference(chatDb)
    .WaitFor(chatDb);

var quizService = builder.AddProject<Projects.Quiz>("quiz")
    .WithEnvironment("LLM__ApiKey", llmApiKey)
    .WithEnvironment("Jwt__Key", jwtKeyValue)
    .WithEnvironment("Jwt__Issuer", jwtIssuer)
    .WithEnvironment("Jwt__Audience", jwtAudience)
    .WithEnvironment("Services__User", userService.GetEndpoint("http"))   // classes, élèves, parents
    .WithReference(quizDb)
    .WaitFor(quizDb)
    .WaitFor(userService);


chatService.WithEnvironment("Services__Quiz", quizService.GetEndpoint("http"));   // progression de l'élève
quizService.WithEnvironment("Services__Cours", coursService.GetEndpoint("http"));  // texte du cours des exercices générés

// Fournisseur d'IA : OpenRouter par défaut, ou tout service compatible (Ollama local…) via Parameters:llm-baseurl et llm-models
foreach (var service in new[] { apiService, coursService, chatService, quizService })
{
    if (builder.Configuration["Parameters:llm-baseurl"] is { Length: > 0 } baseUrl)
        service.WithEnvironment("LLM__BaseUrl", baseUrl);
    if (builder.Configuration["Parameters:llm-models"] is { Length: > 0 } models)
        service.WithEnvironment("LLM__Models", models);
    if (builder.Configuration["Parameters:llm-vision-models"] is { Length: > 0 } visionModels)
        service.WithEnvironment("LLM__VisionModels", visionModels);
}

// Le site lit Services:* : sans ces adresses il retombait sur localhost et des ports fixes
builder.AddProject<Projects.GPOE26_Web>("webfrontend")
    .WithExternalHttpEndpoints()
    .WithHttpHealthCheck("/health")
    .WithEnvironment("Services__ApiService", apiService.GetEndpoint("http"))
    .WithEnvironment("Services__User", userService.GetEndpoint("http"))
    .WithEnvironment("Services__Cours", coursService.GetEndpoint("http"))
    .WithEnvironment("Services__Chat", chatService.GetEndpoint("http"))
    .WithEnvironment("Services__Quiz", quizService.GetEndpoint("http"))
    .WithReference(apiService)
    .WaitFor(apiService)
    .WithReference(userService)
    .WaitFor(userService)
    .WithReference(coursService)
    .WaitFor(coursService)
    .WithReference(chatService)
    .WaitFor(chatService)
    .WithReference(quizService)
    .WaitFor(quizService);

builder.Build().Run();

static string FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;