using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace GPOE26.Architecture.Tests;

/// <summary>
/// Vérifie les frontières modulaires, l'absence de cycles, l'isolation des contrats
/// et l'hygiène de production (pas d'EnsureCreated, pas de secrets codés en dur).
/// </summary>
public sealed class SolutionArchitectureTests
{
    private static readonly string RepoRoot = LocateRepositoryRoot();

    private static readonly HashSet<string> BackendHostProjects = new(StringComparer.OrdinalIgnoreCase)
    {
        "User",
        "Chat",
        "Cours",
        "Quiz",
        "GPOE26.ApiService"
    };

    private static readonly HashSet<string> ClientProjects = new(StringComparer.OrdinalIgnoreCase)
    {
        "GPOE26.UI",
        "GPOE26.Web",
        "GPOE26.Windows"
    };

    private static readonly HashSet<string> FoundationModuleProjects = new(StringComparer.OrdinalIgnoreCase)
    {
        "GPOE26.Activity",
        "GPOE26.Identity",
        "GPOE26.Models",
        "GPOE26.Models.Contracts",
        "GPOE26.Agent.Execution"
    };

    [Fact]
    public void SolutionHasNoProjectDependencyCycles()
    {
        var graph = LoadSolutionProjectGraph();
        Assert.NotEmpty(graph);

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inStack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var path = new List<string>();

        foreach (var project in graph.Keys)
        {
            if (HasCycle(project, graph, visited, inStack, path, out var cycle))
            {
                Assert.Fail($"Cycle de dépendances détecté entre projets : {string.Join(" -> ", cycle)}");
            }
        }
    }

    [Fact]
    public void BackendHostServicesDoNotReferenceEachOther()
    {
        var graph = LoadSolutionProjectGraph();
        var violations = new List<string>();

        foreach (var host in BackendHostProjects)
        {
            if (!graph.TryGetValue(host, out var info))
                continue;

            foreach (var referenced in info.ProjectReferences)
            {
                if (BackendHostProjects.Contains(referenced))
                {
                    violations.Add($"{host} -> {referenced}");
                }
            }
        }

        Assert.True(violations.Count == 0,
            $"Les services hôtes backend ne doivent pas se référencer directement : {string.Join(", ", violations)}");
    }

    [Fact]
    public void ClientProjectsDoNotReferenceBackendHostServices()
    {
        var allProjects = LoadAllRepositoryProjects();
        var violations = new List<string>();

        foreach (var client in ClientProjects)
        {
            if (!allProjects.TryGetValue(client, out var info))
                continue;

            foreach (var referenced in info.ProjectReferences)
            {
                if (BackendHostProjects.Contains(referenced))
                {
                    violations.Add($"{client} -> {referenced}");
                }
            }
        }

        Assert.True(violations.Count == 0,
            $"Les projets clients/UI doivent passer par HTTP et ne pas référencer un service backend : {string.Join(", ", violations)}");
    }

