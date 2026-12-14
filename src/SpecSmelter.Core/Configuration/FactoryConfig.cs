using YamlDotNet.Serialization;
namespace SpecSmelter.Core.Configuration;

/// <summary>
/// The SpecSmelter configuration file (<c>config.yaml</c> in the user's config directory).
/// It never holds secrets: credentials are read from environment variables or from
/// the logged-in <c>gh</c> and <c>az</c> command line tools.
/// </summary>
public sealed class FactoryConfig
{
    public ServerOptions Server { get; set; } = new();

    public FactoryOptions Factory { get; set; } = new();

    public SignalOptions Signals { get; set; } = new();

    public RunnerOptions Runner { get; set; } = new();

    public AgentOptions Agents { get; set; } = new();

    /// <summary>Harness definitions by name. Built-in defaults exist for claude, opencode, copilot and codex.</summary>
    public Dictionary<string, HarnessDefinition> Harnesses { get; set; } = [];

    public CredentialOptions Credentials { get; set; } = new();

    public List<ProjectOptions> Projects { get; set; } = [];

    /// <summary>Returns the harness definition for a name, merged over the built-in defaults.</summary>
    public HarnessDefinition ResolveHarness(string name)
    {
        var builtIn = HarnessDefinition.BuiltIn(name);
        if (!Harnesses.TryGetValue(name, out var configured))
        {
            return builtIn ?? throw new ConfigException($"Unknown harness '{name}'. Define it under 'harnesses:' or use claude, opencode, copilot or codex.");
        }

        if (builtIn is null)
        {
            return configured;
        }

        return new HarnessDefinition
        {
            T3Provider = configured.T3Provider ?? builtIn.T3Provider,
            Command = configured.Command ?? builtIn.Command,
            Args = configured.Args ?? builtIn.Args,
            ModelArgs = configured.ModelArgs ?? builtIn.ModelArgs,
            DefaultModel = configured.DefaultModel ?? builtIn.DefaultModel,
        };
    }
}

public sealed class ServerOptions
{
    /// <summary>Interface the dashboard and API bind to. Keep 127.0.0.1 unless you protect the port otherwise.</summary>
    public string Bind { get; set; } = "127.0.0.1";

    public int Port { get; set; } = 7878;
}

public sealed class FactoryOptions
{
    /// <summary>How often the trackers are polled. Polling is the source of truth; webhooks are not used.</summary>
    public int PollIntervalSeconds { get; set; } = 60;

    /// <summary>Concurrency limit across all projects.</summary>
    public int MaxParallelRuns { get; set; } = 2;

    public int RunTimeoutMinutes { get; set; } = 60;

    public int GateTimeoutMinutes { get; set; } = 20;

    /// <summary>Script gate repair rounds before the run goes to needs-human.</summary>
    public int RepairRounds { get; set; } = 2;

    /// <summary>Review and fix rounds before the run goes to needs-human.</summary>
    public int ReviewRounds { get; set; } = 3;

    /// <summary>Consecutive failed runs of a project before its lane pauses (circuit breaker).</summary>
    public int FailuresBeforePause { get; set; } = 3;

    /// <summary>Shadow mode: find and check ready work, but claim and run nothing.</summary>
    public bool ShadowMode { get; set; }

    /// <summary>Start with dispatching paused. Running runs continue.</summary>
    public bool StartPaused { get; set; }

    public string BranchPrefix { get; set; } = "specsmelter/";

    /// <summary>Path to the implement skill (for example Matt Pocock's <c>implement</c>), referenced in the brief.</summary>
    public string? ImplementSkill { get; set; } = ".agents/skills/implement/SKILL.md";

    /// <summary>Path to a review skill, referenced in the review brief.</summary>
    public string? ReviewSkill { get; set; }

    /// <summary>Remove SpecSmelter-created worktrees when a run is done.</summary>
    public bool CleanupWorktrees { get; set; } = true;
}

/// <summary>Tag (Azure Boards) or label (GitHub) names of the factory signals.</summary>
public sealed class SignalOptions
{
    public string Ready { get; set; } = "ready-for-agent";

    public string SpecApproved { get; set; } = "spec-approved";

    public string Claimed { get; set; } = "agent-claimed";

    public string Running { get; set; } = "agent-running";

    public string Review { get; set; } = "agent-review";

    public string Published { get; set; } = "pr-published";

    public string NeedsInfo { get; set; } = "needs-info";

    public string NeedsHuman { get; set; } = "needs-human";

    [YamlIgnore]
    public IReadOnlyList<string> FactoryOwned => [Claimed, Running, Review, Published, NeedsInfo, NeedsHuman];

    [YamlIgnore]
    public IReadOnlyList<string> All => [Ready, Claimed, Running, Review, Published, NeedsInfo, NeedsHuman];
}

