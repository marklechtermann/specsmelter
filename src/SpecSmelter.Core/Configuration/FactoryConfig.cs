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

    public LoggingOptions Logging { get; set; } = new();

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

    /// <summary>The host name or IP address under which people reach this machine. All links to SpecSmelter and T3 Code use it.</summary>
    public string PublicHost { get; set; } = "localhost";

    /// <summary>The address of a service on this machine as people reach it, for example <c>http://localhost:7878</c>.</summary>
    public string PublicUrl(int port) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"http://{(PublicHost.Contains(':', StringComparison.Ordinal) ? $"[{PublicHost.Trim('[', ']')}]" : PublicHost)}:{port}");
}

public sealed class LoggingOptions
{
    public const string LevelVariable = "SPECSMELTER_LOG_LEVEL";

    /// <summary><c>info</c> shows polls, runs and changes; <c>debug</c> also every command and request.</summary>
    public string Level { get; set; } = "info";

    /// <summary>The environment variable wins over the config, so a person can look closer without editing it.</summary>
    public static string EffectiveLevel(LoggingOptions options, Func<string, string?> environment) =>
        environment(LevelVariable) is { Length: > 0 } level ? level.Trim().ToLowerInvariant() : options.Level;

    public static bool IsKnown(string level) => level is "debug" or "info" or "warn";
}

public sealed class FactoryOptions
{
    /// <summary>How often the trackers are polled. Polling is the source of truth; webhooks are not used.</summary>
    public int PollIntervalSeconds { get; set; } = 60;

    /// <summary>Concurrency limit across all projects.</summary>
    public int MaxParallelRuns { get; set; } = 2;

    public int RunTimeoutMinutes { get; set; } = 60;

    public int GateTimeoutMinutes { get; set; } = 20;

    /// <summary>
    /// How long a run waits for CI on the draft pull request, before it is published or, with
    /// <see cref="ProjectOptions.CiBeforeReview"/>, before the review. After that it goes on without a
    /// result. 0 does not wait; red CI then goes back to the agent after publishing.
    /// </summary>
    public int ChecksWaitMinutes { get; set; } = 60;

    /// <summary>Repair rounds after a red script gate or red CI, before the run goes to needs-human. Each review round starts the count again.</summary>
    public int RepairRounds { get; set; } = 2;

    /// <summary>Review and fix rounds before the run goes to needs-human.</summary>
    public int ReviewRounds { get; set; } = 3;

    /// <summary>
    /// Follow-up rounds after the pull request is published: red CI and change requests go back to the
    /// agent, at most this often. 0 leaves a published pull request to people, also with a conflict.
    /// </summary>
    public int PullRequestRounds { get; set; } = 3;

    /// <summary>
    /// How often the agent resolves a conflict of one pull request with the base branch. Counted on its
    /// own: with several open pull requests every merge can cause the next conflict, and that is no
    /// mistake of the agent.
    /// </summary>
    public int ConflictRounds { get; set; } = 5;

    /// <summary>How long a run waits when the agent's usage limit is reached, before it tries again.</summary>
    public int UsageLimitWaitMinutes { get; set; } = 30;

    /// <summary>How often a run waits for a usage limit in a row before a person is asked.</summary>
    public int UsageLimitRetries { get; set; } = 20;

    /// <summary>Consecutive failed runs of a project before its lane pauses (circuit breaker).</summary>
    public int FailuresBeforePause { get; set; } = 3;

    /// <summary>Shadow mode: find and check ready work, but claim and run nothing.</summary>
    public bool ShadowMode { get; set; }

    /// <summary>Start with dispatching paused. Running runs continue.</summary>
    public bool StartPaused { get; set; }

    public string BranchPrefix { get; set; } = "specsmelter/";

    /// <summary>Path to the implement skill (for example Matt Pocock's <c>implement</c>), referenced in the brief.</summary>
    public string? ImplementSkill { get; set; } = ".agents/skills/implement/SKILL.md";

    /// <summary>How many review agents work at once for one run. The run needs one run slot, however many reviews it has.</summary>
    public int MaxParallelReviews { get; set; } = 5;

    /// <summary>Path to a review skill for the general review, referenced in its brief.</summary>
    public string? ReviewSkill { get; set; }

    /// <summary>Remove SpecSmelter-created worktrees when a run is done.</summary>
    public bool CleanupWorktrees { get; set; } = true;
}

