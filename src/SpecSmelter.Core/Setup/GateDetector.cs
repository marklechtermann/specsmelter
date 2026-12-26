using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SpecSmelter.Core.Configuration;

namespace SpecSmelter.Core.Setup;

/// <summary>
/// Proposes the script gate for a repository from the build files in its root. It only looks; the
/// person who sets up the project checks the result.
/// </summary>
public static partial class GateDetector
{
    /// <summary>The repository has a workflow or pipeline file, so CI probably builds and tests it.</summary>
    public static bool HasCi(string root)
    {
        var workflows = Path.Combine(root, ".github", "workflows");
        return (Directory.Exists(workflows) && Directory.EnumerateFiles(workflows).Any(f => Path.GetExtension(f) is ".yml" or ".yaml"))
            || Has(root, "azure-pipelines.yml") || Has(root, "azure-pipelines.yaml") || Has(root, ".azure-pipelines.yml");
    }

    public static IReadOnlyList<GateOptions> Detect(string root)
    {
        var gates = new List<GateOptions>();
        DotNet(root, gates);
        Node(root, gates);
        Python(root, gates);

        if (Has(root, "Cargo.toml"))
        {
            Add(gates, "cargo test", "cargo test");
        }

        if (Has(root, "go.mod"))
        {
            Add(gates, "go vet", "go vet ./...");
            Add(gates, "go test", "go test ./...");
        }

        if (Has(root, "pom.xml"))
        {
            Add(gates, "maven", $"{(Has(root, "mvnw") ? "./mvnw" : "mvn")} -B verify");
        }

        if (Has(root, "build.gradle") || Has(root, "build.gradle.kts"))
        {
            Add(gates, "gradle", $"{(Has(root, "gradlew") ? "./gradlew" : "gradle")} build");
        }

        if (gates.Count == 0 && Has(root, "Makefile") && MakeTestRegex().IsMatch(File.ReadAllText(Path.Combine(root, "Makefile"))))
        {
            Add(gates, "test", "make test");
        }

        return gates;
    }

    private static void DotNet(string root, List<GateOptions> gates)
    {
        if (new[] { "*.slnx", "*.sln", "*.csproj", "*.fsproj" }.Any(pattern => Directory.EnumerateFiles(root, pattern).Any()))
        {
            Add(gates, "build", "dotnet build");
            Add(gates, "test", "dotnet test");
        }
    }

    private static void Node(string root, List<GateOptions> gates)
    {
        if (!Has(root, "package.json"))
        {
            return;
        }

        var (tool, install) = Has(root, "pnpm-lock.yaml") ? ("pnpm", "pnpm install --frozen-lockfile")
            : Has(root, "yarn.lock") ? ("yarn", Has(root, ".yarnrc.yml") ? "yarn install --immutable" : "yarn install --frozen-lockfile")
            : Has(root, "bun.lock") || Has(root, "bun.lockb") ? ("bun", "bun install --frozen-lockfile")
            : ("npm", Has(root, "package-lock.json") ? "npm ci" : "npm install --no-package-lock");

        JsonNode? scripts;
        try
        {
            scripts = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "package.json")))?["scripts"];
        }
        catch (JsonException)
        {
            return;
        }

        var found = new[] { "lint", "typecheck", "build", "test" }
            .Where(name => scripts?[name] is JsonValue value && value.TryGetValue<string>(out var script)
                && !script.Contains("no test specified", StringComparison.Ordinal))
            .ToList();
        if (found.Count == 0)
        {
            return;
        }

        // Every run works in a fresh worktree, so the packages come first.
        Add(gates, $"{tool} install", install);
        foreach (var name in found)
        {
            Add(gates, name, $"{tool} run {name}");
        }
    }

    private static void Python(string root, List<GateOptions> gates)
    {
        var project = Path.Combine(root, "pyproject.toml");
        if (!File.Exists(project) && !Has(root, "setup.py") && !Has(root, "requirements.txt"))
        {
            return;
        }

        if (!Directory.Exists(Path.Combine(root, "tests")) && !(File.Exists(project) && File.ReadAllText(project).Contains("pytest", StringComparison.Ordinal)))
        {
            return;
        }

        if (Has(root, "uv.lock"))
        {
            Add(gates, "pytest", "uv run pytest");
        }
        else if (Has(root, "poetry.lock"))
        {
            Add(gates, "poetry install", "poetry install --no-interaction");
            Add(gates, "pytest", "poetry run pytest");
        }
        else
        {
            Add(gates, "pytest", "python -m pytest");
        }
    }

    private static bool Has(string root, string file) => File.Exists(Path.Combine(root, file));

    private static void Add(List<GateOptions> gates, string name, string run) =>
        gates.Add(new GateOptions { Name = gates.Any(g => g.Name == name) ? run : name, Run = run });

    [GeneratedRegex(@"^test\s*:", RegexOptions.Multiline)]
    private static partial Regex MakeTestRegex();
}
