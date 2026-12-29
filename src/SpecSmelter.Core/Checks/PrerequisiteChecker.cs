using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Engine;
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

        tasks.Add(T3CodeAsync(config, cancellationToken));
        if (config.Runner.Kind == RunnerKinds.T3)
        {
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
            tasks.Add(AccessAsync(project, config, cancellationToken));
            tasks.Add(IdentityAsync(project, cancellationToken));
            if (project.Reviews.Count > 0)
            {
                tasks.Add(ReviewAgentsAsync(project, config, cancellationToken));
            }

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
            results.Add(new CheckResult("Config", "config file", CheckStatus.Warn, $"{paths.ConfigFile} does not exist; defaults apply.", "Run 'specsmelter add' in your clone, or with the address of the repository."));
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
            results.Add(new CheckResult("Config", "projects", CheckStatus.Warn, "No projects configured; the factory has nothing to poll.", "Run 'specsmelter add' in your clone, or with the address of the repository."));
        }

        foreach (var project in config.Projects.Where(p => p.SettingsError is not null))
        {
            results.Add(new CheckResult("Config", $"{project.Name}: settings", CheckStatus.Fail, project.SettingsError!, $"The project waits until {ProjectFile.FileName} is repaired. Other projects go on."));
        }

        foreach (var project in config.Projects.Where(p => HasSettings(p) && !p.SettingsMissing && p.AuthorizedUsers.Count == 0))
        {
            results.Add(new CheckResult("Config", $"{project.Name}: authorizedUsers", CheckStatus.Ok,
                "Not set: everybody who may set labels or tags starts the factory, releases automatic merges and accepts what a review refused."));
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

        foreach (var project in config.Projects)
        {
            var missing = project.Gates.Select(g => GateCommand(g.Run)).OfType<string>().Distinct(StringComparer.Ordinal)
                .Where(command => ProcessRunner.FindOnPath(command) is null).ToList();
            if (missing.Count > 0)
            {
                results.Add(new CheckResult("Config", $"{project.Name}: gates", CheckStatus.Fail,
                    $"The gates need {string.Join(", ", missing)}, which is not on the PATH of this machine. Every run would fail.", "Install it, or change 'gates'."));
            }
        }

        foreach (var project in config.Projects.Where(p => HasSettings(p) && !p.SettingsMissing && p.Gates.Count == 0))
        {
            results.Add(new CheckResult("Config", $"{project.Name}: gates", CheckStatus.Ok,
                "none; CI tests the pull request. Without CI, add build and test commands under 'gates'"));
        }

        foreach (var project in config.Projects.Where(HasSettings))
        {
            results.Add(project.SettingsWarning is not null
                ? new CheckResult("Config", $"{project.Name}: settings", CheckStatus.Warn, project.SettingsSource is null ? project.SettingsWarning : $"{project.SettingsSource}. {project.SettingsWarning}")
                : new CheckResult("Config", $"{project.Name}: settings", CheckStatus.Ok, project.SettingsSource ?? $"machine config only; {ProjectFile.FileName} in the repository would work on every machine"));
            if (project.AutoMerge.Enabled)
            {
                results.Add(CheckAutoMerge(project, config));
            }
        }

        return results;
    }

    /// <summary>
    /// The program a gate starts with, or null when it cannot be told: a file of the repository, a
    /// shell word, or a line that begins with an assignment. Public for tests.
    /// </summary>
    public static string? GateCommand(string line)
    {
        var word = line.TrimStart().Split([' ', '\t', '\n', ';', '&', '|'], 2)[0];
        return GateCommandRegex().IsMatch(word) && word is not ("cd" or "if" or "for" or "while" or "set" or "export" or "test" or "echo" or "true" or "exit" or "call" or "source" or "eval" or "exec" or "time" or "command")
            ? word
            : null;
    }

    /// <summary>Before the first clone nobody knows what the repository's settings say.</summary>
    private static bool HasSettings(ProjectOptions project) => project.SettingsError is null && (string.IsNullOrWhiteSpace(project.Repository.Url) || Directory.Exists(project.Repository.LocalPath));

    private static CheckResult CheckAutoMerge(ProjectOptions project, FactoryConfig config)
    {
        var name = $"{project.Name}: autoMerge";
        var agents = project.Agents ?? config.Agents;
        if (project.AutoMerge.RequireDifferentReviewModel
            && (Model(agents.Implement) is not { } implement || Model(agents.Review) is not { } review || string.Equals(implement, review, StringComparison.OrdinalIgnoreCase)))
        {
            return new CheckResult("Config", name, CheckStatus.Warn, "The rules ask for a review on another model, but the two agents have no or the same model; nothing will be merged.",
                "Set two different models under 'agents', or 'requireDifferentReviewModel: false'.");
        }

        return new CheckResult("Config", name, CheckStatus.Ok, project.AutoMerge.Mode == AutoMergeModes.On ? $"on; released with '{config.Signals.AutoMerge}'" : "shadow; reports only");

        string? Model(AgentRef agent) => !string.IsNullOrWhiteSpace(agent.Model) ? agent.Model
            : HasDefaultModel(config, agent.Harness) ? config.ResolveHarness(agent.Harness).DefaultModel : null;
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

    /// <summary>
    /// T3 Code is the recommended runner, so the check also names it when the agents run headless.
    /// Then nothing blocks: the factory works without it. Public for tests.
    /// </summary>
    public async Task<CheckResult> T3CodeAsync(FactoryConfig config, CancellationToken cancellationToken)
    {
        if (config.Runner.Kind == RunnerKinds.T3)
        {
            return await ToolAsync("T3 Code", "t3", config.Runner.T3.Executable, ["--version"], required: true,
                "Install T3 Code: https://t3.codes. To work without it, set 'runner.kind: headless' in the machine config.", cancellationToken);
        }

        return ProcessRunner.FindOnPath(config.Runner.T3.Executable) is { } path
            ? new CheckResult("T3 Code", "t3 (not used)", CheckStatus.Skip, $"installed ({path}), but the agents run headless, so you cannot watch or steer them",
                "Recommended: set 'runner.kind: t3' in the machine config.")
            : new CheckResult("T3 Code", "t3", CheckStatus.Warn, "not installed. The agents run headless, so you cannot watch or steer them.",
                "Recommended: install T3 Code (https://t3.codes), then set 'runner.kind: t3' in the machine config.");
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

    /// <summary>Asks the host with the real token: is the repository visible, and do the signal labels exist?</summary>
    private async Task<CheckResult> AccessAsync(ProjectOptions project, FactoryConfig config, CancellationToken cancellationToken)
    {
        var name = $"{project.Name}: access";
        try
        {
            var context = ProjectContext.Create(project, config, http ?? SharedHttp, credentials);
            var detail = await context.GitHost.VerifyAsync(cancellationToken);
            var missing = await context.Tracker.MissingSignalsAsync(create: false, cancellationToken);
            return missing.Count == 0
                ? new CheckResult("Projects", name, CheckStatus.Ok, detail)
                : new CheckResult("Projects", name, CheckStatus.Warn, $"{detail}, but these labels are missing: {string.Join(", ", missing)}", "The factory creates them when it runs, or run 'specsmelter init' in the repository.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new CheckResult("Projects", name, CheckStatus.Fail, ex.Message, "Check the network, the repository name and what the token may do (see README, Credentials).");
        }
    }

    /// <summary>Agents commit with the identity git has on this machine. A fresh server has none.</summary>
    private async Task<CheckResult> IdentityAsync(ProjectOptions project, CancellationToken cancellationToken)
    {
        var name = $"{project.Name}: git identity";
        if (!Directory.Exists(project.Repository.LocalPath))
        {
            return new CheckResult("Projects", name, CheckStatus.Skip, "no clone yet");
        }

        var git = new Git(processes);
        var user = await git.RunAsync(project.Repository.LocalPath, ["config", "user.name"], cancellationToken);
        var email = await git.RunAsync(project.Repository.LocalPath, ["config", "user.email"], cancellationToken);
        return user.Success && email.Success
            ? new CheckResult("Projects", name, CheckStatus.Ok, $"agents commit as {user.StdOut.Trim()}")
            : new CheckResult("Projects", name, CheckStatus.Fail, "git has no user.name or user.email, so agents cannot commit.",
                "git config --global user.name \"...\" && git config --global user.email \"...\"");
    }

    private async Task<CheckResult> ProjectAsync(ProjectOptions project, FactoryConfig config, CancellationToken cancellationToken)
    {
        var category = "Projects";
        var name = project.Name;
        var path = project.Repository.LocalPath;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return project.Repository.Url is { Length: > 0 } url
                ? new CheckResult(category, name, CheckStatus.Warn, $"not cloned yet; 'specsmelter up' clones {url} to {path}")
                : new CheckResult(category, name, CheckStatus.Fail, $"local clone '{path}' does not exist", $"Clone the repository to {path}, or set repository.url.");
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

    /// <summary>A review whose agent cannot start stops every run it applies to, after the work is done. Public for tests.</summary>
    public async Task<CheckResult> ReviewAgentsAsync(ProjectOptions project, FactoryConfig config, CancellationToken cancellationToken)
    {
        var name = $"{project.Name}: reviews";
        var path = project.Repository.LocalPath;
        var baseRef = $"{project.Repository.Remote}/{project.Repository.BaseBranch}";
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return new CheckResult("Projects", name, CheckStatus.Skip, "not cloned yet");
        }

        var git = new Git(processes);
        var problems = new List<string>();
        var found = new List<string>();
        try
        {
            foreach (var review in project.Reviews)
            {
                try
                {
                    var agent = (await AgentFile.ReadAsync(git, path, $"refs/remotes/{baseRef}", review.Agent, cancellationToken)).Resolve((project.Agents ?? config.Agents).Review);
                    var harness = config.ResolveHarness(agent.Harness);
                    if (config.Runner.Kind == RunnerKinds.T3 && string.IsNullOrWhiteSpace(harness.T3Provider))
                    {
                        problems.Add($"{review.Agent}: harness '{agent.Harness}' has no t3Provider.");
                    }
                    else if (harness.Command is { Length: > 0 } command && ProcessRunner.FindOnPath(command) is null)
                    {
                        problems.Add($"{review.Agent}: '{command}' of the harness '{agent.Harness}' is not on the PATH of this machine.");
                    }

                    found.Add($"{review.Agent} ({$"{agent.Harness} {agent.Model ?? harness.DefaultModel}".Trim()})");
                }
                catch (ConfigException ex)
                {
                    problems.Add($"{review.Agent}: {ex.Message}");
                }
            }
        }
        catch (GitException ex)
        {
            return new CheckResult("Projects", name, CheckStatus.Warn, $"cannot look for the agents on {baseRef}: {ex.Message}");
        }

        return problems.Count == 0
            ? new CheckResult("Projects", name, CheckStatus.Ok, string.Join(", ", found))
            : new CheckResult("Projects", name, CheckStatus.Fail, $"{string.Join(" ", problems)} Every run that needs the review would stop.",
                $"Repair the file in .agents/agents/ on {baseRef}, or correct 'reviews'. A link does not count; it has to be a real file.");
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

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_+-]*$")]
    private static partial Regex GateCommandRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