/// <summary>Tag (Azure Boards) or label (GitHub) names of the factory signals.</summary>
public sealed class SignalOptions
{
    /// <summary>Set by people on a spec, for all its tickets, or on a single ticket: the factory may start.</summary>
    public string Ready { get; set; } = "ready-for-agent";

    /// <summary>Set by a person on a spec, if the project asks for it (<c>requireSpecApproval</c>).</summary>
    public string SpecApproved { get; set; } = "spec-approved";

    public string Claimed { get; set; } = "agent-claimed";

    public string Running { get; set; } = "agent-running";

    public string Review { get; set; } = "agent-review";

    public string Published { get; set; } = "pr-published";

    public string NeedsInfo { get; set; } = "needs-info";

    public string NeedsHuman { get; set; } = "needs-human";

    /// <summary>Set by people on a spec or a ticket: SpecSmelter may merge the pull request when every rule passes.</summary>
    public string AutoMerge { get; set; } = "auto-merge";

    /// <summary>Set by people on a spec, a ticket or a pull request: never merge this automatically.</summary>
    public string Hold { get; set; } = "do-not-merge";

    /// <summary>Set by people on a ticket whose change the reviews refused in every round: go on with it anyway.</summary>
    public string AcceptFindings { get; set; } = "accept-findings";

    /// <summary>The signals people set. SpecSmelter reads them and never writes them.</summary>
    [YamlIgnore]
    public IReadOnlyList<string> PeopleOwned => [Ready, SpecApproved, AutoMerge, Hold, AcceptFindings];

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

    /// <summary>The port of the T3 Code web page on <see cref="ServerOptions.PublicHost"/>, for links.</summary>
    public int Port { get; set; } = 3773;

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
            Args = ["-p", "--dangerously-skip-permissions", "--output-format", "json"],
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

    /// <summary>
    /// Variables that may hold SpecSmelter's own tokens. Agents and gates run code that nobody has
    /// reviewed yet, so their processes never get them.
    /// </summary>
    [YamlIgnore]
    public IReadOnlyList<string> SecretVariables =>
        new[] { GitHub.TokenEnv, "GH_TOKEN", "GITHUB_TOKEN", AzureDevOps.PatEnv, "AZURE_DEVOPS_EXT_PAT" }
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToList();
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

    /// <summary>
    /// A second switch besides the ready signal: a person must also set spec-approved on the spec.
    /// Work that is ready waits for it. Off by default, so the ready signal alone starts the work.
    /// </summary>
    public bool RequireSpecApproval { get; set; }

    /// <summary>
    /// Reviews start only when CI is green on the draft pull request. Off by default: CI and reviews run
    /// at the same time, and both must be green before the pull request is published.
    /// </summary>
    public bool CiBeforeReview { get; set; }

    /// <summary>The ticket description must contain an "Acceptance criteria" section.</summary>
    public bool RequireAcceptanceCriteria { get; set; } = true;

    /// <summary>
    /// Optional: the only people who may set the signals (GitHub logins, Azure DevOps unique names).
    /// Empty means everybody whom the tracker lets set them.
    /// </summary>
    public List<string> AuthorizedUsers { get; set; } = [];

    /// <summary>Does a signal count that this person set?</summary>
    public bool MayRelease(string person) =>
        AuthorizedUsers.Count == 0 || AuthorizedUsers.Contains(person, StringComparer.OrdinalIgnoreCase);

    /// <summary>People to @mention when the factory needs a human.</summary>
    public List<string> Notify { get; set; } = [];

    /// <summary>The script gate: deterministic commands run in the worktree before any review.</summary>
    public List<GateOptions> Gates { get; set; } = [];

