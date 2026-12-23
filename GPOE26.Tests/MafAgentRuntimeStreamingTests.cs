using System.Net.Http;
using System.Runtime.CompilerServices;
using GPOE26.Agent.Abstractions;
using GPOE26.Agent.Runtime.Maf;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace GPOE26.Tests;

public sealed class MafAgentRuntimeStreamingTests
{
    private static IConfiguration BuildConfig(string models) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LLM:BaseUrl"] = "http://localhost:11434/v1",
                ["LLM:ApiKey"] = "test-key",
                ["LLM:Models"] = models
            })
            .Build();

    private static AgentRunRequest CreateRequest(AgentProfileDefinition? profile = null, string? learnerLevel = "Chercheur") =>
        new(
            RunId: "run-stream-1",
            ConversationId: Guid.NewGuid(),
            Profile: profile ?? new AgentProfileDefinition(
                AgentProfileIds.SimulationAndCoding,
                "Codage & simulations",
                "Description",
                "Instructions de test.",
                []),
            PresentationContext: new AgentPresentationContext(
                LearnerLevel: learnerLevel,
                Subject: "Physique",
                CourseTitle: "Optique ondulatoire",
                Language: "fr",
                ReferenceContent: "[C1]\n[p. 2]\nFormule des interférences."),
            History: [],
            UserMessage: "Crée une simulation d'interférences.",
            Attachments: []);

    [Fact]
    public async Task StreamsIncrementalDeltasAndCompletes()
    {
        var runtime = new MafAgentRuntime(
            BuildConfig("model-a"),
            NullLogger<MafAgentRuntime>.Instance,
            (model, _, _, _, _, _, _, ct) => StreamChunks(["Bonjour ", "le ", "monde [C1, p. 2]."], ct));

        var events = new List<AgentRunEvent>();
        await foreach (var ev in runtime.RunAsync(CreateRequest(), new StubToolExecutor(), TestContext.Current.CancellationToken))
            events.Add(ev);

        var deltas = events.OfType<AgentTextDelta>().Select(d => d.Text).ToArray();
        Assert.Equal(["Bonjour ", "le ", "monde [C1, p. 2]."], deltas);

        var completed = Assert.Single(events.OfType<AgentRunCompleted>());
        Assert.Equal("Bonjour le monde [C1, p. 2].", completed.Result.Answer);

        var attemptCompleted = Assert.Single(events.OfType<AgentModelAttemptCompleted>());
        Assert.True(attemptCompleted.Succeeded);
        Assert.Equal("model-a", attemptCompleted.Model);
    }

    [Fact]
    public async Task FallsBackToNextModelWhenFirstFailsBeforeAnyDelta()
    {
        var attemptedModels = new List<string>();
        var runtime = new MafAgentRuntime(
            BuildConfig("model-1, model-2"),
            NullLogger<MafAgentRuntime>.Instance,
            (model, _, _, _, _, _, _, ct) =>
            {
                attemptedModels.Add(model);
                return model == "model-1"
                    ? ThrowImmediately(new HttpRequestException("503 upstream"), ct)
                    : StreamChunks(["Réponse ", "de secours."], ct);
            });

        var events = new List<AgentRunEvent>();
        await foreach (var ev in runtime.RunAsync(CreateRequest(), new StubToolExecutor(), TestContext.Current.CancellationToken))
            events.Add(ev);

        Assert.Equal(["model-1", "model-2"], attemptedModels);
        Assert.Equal(["Réponse ", "de secours."], events.OfType<AgentTextDelta>().Select(d => d.Text).ToArray());
        var completed = Assert.Single(events.OfType<AgentRunCompleted>());
        Assert.Equal("Réponse de secours.", completed.Result.Answer);
    }

    [Fact]
    public async Task DoesNotFallBackAfterPartialDeltaWasStreamed()
    {
        var attemptedModels = new List<string>();
        var runtime = new MafAgentRuntime(
            BuildConfig("model-1, model-2"),
            NullLogger<MafAgentRuntime>.Instance,
            (model, _, _, _, _, _, _, ct) =>
            {
                attemptedModels.Add(model);
                return StreamThenThrow(["Début partiel..."], new HttpRequestException("connection reset"), ct);
            });

        var events = new List<AgentRunEvent>();
        await foreach (var ev in runtime.RunAsync(CreateRequest(), new StubToolExecutor(), TestContext.Current.CancellationToken))
            events.Add(ev);

        Assert.Equal(["model-1"], attemptedModels);
        Assert.Single(events.OfType<AgentTextDelta>());
        Assert.Empty(events.OfType<AgentRunCompleted>());
        var failed = Assert.Single(events.OfType<AgentRunFailed>());
        Assert.Equal("model_unavailable", failed.Code);
    }

    [Fact]
    public async Task DoesNotFallBackAfterToolExecutionStartedAndEmitsToolEventsLive()
    {
        var attemptedModels = new List<string>();
        var toolExecutor = new StubToolExecutor(
            new AgentToolDefinition("cours.read_current", "Lit le cours", """{"type":"object","properties":{}}"""));
        var profile = new AgentProfileDefinition(
            AgentProfileIds.Pedagogical,
            "Tuteur",
            "Description",
            "Instructions.",
            ["cours.read_current"]);

        var runtime = new MafAgentRuntime(
            BuildConfig("model-1, model-2"),
            NullLogger<MafAgentRuntime>.Instance,
            (model, _, _, _, _, _, functions, ct) =>
            {
                attemptedModels.Add(model);
                return InvokeToolThenThrow(functions, new HttpRequestException("stream broken after tool"), ct);
            });

        var events = new List<AgentRunEvent>();
        await foreach (var ev in runtime.RunAsync(CreateRequest(profile), toolExecutor, TestContext.Current.CancellationToken))
            events.Add(ev);

        Assert.Equal(["model-1"], attemptedModels);
        Assert.Single(events.OfType<AgentToolExecutionStarted>());
        Assert.Single(events.OfType<AgentToolExecutionCompleted>());
        Assert.Single(events.OfType<AgentRunFailed>());
    }

    [Fact]
    public void BuildInstructionsUsesUniversalLabelsWithoutHardcodedSchoolRole()
    {
        var instructions = MafAgentRuntime.BuildInstructions(CreateRequest(learnerLevel: "Ingénieur R&D"));

        Assert.Contains("Niveau / contexte : Ingénieur R&D.", instructions);
        Assert.Contains("Cours ou document : « Optique ondulatoire ».", instructions);
        Assert.Contains("<contenu_de_reference>", instructions);
        Assert.DoesNotContain("Niveau de l'élève", instructions, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("camerounais", instructions, StringComparison.OrdinalIgnoreCase);
    }

    private static async IAsyncEnumerable<string> StreamChunks(
        IEnumerable<string> chunks,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var chunk in chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return chunk;
        }
    }

    private static async IAsyncEnumerable<string> ThrowImmediately(
        Exception error,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        throw error;
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    private static async IAsyncEnumerable<string> StreamThenThrow(
        IEnumerable<string> chunks,
        Exception error,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var chunk in chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return chunk;
        }
        throw error;
    }

    private static async IAsyncEnumerable<string> InvokeToolThenThrow(
        IReadOnlyList<MafAgentToolFunction> functions,
        Exception error,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await functions[0].InvokeAsync(new Microsoft.Extensions.AI.AIFunctionArguments(), cancellationToken);
        throw error;
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    private sealed class StubToolExecutor(params AgentToolDefinition[] tools) : IAgentToolExecutor
    {
        public IReadOnlyList<AgentToolDefinition> Tools { get; } = tools;

        public Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken cancellationToken) =>
            Task.FromResult(new AgentToolResult("[C1]\n[p. 1]\nContenu du cours."));
    }
}