public sealed class RunnerOptions
{
    /// <summary><c>t3</c> (T3 Code threads, the default) or <c>headless</c> (agent CLI as a child process).</summary>
    public string Kind { get; set; } = RunnerKinds.T3;

    public T3Options T3 { get; set; } = new();
}

public static class RunnerKinds
{
    public const string T3 = "t3";
    public const string Headless = "headless";
}

public sealed class T3Options
{
    public string Executable { get; set; } = "t3";

    /// <summary>Optional T3 Code data directory (<c>--base-dir</c>).</summary>
    public string? BaseDir { get; set; }

    /// <summary>Register a project's local path in T3 Code if it is not a T3 project yet.</summary>
    public bool AutoAddProjects { get; set; } = true;
}

public sealed class AgentOptions
{
    public AgentRef Implement { get; set; } = new() { Harness = "claude" };

    /// <summary>The review run. Use another model family than the implementing agent.</summary>
    public AgentRef Review { get; set; } = new() { Harness = "opencode" };
}

public sealed class AgentRef
{
    public string Harness { get; set; } = "claude";

    public string? Model { get; set; }

    public AgentRef Clone() => new() { Harness = Harness, Model = Model };
}

/// <summary>How to start one agent harness, in T3 Code and headless.</summary>
public sealed class HarnessDefinition
{
    /// <summary>Provider instance id in T3 Code (for example <c>claudeAgent</c>, <c>opencode</c>, <c>codex</c>).</summary>
    public string? T3Provider { get; set; }

    /// <summary>Executable for headless runs and for the prerequisite check.</summary>
    public string? Command { get; set; }

    /// <summary>Arguments for headless runs. <c>{prompt}</c> is replaced by the brief; without it the brief goes to stdin.</summary>
    public List<string>? Args { get; set; }

    /// <summary>Arguments added when a model is set. <c>{model}</c> is replaced.</summary>
    public List<string>? ModelArgs { get; set; }

    public string? DefaultModel { get; set; }

    public static HarnessDefinition? BuiltIn(string name) => name switch
    {
        "claude" => new HarnessDefinition
        {
            T3Provider = "claudeAgent",
            Command = "claude",
            Args = ["-p", "--dangerously-skip-permissions", "--output-format", "text"],
            ModelArgs = ["--model", "{model}"],
        },
        "opencode" => new HarnessDefinition
        {
            T3Provider = "opencode",
            Command = "opencode",
            Args = ["run", "{prompt}"],
            ModelArgs = ["--model", "{model}"],
        },
        "copilot" => new HarnessDefinition
        {
            T3Provider = "copilot",
            Command = "copilot",
            Args = ["-p", "{prompt}", "--allow-all-tools"],
            ModelArgs = ["--model", "{model}"],
        },
        "codex" => new HarnessDefinition
        {
            T3Provider = "codex",
            Command = "codex",
            Args = ["exec", "--full-auto", "-"],
            ModelArgs = ["-m", "{model}"],
        },
        _ => null,
    };

    public static IReadOnlyList<string> BuiltInNames => ["claude", "opencode", "copilot", "codex"];
}

public sealed class CredentialOptions
{
    public GitHubCredentialOptions GitHub { get; set; } = new();

    public AzureDevOpsCredentialOptions AzureDevOps { get; set; } = new();
}

public sealed class GitHubCredentialOptions
{
    /// <summary>Environment variable with a token. Checked first.</summary>
    public string TokenEnv { get; set; } = "SPECSMELTER_GITHUB_TOKEN";

    /// <summary>Fall back to <c>gh auth token</c>.</summary>
    public bool UseGhCli { get; set; } = true;
}

public sealed class AzureDevOpsCredentialOptions
{
    /// <summary>Environment variable with a personal access token. Checked first.</summary>
    public string PatEnv { get; set; } = "SPECSMELTER_AZDO_PAT";

    /// <summary>Fall back to an Entra token from <c>az account get-access-token</c>.</summary>
    public bool UseAzCli { get; set; } = true;
}

public sealed class ProjectOptions
{
    public string Name { get; set; } = "";

    public bool Enabled { get; set; } = true;

    public TrackerOptions Tracker { get; set; } = new();

    public RepositoryOptions Repository { get; set; } = new();

    /// <summary>The parent spec item must carry the spec-approved signal.</summary>
    public bool RequireSpecApproval { get; set; } = true;

    /// <summary>The ticket description must contain an "Acceptance criteria" section.</summary>
    public bool RequireAcceptanceCriteria { get; set; } = true;

    /// <summary>People allowed to set the ready signal (GitHub logins, Azure DevOps unique names). Empty means anyone.</summary>
    public List<string> AuthorizedUsers { get; set; } = [];

    /// <summary>People to @mention when the factory needs a human.</summary>
    public List<string> Notify { get; set; } = [];

