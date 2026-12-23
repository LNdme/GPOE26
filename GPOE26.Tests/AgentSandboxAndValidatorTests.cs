using System.Security.Claims;
using System.Text.Json;
using Chat.Service;
using GPOE26.Agent.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GPOE26.Tests;

public sealed class AgentSandboxAndValidatorTests
{
    [Fact]
    public void SimulationValidatorAcceptsValidPlotWithPredictAndCheck()
    {
        var input = """
            ```simulation
            {
              "type": "plot",
              "title": "Oscillation amortie",
              "expr": "a*exp(-b*x)*cos(2*pi*x)",
              "params": "a:0.5:3:1, b:0.1:2:0.4",
              "xmin": 0,
              "xmax": 5,
              "caption": "Observez l'amortissement exponentiel.",
              "predict": {
                "question": "Que se passe-t-il si b augmente ?",
                "options": ["L'amplitude décroît plus vite", "L'amplitude augmente"],
                "answer": 0,
                "explain": "Le facteur exp(-b*x) décroît plus rapidement."
              },
              "check": {
                "question": "Quelle est la valeur en x = 0 pour a = 1 ?",
                "answer": 1,
                "tolerance": 0.02,
                "unit": "m"
              }
            }
            ```
            """;

        var result = SimulationScenarioValidator.Validate(input);

        Assert.True(result.Valid, string.Join("; ", result.Errors));
        Assert.Empty(result.Errors);
        Assert.NotNull(result.NormalizedJson);
        Assert.StartsWith("```simulation\n", result.MarkdownBlock);
    }

    [Theory]
    [InlineData("""{"type":"dc-circuit","title":"Pont","topology":"parallel","branches":2,"voltage":12,"R1":100,"R2":220}""")]
    [InlineData("""{"type":"transient","title":"Charge RC","kind":"RC","voltage":5,"R":1000,"C":10}""")]
    [InlineData("""{"type":"young","title":"Fentes d'Young","slit":4,"visibility":0.9}""")]
    [InlineData("""{"type":"qubit","title":"Sphère de Bloch","theta":60,"phi":45}""")]
    public void SimulationValidatorAcceptsAllFiveBuiltInLabTypes(string json)
    {
        var result = SimulationScenarioValidator.Validate(json);

        Assert.True(result.Valid, string.Join("; ", result.Errors));
    }