    [Fact]
    public void ContractsAndAbstractionsProjectsStayPure()
    {
        var graph = LoadSolutionProjectGraph();
        var forbiddenPackages = new[]
        {
            "Microsoft.EntityFrameworkCore",
            "Npgsql.EntityFrameworkCore.PostgreSQL",
            "Swashbuckle.AspNetCore",
            "Scalar.AspNetCore"
        };

        var violations = new List<string>();

        foreach (var (name, info) in graph)
        {
            if (!name.EndsWith(".Abstractions", StringComparison.OrdinalIgnoreCase) &&
                !name.EndsWith(".Contracts", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var referenced in info.ProjectReferences)
            {
                if (BackendHostProjects.Contains(referenced) || ClientProjects.Contains(referenced))
                {
                    violations.Add($"{name} référence le projet interdit {referenced}");
                }
            }

            foreach (var pkg in info.PackageReferences)
            {
                if (forbiddenPackages.Any(f => pkg.StartsWith(f, StringComparison.OrdinalIgnoreCase)))
                {
                    violations.Add($"{name} dépend du paquet d'infrastructure interdit {pkg}");
                }
            }
        }

        Assert.True(violations.Count == 0,
            $"Violations de pureté dans les projets Contracts/Abstractions : {string.Join(" ; ", violations)}");
    }

    [Fact]
    public void FoundationModulesDoNotReferenceBackendHostsOrClients()
    {
        var graph = LoadSolutionProjectGraph();
        var violations = new List<string>();

        foreach (var module in FoundationModuleProjects)
        {
            if (!graph.TryGetValue(module, out var info))
                continue;

            foreach (var referenced in info.ProjectReferences)
            {
                if (BackendHostProjects.Contains(referenced) || ClientProjects.Contains(referenced))
                {
                    violations.Add($"{module} -> {referenced}");
                }
            }
        }

        Assert.True(violations.Count == 0,
            $"Les modules fondations V2 ne doivent référencer aucun hôte métier ni client : {string.Join(", ", violations)}");
    }

    [Fact]
    public void NonTestProjectsDoNotReferenceTestProjects()
    {
        var graph = LoadSolutionProjectGraph();
        var violations = new List<string>();

        foreach (var (name, info) in graph)
        {
            if (info.IsTestProject)
                continue;

            foreach (var referenced in info.ProjectReferences)
            {
                if (graph.TryGetValue(referenced, out var target) && target.IsTestProject)
                {
                    violations.Add($"{name} -> {referenced}");
                }
            }
        }

        Assert.True(violations.Count == 0,
            $"Un projet de production ne doit jamais référencer un projet de test : {string.Join(", ", violations)}");
    }

    [Fact]
    public void ProductionCodeDoesNotCallEnsureCreated()
    {
        var graph = LoadSolutionProjectGraph();
        var ensureCreatedPattern = new Regex(@"\bEnsureCreated(Async)?\s*\(", RegexOptions.Compiled);
        var violations = new List<string>();

        foreach (var (name, info) in graph)
        {
            if (info.IsTestProject)
                continue;

            var projectDir = Path.GetDirectoryName(info.FullPath)!;
            foreach (var csFile in EnumerateSourceFiles(projectDir))
            {
                var lines = File.ReadAllLines(csFile);
                for (var i = 0; i < lines.Length; i++)
                {
                    var trimmed = lines[i].TrimStart();
                    if (trimmed.StartsWith("//", StringComparison.Ordinal) ||
                        trimmed.StartsWith("*", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (ensureCreatedPattern.IsMatch(lines[i]))
                    {
                        var rel = Path.GetRelativePath(RepoRoot, csFile);
                        violations.Add($"{rel}:{i + 1}");
                    }
                }
            }
        }

        Assert.True(violations.Count == 0,
            $"EnsureCreated/EnsureCreatedAsync interdit en production (ADR-0003) : {string.Join(", ", violations)}");
    }

    [Fact]
    public void RepositoryContainsNoHardcodedProviderSecrets()
    {
        var secretPatterns = new (string Label, Regex Pattern)[]
        {
            ("OpenAI/Anthropic key", new Regex(@"\bsk-(?:proj-|ant-)?[A-Za-z0-9_-]{24,}\b", RegexOptions.Compiled)),
            ("GitHub PAT", new Regex(@"\bgh[pousr]_[A-Za-z0-9]{30,}\b", RegexOptions.Compiled)),
            ("Google API key", new Regex(@"\bAIza[0-9A-Za-z_-]{35}\b", RegexOptions.Compiled)),
            ("AWS Access Key", new Regex(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.Compiled))
        };

        var graph = LoadSolutionProjectGraph();
        var violations = new List<string>();

        foreach (var (_, info) in graph)
        {
            if (info.IsTestProject)
                continue;

            var projectDir = Path.GetDirectoryName(info.FullPath)!;
            foreach (var file in EnumerateSourceFiles(projectDir, "*.cs", "*.json"))
            {
                var content = File.ReadAllText(file);
                foreach (var (label, pattern) in secretPatterns)
                {
                    if (pattern.IsMatch(content))
                    {
                        violations.Add($"{Path.GetRelativePath(RepoRoot, file)} ({label})");
                    }
                }
            }
        }

        Assert.True(violations.Count == 0,
            $"Clé/secret fournisseur potentiel détecté dans le dépôt : {string.Join(", ", violations)}");
    }

    private static bool HasCycle(
        string node,
        Dictionary<string, ProjectInfo> graph,
        HashSet<string> visited,
        HashSet<string> inStack,
        List<string> path,
        out List<string> cycle)
    {
        cycle = [];
        if (inStack.Contains(node))
        {
            var idx = path.FindIndex(p => string.Equals(p, node, StringComparison.OrdinalIgnoreCase));
            cycle = idx >= 0 ? [.. path[idx..], node] : [node];
            return true;
        }

        if (!visited.Add(node))
            return false;

        inStack.Add(node);
        path.Add(node);

        if (graph.TryGetValue(node, out var info))
        {
            foreach (var next in info.ProjectReferences)
            {
                if (HasCycle(next, graph, visited, inStack, path, out cycle))
                    return true;
            }
        }

        path.RemoveAt(path.Count - 1);
        inStack.Remove(node);
        return false;
    }

    private static Dictionary<string, ProjectInfo> LoadSolutionProjectGraph()
    {
        var slnxPath = Path.Combine(RepoRoot, "GPOE26.slnx");
        var doc = XDocument.Load(slnxPath);
        var result = new Dictionary<string, ProjectInfo>(StringComparer.OrdinalIgnoreCase);

        foreach (var element in doc.Descendants("Project"))
        {
            var relPath = element.Attribute("Path")?.Value;
            if (string.IsNullOrWhiteSpace(relPath))
                continue;

            var normalized = relPath.Replace('\\', Path.DirectorySeparatorChar);
            var fullPath = Path.GetFullPath(Path.Combine(RepoRoot, normalized));
            if (!File.Exists(fullPath))
                continue;

            var info = ParseProject(fullPath);
            result[info.Name] = info;
        }

        return result;
    }

    private static Dictionary<string, ProjectInfo> LoadAllRepositoryProjects()
    {
        var result = new Dictionary<string, ProjectInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var csproj in Directory.EnumerateFiles(RepoRoot, "*.csproj", SearchOption.AllDirectories))
        {
            if (IsBuildArtifactPath(csproj))
                continue;

            var info = ParseProject(csproj);
            result[info.Name] = info;
        }

        return result;
    }

    private static ProjectInfo ParseProject(string csprojPath)
    {
        var doc = XDocument.Load(csprojPath);
        var name = Path.GetFileNameWithoutExtension(csprojPath);

        var projectRefs = doc.Descendants("ProjectReference")
            .Select(e => e.Attribute("Include")?.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => Path.GetFileNameWithoutExtension(v!.Replace('\\', Path.DirectorySeparatorChar)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var packageRefs = doc.Descendants("PackageReference")
            .Select(e => e.Attribute("Include")?.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var isTestProject =
            string.Equals(doc.Descendants("IsTestProject").FirstOrDefault()?.Value, "true", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase);

        return new ProjectInfo(name, csprojPath, isTestProject, projectRefs, packageRefs);
    }

    private static IEnumerable<string> EnumerateSourceFiles(string directory, params string[] patterns)
    {
        var searchPatterns = patterns.Length > 0 ? patterns : ["*.cs"];
        foreach (var pattern in searchPatterns)
        {
            foreach (var file in Directory.EnumerateFiles(directory, pattern, SearchOption.AllDirectories))
            {
                if (!IsBuildArtifactPath(file))
                    yield return file;
            }
        }
    }

    private static bool IsBuildArtifactPath(string fullPath)
    {
        var segments = fullPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return segments.Any(s =>
            string.Equals(s, "bin", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s, "obj", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s, ".git", StringComparison.OrdinalIgnoreCase));
    }

    private static string LocateRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "GPOE26.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Impossible de localiser la racine du dépôt (GPOE26.slnx introuvable).");
    }

    private sealed record ProjectInfo(
        string Name,
        string FullPath,
        bool IsTestProject,
        string[] ProjectReferences,
        string[] PackageReferences);
}