    /// <summary>The script gate: deterministic commands run in the worktree before any review.</summary>
    public List<GateOptions> Gates { get; set; } = [];

    /// <summary>Paths agents must not change unless the ticket asks for it. Prefixes or globs.</summary>
    public List<string> ProtectedPaths { get; set; } =
    [
        ".github/",
        "azure-pipelines.yml",
        ".azure-pipelines/",
        "AGENTS.md",
        "CLAUDE.md",
        ".claude/",
        ".agents/",
        ".opencode/",
        "factory.yaml",
    ];

    /// <summary>Per-project agent override.</summary>
    public AgentOptions? Agents { get; set; }
}

public sealed class TrackerOptions
{
    /// <summary><c>github</c> or <c>azure-devops</c>.</summary>
    public string Kind { get; set; } = TrackerKinds.GitHub;

    public GitHubTrackerOptions GitHub { get; set; } = new();

    public AzureBoardsOptions AzureDevOps { get; set; } = new();
}

public static class TrackerKinds
{
    public const string GitHub = "github";
    public const string AzureDevOps = "azure-devops";
}

public sealed class GitHubTrackerOptions
{
    public string Owner { get; set; } = "";

    public string Repo { get; set; } = "";

    public string ApiUrl { get; set; } = "https://api.github.com";

    public string WebUrl { get; set; } = "https://github.com";

    /// <summary>Optional GitHub Projects board that mirrors the factory state. Labels stay the source of truth.</summary>
    public GitHubBoardOptions? Board { get; set; }
}

/// <summary>
/// A GitHub Projects board whose status column follows the factory state. SpecSmelter only writes
/// to it; moving a card by hand changes nothing in the factory.
/// </summary>
public sealed class GitHubBoardOptions
{
    /// <summary>Number of the board, from its URL (<c>.../projects/3</c>).</summary>
    public int Project { get; set; }

    /// <summary>User or organization that owns the board. Default: the tracker owner.</summary>
    public string? Owner { get; set; }

    /// <summary>Single-select field that holds the column.</summary>
    public string StatusField { get; set; } = "Status";

    /// <summary>
    /// Column per factory state. Keys: claimed, running, review, published, done, needsInfo,
    /// needsHuman, cancelled. States without an entry leave the card where it is. Names match
    /// the options case-insensitively. A configured map replaces this default completely.
    /// </summary>
    public Dictionary<string, string> Columns { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claimed"] = "In progress",
        ["running"] = "In progress",
        ["review"] = "In review",
        ["published"] = "In review",
        ["done"] = "Done",
    };

    public static IReadOnlyList<string> StateKeys { get; } =
        ["claimed", "running", "review", "published", "done", "needsInfo", "needsHuman", "cancelled"];

    /// <summary>The column for a state, or null when the card stays where it is.</summary>
    public string? ColumnFor(Domain.FactoryState state)
    {
        var name = state.ToString();
        var key = char.ToLowerInvariant(name[0]) + name[1..];
        return Columns.FirstOrDefault(c => string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase)).Value is { Length: > 0 } column
            ? column
            : null;
    }
}

public sealed class AzureBoardsOptions
{
    /// <summary>Organization URL, for example <c>https://dev.azure.com/contoso</c>.</summary>
    public string OrganizationUrl { get; set; } = "";

    public string Project { get; set; } = "";

    /// <summary>Optional area path filter (UNDER).</summary>
    public string? AreaPath { get; set; }

    /// <summary>Work item type of the factory's tickets.</summary>
    public string TaskType { get; set; } = "Task";

    /// <summary>States that count as done for predecessors.</summary>
    public List<string> DoneStates { get; set; } = ["Done", "Closed", "Resolved", "Removed"];

    /// <summary>Optional state the factory sets when it claims a ticket (process mapping). Empty means tags only.</summary>
    public string? InProgressState { get; set; }
}

public sealed class RepositoryOptions
{
    /// <summary><c>github</c> or <c>azure-repos</c>. Defaults to the tracker's platform.</summary>
    public string? Kind { get; set; }

    /// <summary>GitHub: <c>owner/repo</c>; Azure Repos: repository name. Defaults to the tracker's repository or the project name.</summary>
    public string? Name { get; set; }

    /// <summary>Local clone that T3 Code (or the headless runner) works in. Worktrees are created from it.</summary>
    public string LocalPath { get; set; } = "";

    public string BaseBranch { get; set; } = "main";

    public string Remote { get; set; } = "origin";
}

public static class RepositoryKinds
{
    public const string GitHub = "github";
    public const string AzureRepos = "azure-repos";
}

public sealed class GateOptions
{
    public string Name { get; set; } = "";

    public string Run { get; set; } = "";

    public int? TimeoutMinutes { get; set; }
}

public sealed class ConfigException(string message) : Exception(message);
