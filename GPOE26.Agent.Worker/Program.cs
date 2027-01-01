using GPOE26.ActivityEvents;
using GPOE26.Agent.Execution;
using GPOE26.Agent.Worker;
using GPOE26.Models;
using GPOE26.ServiceDefaults.Storage;
using Microsoft.EntityFrameworkCore;

var builder = Host.CreateApplicationBuilder(args);

builder.AddServiceDefaults();
builder.Services.AddObjectStorage(builder.Configuration, builder.Environment);

var connStr = builder.Configuration.GetConnectionString("ChatDB")
    ?? builder.Configuration.GetConnectionString("AgentsDB")
    ?? throw new InvalidOperationException("Chaîne de connexion ChatDB ou AgentsDB manquante pour GPOE26.Agent.Worker.");

builder.Services.AddDbContext<AgentWorkerDbContext>(opts => opts.UseNpgsql(connStr));
builder.Services.AddActivityOutbox<AgentWorkerDbContext>(builder.Configuration, producerName: "agent-worker");
builder.Services.AddModelsGateway<AgentWorkerDbContext>(builder.Configuration);
builder.Services.AddAgentExecution<AgentWorkerDbContext>(builder.Configuration);
builder.Services.AddHostedService<AgentWorkerService>();

var host = builder.Build();

using (var scope = host.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AgentWorkerDbContext>();
    await ActivitySchemaSql.EnsureSchemaAsync(db);
    await ModelsSchemaSql.EnsureSchemaAsync(db);
    await AgentExecutionSchemaSql.EnsureSchemaAsync(db);
}

await host.RunAsync();
