namespace GPOE26.Agent.Execution;

/// <summary>
/// Machine à états explicite et vérifiée des exécutions d'agents (Phase 4).
/// </summary>
public static class AgentRunStateMachine
{
    private static readonly Dictionary<AgentRunStatus, HashSet<AgentRunStatus>> AllowedTransitions = new()
    {
        [AgentRunStatus.Pending] = [AgentRunStatus.Queued, AgentRunStatus.Cancelled],
        [AgentRunStatus.Queued] = [AgentRunStatus.Provisioning, AgentRunStatus.Cancelled, AgentRunStatus.TimedOut, AgentRunStatus.Failed],
        [AgentRunStatus.Provisioning] = [AgentRunStatus.Running, AgentRunStatus.Queued, AgentRunStatus.Failed, AgentRunStatus.Cancelled, AgentRunStatus.TimedOut],
        [AgentRunStatus.Running] = [AgentRunStatus.WaitingForApproval, AgentRunStatus.Completed, AgentRunStatus.Failed, AgentRunStatus.Cancelled, AgentRunStatus.TimedOut, AgentRunStatus.Queued],
        [AgentRunStatus.WaitingForApproval] = [AgentRunStatus.Queued, AgentRunStatus.Running, AgentRunStatus.Cancelled, AgentRunStatus.TimedOut, AgentRunStatus.Failed],
        [AgentRunStatus.Completed] = [],
        [AgentRunStatus.Failed] = [],
        [AgentRunStatus.Cancelled] = [],
        [AgentRunStatus.TimedOut] = []
    };

    public static bool IsTerminal(AgentRunStatus status) => status is
        AgentRunStatus.Completed or
        AgentRunStatus.Failed or
        AgentRunStatus.Cancelled or
        AgentRunStatus.TimedOut;

    public static bool CanTransition(AgentRunStatus from, AgentRunStatus to) =>
        AllowedTransitions.TryGetValue(from, out var allowed) && allowed.Contains(to);

    public static void EnsureValidTransition(AgentRunStatus from, AgentRunStatus to)
    {
        if (!CanTransition(from, to))
        {
            throw new AgentExecutionException(
                "invalid_run_transition",
                $"Transition d'état interdite pour le run : {from} -> {to}.",
                409);
        }
    }
}

public sealed class AgentExecutionException(string code, string message, int statusCode = 400) : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}
