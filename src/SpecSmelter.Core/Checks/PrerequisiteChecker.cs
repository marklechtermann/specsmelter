using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Core.Checks;

public enum CheckStatus
{
    Ok,
    Warn,
    Fail,
    Skip,
}

public sealed record CheckResult(string Category, string Name, CheckStatus Status, string Detail, string? Hint = null)
{
    public bool Blocks => Status == CheckStatus.Fail;
}

/// <summary>
/// Checks that everything SpecSmelter needs is installed, logged in and configured:
/// git, T3 Code, the agent harnesses, gh and az, the project clones, credentials and the port.
/// Never prints a secret.
/// </summary>
public sealed partial class PrerequisiteChecker(IProcessRunner processes, ICredentialProvider credentials, HttpClient? http = null)
{
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(20) };

    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(20);

    public async Task<IReadOnlyList<CheckResult>> RunAsync(FactoryConfig config, AppPaths paths, bool daemonRunning, CancellationToken cancellationToken)
    {
        var results = new List<CheckResult>();
        results.AddRange(CheckConfig(config, paths));

        var usesGitHub = config.Projects.Any(p => p.Tracker.Kind == TrackerKinds.GitHub || p.Repository.Kind == RepositoryKinds.GitHub);
        var usesAzure = config.Projects.Any(p => p.Tracker.Kind == TrackerKinds.AzureDevOps || p.Repository.Kind == RepositoryKinds.AzureRepos);
        var harnesses = UsedHarnesses(config);
        var usesDotnet = config.Projects.SelectMany(p => p.Gates).Any(g => g.Run.TrimStart().StartsWith("dotnet", StringComparison.Ordinal));

        var tasks = new List<Task<CheckResult>>
        {
            ToolAsync("Tools", "git", "git", ["--version"], required: true, "Install git: https://git-scm.com/downloads", cancellationToken),
            ToolAsync("Tools", "dotnet", "dotnet", ["--version"], required: usesDotnet, "Install the .NET SDK for the gates: https://dot.net", cancellationToken),
        };

        if (config.Runner.Kind == RunnerKinds.T3)
        {
            tasks.Add(ToolAsync("T3 Code", "t3", config.Runner.T3.Executable, ["--version"], required: true, "Install T3 Code: https://t3.codes", cancellationToken));
            tasks.Add(T3ServerAsync(config, cancellationToken));
        }

        foreach (var name in HarnessDefinition.BuiltInNames.Union(harnesses, StringComparer.Ordinal))
        {
            HarnessDefinition definition;
            try
            {
                definition = config.ResolveHarness(name);
            }
            catch (ConfigException ex)
            {
                results.Add(new CheckResult("Harnesses", name, CheckStatus.Fail, ex.Message));
                continue;
            }

            var used = harnesses.Contains(name);
            var hint = name switch
            {
                "claude" => "Install Claude Code: https://claude.com/claude-code",
                "opencode" => "Install OpenCode: https://opencode.ai",
                "copilot" => "Install GitHub Copilot CLI: npm install -g @github/copilot",
                "codex" => "Install Codex CLI: npm install -g @openai/codex",
                _ => null,
            };
            tasks.Add(ToolAsync("Harnesses", name + (used ? "" : " (not used)"), definition.Command ?? name, ["--version"], required: used, hint, cancellationToken));
        }

        tasks.Add(ToolAsync("Platforms", "gh (GitHub CLI)", "gh", ["--version"], required: false, "Install gh: https://cli.github.com", cancellationToken));
        tasks.Add(ToolAsync("Platforms", "az (Azure CLI)", "az", ["version", "-o", "tsv"], required: false, "Install az: https://aka.ms/azure-cli", cancellationToken, quick: false));

        if (usesGitHub)
        {
            tasks.Add(CredentialAsync("Credentials", "GitHub token", () => credentials.GetGitHubTokenAsync(cancellationToken)));
        }

        if (usesAzure)
        {
            tasks.Add(CredentialAsync("Credentials", "Azure DevOps token", () => credentials.GetAzureDevOpsTokenAsync(cancellationToken)));
        }

        foreach (var project in config.Projects)
        {
            tasks.Add(ProjectAsync(project, config, cancellationToken));
            if (project.Tracker.Kind == TrackerKinds.GitHub && project.Tracker.GitHub.Board is { Project: > 0 })
            {
                tasks.Add(BoardAsync(project, cancellationToken));
            }
        }

        results.AddRange(await Task.WhenAll(tasks));
        results.Add(CheckPort(config, daemonRunning));
        results.Add(CheckStateDirectory(paths));
        return results;
    }

    private static List<CheckResult> CheckConfig(FactoryConfig config, AppPaths paths)
    {
        var results = new List<CheckResult>();
        if (!File.Exists(paths.ConfigFile))
        {
            results.Add(new CheckResult("Config", "config file", CheckStatus.Warn, $"{paths.ConfigFile} does not exist; defaults apply.", "Create it with 'specsmelter config init'."));
        }
        else
        {
            results.Add(new CheckResult("Config", "config file", CheckStatus.Ok, paths.ConfigFile));
        }

        var problems = ConfigLoader.Validate(config);
        results.Add(problems.Count == 0
            ? new CheckResult("Config", "validation", CheckStatus.Ok, $"{config.Projects.Count} project(s), runner '{config.Runner.Kind}'")
            : new CheckResult("Config", "validation", CheckStatus.Fail, string.Join(" ", problems), "Edit the config with 'specsmelter config edit'."));

        if (config.Projects.Count == 0)
        {
            results.Add(new CheckResult("Config", "projects", CheckStatus.Warn, "No projects configured; the factory has nothing to poll.", "Add a project under 'projects:' in the config file."));
        }

        foreach (var project in config.Projects.Where(p => p.AuthorizedUsers.Count == 0))
        {
            results.Add(new CheckResult("Config", $"{project.Name}: authorizedUsers", CheckStatus.Warn,
                "Anyone who can label or tag tickets can start the factory.", "List the people allowed to set the ready signal under 'authorizedUsers'."));
        }

        if (config.Runner.Kind == RunnerKinds.T3)
        {
            var agents = new List<(string Where, AgentRef Agent)> { ("agents.implement", config.Agents.Implement), ("agents.review", config.Agents.Review) };
            agents.AddRange(config.Projects.Where(p => p.Agents is not null)
                .SelectMany(p => new[] { ($"{p.Name}: agents.implement", p.Agents!.Implement), ($"{p.Name}: agents.review", p.Agents!.Review) }));
            foreach (var (where, agent) in agents)
            {
                var hasModel = !string.IsNullOrWhiteSpace(agent.Model) || HasDefaultModel(config, agent.Harness);
                results.Add(hasModel
                    ? new CheckResult("Config", where, CheckStatus.Ok, $"{agent.Harness} {agent.Model}".Trim())
                    : new CheckResult("Config", where, CheckStatus.Warn,
                        $"No model for '{agent.Harness}'. T3 Code takes the provider only together with a model, so this run uses the T3 project's default provider and model.",
                        "Set a model slug as shown in T3 Code, for example 'claude-opus-5-5' for claude."));
            }
        }

        foreach (var project in config.Projects.Where(p => p.Gates.Count == 0))
        {
            results.Add(new CheckResult("Config", $"{project.Name}: gates", CheckStatus.Warn,
                "No script gate configured; nothing checks the agent's work before the review.", "Add build and test commands under 'gates'."));
        }

        return results;
    }

    private static bool HasDefaultModel(FactoryConfig config, string harness)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(config.ResolveHarness(harness).DefaultModel);
        }
        catch (ConfigException)
        {
            return false;
        }
    }

    private static HashSet<string> UsedHarnesses(FactoryConfig config)
    {
        var used = new HashSet<string>(StringComparer.Ordinal) { config.Agents.Implement.Harness, config.Agents.Review.Harness };
        foreach (var project in config.Projects.Where(p => p.Agents is not null))
        {
            used.Add(project.Agents!.Implement.Harness);
            used.Add(project.Agents!.Review.Harness);
        }

        return used;
    }

    private async Task<CheckResult> ToolAsync(string category, string name, string command, IReadOnlyList<string> args, bool required, string? hint, CancellationToken cancellationToken, bool quick = true)
    {
        var path = ProcessRunner.FindOnPath(command);
        if (path is null)
        {
            return new CheckResult(category, name, required ? CheckStatus.Fail : CheckStatus.Skip, required ? "not found on PATH" : "not installed (optional)", hint);
        }

        var result = await processes.RunAsync(new ProcessSpec { FileName = path, Arguments = args, Timeout = quick ? CommandTimeout : TimeSpan.FromSeconds(60) }, cancellationToken);
        if (!result.Success)
        {
            return new CheckResult(category, name, required ? CheckStatus.Fail : CheckStatus.Warn, $"{path} did not answer to {string.Join(' ', args)}: {FirstLine(result.Combined)}", hint);
        }

        return new CheckResult(category, name, CheckStatus.Ok, $"{ExtractVersion(result.Combined)} ({path})");
    }

    private async Task<CheckResult> T3ServerAsync(FactoryConfig config, CancellationToken cancellationToken)
    {
        var t3 = ProcessRunner.FindOnPath(config.Runner.T3.Executable);
        if (t3 is null)
        {
            return new CheckResult("T3 Code", "server", CheckStatus.Skip, "t3 not installed");
        }

        var result = await processes.RunAsync(new ProcessSpec { FileName = t3, Arguments = ["status"], Timeout = CommandTimeout }, cancellationToken);
        if (!result.Success)
        {
            return new CheckResult("T3 Code", "server", CheckStatus.Fail, FirstLine(result.Combined), "Start the T3 Code service with 't3 up' or 't3 serve'.");
        }

        var service = result.StdOut.Split('\n').FirstOrDefault(l => l.TrimStart().StartsWith("Service", StringComparison.Ordinal))?.Trim();
        return new CheckResult("T3 Code", "server", CheckStatus.Ok, service is null ? "running" : WhitespaceRegex().Replace(service, " "));
    }

    private static async Task<CheckResult> CredentialAsync(string category, string name, Func<Task<AccessToken>> resolve)
    {
        try
        {
            var token = await resolve();
            return new CheckResult(category, name, CheckStatus.Ok, $"found ({token.Source}; value not shown)");
        }
        catch (CredentialException ex)
        {
            return new CheckResult(category, name, CheckStatus.Fail, ex.Message);
        }
    }

    private async Task<CheckResult> BoardAsync(ProjectOptions project, CancellationToken cancellationToken)
    {
        var name = $"{project.Name}: board";
        try
        {
            var mirror = new Trackers.GitHubBoardMirror(project.Tracker.GitHub, http ?? SharedHttp, credentials);
            return new CheckResult("Projects", name, CheckStatus.Ok, await mirror.VerifyAsync(cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Optional feature: the factory runs without it, so this is a warning.
            return new CheckResult("Projects", name, CheckStatus.Warn, ex.Message,
                "Check the board number, the status field and its columns, and that the token may write to Projects.");
        }
    }

    private async Task<CheckResult> ProjectAsync(ProjectOptions project, FactoryConfig config, CancellationToken cancellationToken)
    {
        var category = "Projects";
        var name = project.Name;
        var path = project.Repository.LocalPath;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return new CheckResult(category, name, CheckStatus.Fail, $"local clone '{path}' does not exist", $"Clone the repository to {path}.");
        }

        var git = new Git(processes);
        var remote = await git.RemoteUrlAsync(path, project.Repository.Remote, cancellationToken);
        if (remote is null)
        {
            return new CheckResult(category, name, CheckStatus.Fail, $"{path} is not a git repository with remote '{project.Repository.Remote}'");
        }

        var baseRef = $"refs/remotes/{project.Repository.Remote}/{project.Repository.BaseBranch}";
        var verify = await git.RunAsync(path, ["rev-parse", "--verify", "--quiet", baseRef], cancellationToken);
        if (!verify.Success)
        {
            return new CheckResult(category, name, CheckStatus.Warn, $"{baseRef} not found yet", $"Run 'git -C {path} fetch {project.Repository.Remote}'.");
        }

        if (config.Runner.Kind == RunnerKinds.T3 && ProcessRunner.FindOnPath(config.Runner.T3.Executable) is { } t3)
        {
            var list = await processes.RunAsync(new ProcessSpec { FileName = t3, Arguments = ["thread", "list", "--project", path, "--json"], Timeout = CommandTimeout }, cancellationToken);
            if (!list.Success)
            {
                return new CheckResult(category, name, config.Runner.T3.AutoAddProjects ? CheckStatus.Warn : CheckStatus.Fail,
                    $"{path} is not a T3 Code project yet" + (config.Runner.T3.AutoAddProjects ? "; SpecSmelter adds it on the first run" : ""),
                    $"t3 project add {path}");
            }
        }

        return new CheckResult(category, name, CheckStatus.Ok, $"{project.Tracker.Kind} -> {project.Repository.Kind} {project.Repository.Name}, clone {path}");
    }

    private static CheckResult CheckPort(FactoryConfig config, bool daemonRunning)
    {
        if (daemonRunning)
        {
            return new CheckResult("Daemon", $"port {config.Server.Port}", CheckStatus.Ok, "in use by the running SpecSmelter");
        }

        try
        {
            var address = IPAddress.TryParse(config.Server.Bind, out var ip) ? ip : IPAddress.Loopback;
            using var listener = new TcpListener(address, config.Server.Port);
            listener.Start();
            listener.Stop();
            return new CheckResult("Daemon", $"port {config.Server.Port}", CheckStatus.Ok, $"free on {config.Server.Bind}");
        }
        catch (SocketException ex)
        {
            return new CheckResult("Daemon", $"port {config.Server.Port}", CheckStatus.Fail, ex.Message, "Choose another port under server.port.");
        }
    }

    private static CheckResult CheckStateDirectory(AppPaths paths)
    {
        try
        {
            paths.EnsureDirectories();
            var probe = Path.Combine(paths.StateDirectory, ".write-test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return new CheckResult("Daemon", "state directory", CheckStatus.Ok, paths.StateDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CheckResult("Daemon", "state directory", CheckStatus.Fail, ex.Message);
        }
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        return line.Length > 160 ? line[..160] : line;
    }

    public static string ExtractVersion(string output)
    {
        var match = VersionRegex().Match(output);
        return match.Success ? match.Value : FirstLine(output);
    }

    [GeneratedRegex(@"v?\d+\.\d+(?:\.\d+)?(?:[-+][0-9A-Za-z.-]+)?")]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
