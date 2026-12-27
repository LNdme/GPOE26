namespace GPOE26.Agent.Abstractions;

public static class AgentToolNames
{
    public const string ReadCurrentCourse = "cours.read_current";
    public const string McpRead = "mcp.read";
    public const string SimulationValidate = "simulation.validate";
    public const string CodeRunPython = "code.run_python";
    public const string PaperReadSection = "paper.read_section";
    public const string PaperSearch = "paper.search";
    public const string PaperGetFigure = "paper.get_figure";
    public const string PaperCompare = "paper.compare";
    public const string ResearcherProfile = "researcher.profile";
    public const string StudyReadContext = "study.read_context";
    public const string StudySaveNote = "study.save_note";
    public const string StudyUpdateProject = "study.update_project";
}

/// <summary>
/// Provider-neutral tool description. The host must enforce authorization independently
/// of the tool list exposed to the model.
/// </summary>
public sealed record AgentToolDefinition(
    string Name,
    string Description,
    string InputSchemaJson);

public sealed record AgentToolCall(
    string CallId,
    string Name,
    string ArgumentsJson);

public sealed record AgentToolResult(string Content, bool IsError = false);

/// <summary>
/// Executes tools in the trusted application host. Implementations should be scoped to
/// the authenticated request so tool calls cannot select another user's identity.
/// </summary>
public interface IAgentToolExecutor
{
    IReadOnlyList<AgentToolDefinition> Tools { get; }

    Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken cancellationToken);
}
