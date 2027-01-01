using GPOE26.ActivityEvents;
using GPOE26.Agent.Execution;
using GPOE26.Models;
using Microsoft.EntityFrameworkCore;

namespace GPOE26.Agent.Worker;

public sealed class AgentWorkerDbContext(DbContextOptions<AgentWorkerDbContext> options)
    : DbContext(options), IAgentExecutionDbContext, IActivityOutboxDbContext, IModelsDbContext
{
    public DbSet<AgentRunRecord> AgentRuns => Set<AgentRunRecord>();
    public DbSet<AgentRunEventRecord> AgentRunEvents => Set<AgentRunEventRecord>();
    public DbSet<AgentRunApprovalRecord> AgentRunApprovals => Set<AgentRunApprovalRecord>();
    public DbSet<AgentRunArtifactRecord> AgentRunArtifacts => Set<AgentRunArtifactRecord>();
    public DbSet<AgentRuntimeProfileRecord> AgentRuntimeProfiles => Set<AgentRuntimeProfileRecord>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<ProcessedActivityEvent> ProcessedActivityEvents => Set<ProcessedActivityEvent>();
    public DbSet<ActivityEventRecord> ActivityEvents => Set<ActivityEventRecord>();

    public DbSet<ModelProviderRecord> ModelProviders => Set<ModelProviderRecord>();
    public DbSet<ModelDefinitionRecord> ModelDefinitions => Set<ModelDefinitionRecord>();
    public DbSet<UserProviderCredential> UserProviderCredentials => Set<UserProviderCredential>();
    public DbSet<WorkspaceModelPolicy> WorkspaceModelPolicies => Set<WorkspaceModelPolicy>();
    public DbSet<ModelRequestRecord> ModelRequests => Set<ModelRequestRecord>();
    public DbSet<ModelUsageRecord> ModelUsageRecords => Set<ModelUsageRecord>();
    public DbSet<ProviderPricingRecord> ProviderPricings => Set<ProviderPricingRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ConfigureActivityOutbox();
        modelBuilder.ConfigureModelsGateway();
        modelBuilder.ConfigureAgentExecution();
    }
}