    /// <summary>Reviews besides the general one. All that match the change must approve it.</summary>
    public List<ReviewOptions> Reviews { get; set; } = [];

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
        ProjectFile.FileName,
    ];

    /// <summary>When SpecSmelter may merge a pull request without a person. Off by default.</summary>
    public AutoMergeOptions AutoMerge { get; set; } = new();

    /// <summary>Per-project agent override.</summary>
    public AgentOptions? Agents { get; set; }

    /// <summary>Where the settings came from, for people: the file in the repository or only the machine config.</summary>
    [YamlIgnore]
    public string? SettingsSource { get; set; }

    /// <summary>Something about the settings that a person should fix, for example an uncommitted file.</summary>
    [YamlIgnore]
    public string? SettingsWarning { get; set; }

    /// <summary>
    /// Why the settings in the repository cannot be used. The project waits until they are repaired,
    /// because without them neither the gates nor the people are known.
    /// </summary>
    [YamlIgnore]
    public string? SettingsError { get; set; }

    /// <summary>
    /// Neither the repository nor the machine config has settings for the project. It waits for its
    /// <c>factory.yaml</c>, because an agent must not start without the rules of the project.
    /// </summary>
    [YamlIgnore]
    public bool SettingsMissing { get; set; }

    /// <summary>The place of the project in the machine config, or -1 when it is not in there any more.</summary>
    [YamlIgnore]
    public int Position { get; set; }
}

/// <summary>A review with a special focus, run by an agent of its own.</summary>
public sealed class ReviewOptions
{
    /// <summary>
    /// The name of the review and of its <see cref="AgentFile"/> in the repository. Lower-case letters,
    /// digits and '-'. Shown to people and part of branch and file names.
    /// </summary>
    public string Agent { get; set; } = "";

    /// <summary>Prefixes, file names or globs, like protectedPaths. Empty: the review runs for every change.</summary>
    public List<string> Paths { get; set; } = [];
}

/// <summary>
/// The rules for merging without a person. Some rules always apply and have no switch: a person
/// released the change with the <c>auto-merge</c> signal, gates, review and CI are green for exactly
/// the commit that is merged, the change was tested together with the current base branch, and
/// nobody asked for changes. The branch rules of the host always apply on top.
/// </summary>
public sealed class AutoMergeOptions
{
    /// <summary><c>off</c>, <c>shadow</c> (report what would happen, merge nothing) or <c>on</c>.</summary>
    public string Mode { get; set; } = AutoMergeModes.Off;

    /// <summary><c>squash</c>, <c>merge</c> or <c>rebase</c>.</summary>
    public string Method { get; set; } = "squash";

    /// <summary>Added plus deleted lines.</summary>
    public int MaxChangedLines { get; set; } = 300;

    /// <summary>Rounds in which the agent had to correct its work.</summary>
    public int MaxFixRounds { get; set; } = 1;

    /// <summary>Paths that always need a person, in addition to <c>protectedPaths</c>. Prefixes or globs.</summary>
    public List<string> SensitivePaths { get; set; } =
    [
        "**/*migration*/**",
        "**/*auth*/**",
        "**/*auth*",
        "**/*security*/**",
        "**/*.csproj",
        "**/*.props",
        "**/package.json",
        "**/package-lock.json",
        "**/pnpm-lock.yaml",
        "**/yarn.lock",
        "**/packages.lock.json",
        "**/requirements*.txt",
        "**/pyproject.toml",
        "**/Cargo.toml",
        "**/Cargo.lock",
        "**/go.mod",
        "**/go.sum",
        "**/pom.xml",
        "**/*.gradle*",
        "**/Dockerfile*",
    ];

    /// <summary>Which files are tests. A deleted one needs a person.</summary>
    public List<string> TestPaths { get; set; } =
        ["test/", "tests/", "**/test/**", "**/tests/**", "**/__tests__/**", "**/*Tests/**", "**/*.Tests/**", "**/*Test.*", "**/*Tests.*", "**/*.test.*", "**/*.spec.*", "**/*_test.*", "**/test_*"];

    public bool AllowDeletedTests { get; set; }

    /// <summary>The review must have run on another model than the implementation.</summary>
    public bool RequireDifferentReviewModel { get; set; } = true;

    [YamlIgnore]
    public bool Enabled => Mode is AutoMergeModes.Shadow or AutoMergeModes.On;
}

public static class AutoMergeModes
{
    public const string Off = "off";
    public const string Shadow = "shadow";
    public const string On = "on";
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

    /// <summary>
    /// Where to clone from when <see cref="LocalPath"/> does not exist yet. With it the same config
    /// file works on another machine. Machine config only.
    /// </summary>
    public string? Url { get; set; }

    /// <summary>
    /// Local clone that T3 Code (or the headless runner) works in. Worktrees are created from it.
    /// Default with a <see cref="Url"/>: a folder in SpecSmelter's state directory. Machine config only.
    /// </summary>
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