    [Theory]
    [InlineData("""{"type":"plot","title":"Implicit mul","expr":"2x+1"}""", "multiplication implicite")]
    [InlineData("""{"type":"plot","title":"Multi arg","expr":"sin(x, 2)"}""", "argument unique")]
    [InlineData("""{"type":"plot","title":"Empty call","expr":"sin()"}""", "Jeton inattendu")]
    [InlineData("""{"type":"plot","title":"Unknown var","expr":"k*x"}""", "Variable inconnue")]
    [InlineData("""{"type":"plot","title":"Bad bounds","expr":"x^2","xmin":5,"xmax":2}""", "xmax")]
    [InlineData("""{"type":"dc-circuit","title":"Zero R","R1":0}""", "R1")]
    [InlineData("""{"type":"transient","title":"Bad kind","kind":"LC"}""", "transient.kind")]
    [InlineData("""{"type":"plot","title":"Bad predict","expr":"x","predict":{"question":"Q?","options":["A","B"],"answer":5}}""", "hors bornes")]
    [InlineData("""{"type":"plot","title":"Bad check","expr":"x","check":{"question":"Q?","answer":"nope"}}""", "check.answer")]
    [InlineData("""{"type":"unknown","title":"Nope"}""", "inconnu")]
    public void SimulationValidatorRejectsInvalidScenariosWithActionableErrors(string json, string expectedErrorFragment)
    {
        var result = SimulationScenarioValidator.Validate(json);

        Assert.False(result.Valid);
        Assert.Contains(result.Errors, e => e.Contains(expectedErrorFragment, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DockerPythonSandboxIsFailClosedAndRequiresDigestPinnedImage()
    {
        var disabled = new DockerPythonSandbox(Options.Create(new CodeSandboxOptions()), NullLogger<DockerPythonSandbox>.Instance);
        Assert.False(disabled.IsAvailable);

        var unpinned = new DockerPythonSandbox(
            Options.Create(new CodeSandboxOptions { Enabled = true, Image = "python:3.12-slim" }),
            NullLogger<DockerPythonSandbox>.Instance);
        Assert.False(unpinned.IsAvailable);

        var validOptions = new CodeSandboxOptions
        {
            Enabled = true,
            Image = "python:3.12-slim@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            MemoryLimitMegabytes = 128,
            CpuLimitMilliCores = 500,
            ProcessLimit = 24
        };
        var valid = new DockerPythonSandbox(Options.Create(validOptions), NullLogger<DockerPythonSandbox>.Instance);
        Assert.True(valid.IsAvailable);

        var args = DockerPythonSandbox.BuildDockerArguments(validOptions);
        Assert.Contains("--rm", args);
        Assert.Contains("--read-only", args);
        Assert.Contains("--cap-drop=ALL", args);
        Assert.Contains("--security-opt=no-new-privileges", args);
        Assert.Contains("--user=65532:65532", args);
        Assert.Contains("none", args);
        Assert.Contains("128m", args);
        Assert.Contains("0.5", args);
        Assert.Contains("24", args);
        Assert.Contains("python3", args);
        Assert.Contains("-I", args);
    }

    [Fact]
    public async Task ToolExecutorRunsSimulationValidatorAndGatesPythonSandboxFailClosed()
    {
        var userId = Guid.NewGuid();
        var httpAccessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId.ToString("D"))], "Test"))
            }
        };

        var withoutSandbox = new TutorCourseToolExecutor(new TutorCourseToolContext(), httpAccessor);
        Assert.Contains(withoutSandbox.Tools, t => t.Name == AgentToolNames.SimulationValidate);
        Assert.DoesNotContain(withoutSandbox.Tools, t => t.Name == AgentToolNames.CodeRunPython);

        var simResult = await withoutSandbox.ExecuteAsync(
            new AgentToolCall("c1", AgentToolNames.SimulationValidate,
                JsonSerializer.Serialize(new { scenario = """{"type":"plot","title":"Sinus","expr":"sin(x)"}""" })),
            TestContext.Current.CancellationToken);
        Assert.False(simResult.IsError);
        Assert.Contains("\"valid\":true", simResult.Content);

        var deniedPy = await withoutSandbox.ExecuteAsync(
            new AgentToolCall("c2", AgentToolNames.CodeRunPython, JsonSerializer.Serialize(new { code = "print(1+1)" })),
            TestContext.Current.CancellationToken);
        Assert.True(deniedPy.IsError);

        var fakeSandbox = new FakePythonSandbox();
        var withSandbox = new TutorCourseToolExecutor(
            new TutorCourseToolContext(),
            httpAccessor,
            pythonSandbox: fakeSandbox);
        Assert.Contains(withSandbox.Tools, t => t.Name == AgentToolNames.CodeRunPython);

        var pyResult = await withSandbox.ExecuteAsync(
            new AgentToolCall("c3", AgentToolNames.CodeRunPython, JsonSerializer.Serialize(new { code = "print(21*2)" })),
            TestContext.Current.CancellationToken);
        Assert.False(pyResult.IsError);
        Assert.Contains("42", pyResult.Content);
        Assert.Equal("print(21*2)", fakeSandbox.LastCode);
    }

    private sealed class FakePythonSandbox : IPythonCodeSandbox
    {
        public bool IsAvailable => true;
        public string? LastCode { get; private set; }

        public Task<CodeExecutionResult> ExecuteAsync(string code, CancellationToken cancellationToken)
        {
            LastCode = code;
            return Task.FromResult(new CodeExecutionResult(true, 0, "42\n", "", false, false, 12.5));
        }
    }
}
