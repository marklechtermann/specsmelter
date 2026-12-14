using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Engine;
using SpecSmelter.Core.Infrastructure;
using SpecSmelter.Core.Runners;
using SpecSmelter.Core.Storage;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Tests;

internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "specsmelter-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A locked file on Windows only leaves a temp folder behind.
        }
    }
}

internal sealed class FakeTracker : ITracker
{
    public Dictionary<string, WorkItem> Items { get; } = [];

    public List<(string Id, FactoryState State)> States { get; } = [];

    public List<(string Id, string Text)> Comments { get; } = [];

    public List<TrackerComment> HumanComments { get; } = [];

    public SignalOptions Signals { get; init; } = new();

    public string Kind => TrackerKinds.GitHub;

    public Task<IReadOnlyList<WorkItem>> FindReadyAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<WorkItem>>(Items.Values.Where(i => i.HasTag(Signals.Ready)).OrderBy(i => i.Id, StringComparer.Ordinal).ToList());

    public Task<WorkItem> GetAsync(string id, CancellationToken cancellationToken) =>
        Items.TryGetValue(id, out var item) ? Task.FromResult(item) : throw new TrackerException($"no item {id}");

    public Task SetStateAsync(string id, FactoryState state, CancellationToken cancellationToken)
    {
        States.Add((id, state));
        Items[id] = Items[id] with { Tags = TrackerText.MergeSignals(Items[id].Tags, Signals, state) };
        return Task.CompletedTask;
    }

    public Task CommentAsync(string id, string markdown, CancellationToken cancellationToken)
    {
        Comments.Add((id, markdown));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<TrackerComment>> GetCommentsAsync(string id, DateTimeOffset since, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<TrackerComment>>(HumanComments.Where(c => c.CreatedAt > since).ToList());

    public void SetReady(string id) =>
        Items[id] = Items[id] with { Tags = [.. Items[id].Tags.Where(t => !Signals.All.Contains(t)), Signals.Ready] };

    public IReadOnlyList<string> TagsOf(string id) => Items[id].Tags;
}

internal sealed class FakeBoard : IBoardMirror
{
    public List<(string Id, FactoryState State)> Moves { get; } = [];

    public bool Fail { get; set; }

    public string Name => "o project #3";

    public Task SyncAsync(string workItemId, FactoryState state, CancellationToken cancellationToken)
    {
        if (Fail)
        {
            throw new TrackerException("Resource not accessible by personal access token");
        }

        Moves.Add((workItemId, state));
        return Task.CompletedTask;
    }

    public Task<string> VerifyAsync(CancellationToken cancellationToken) => Task.FromResult("ok");
}

internal sealed class FakeGitHost : IGitHost
{
    public List<PullRequestDraft> Created { get; } = [];

    public List<string> PullRequestComments { get; } = [];

    public bool Published { get; private set; }

    public PullRequestStatus Status { get; set; } = PullRequestStatus.Draft;

    public string Kind => RepositoryKinds.GitHub;

    public string PushUrl => "https://example.test/o/r.git";

    public Task<AccessToken> GetPushTokenAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new AccessToken("secret", AccessTokenKind.GitHub, "test"));

    public Task<PullRequestInfo> CreatePullRequestAsync(PullRequestDraft draft, CancellationToken cancellationToken)
    {
        Created.Add(draft);
        return Task.FromResult(new PullRequestInfo("PR_7", 7, "https://example.test/o/r/pull/7", draft.SourceBranch));
    }

    public Task PublishPullRequestAsync(PullRequestInfo pullRequest, CancellationToken cancellationToken)
    {
        Published = true;
        Status = PullRequestStatus.Open;
        return Task.CompletedTask;
    }

    public Task<PullRequestStatus> GetPullRequestStatusAsync(PullRequestInfo pullRequest, CancellationToken cancellationToken) => Task.FromResult(Status);

    public Task CommentOnPullRequestAsync(PullRequestInfo pullRequest, string markdown, CancellationToken cancellationToken)
    {
        PullRequestComments.Add(markdown);
        return Task.CompletedTask;
    }
}

/// <summary>A runner that creates a plain directory per thread and reports whatever the test sets.</summary>
internal sealed class FakeRunner(string root) : IRunner
{
    private readonly Dictionary<string, RunnerStatus> _status = [];

    public List<(RunnerStartRequest Request, RunnerHandle Handle)> Starts { get; } = [];

    public List<(string ThreadId, string Message)> Sent { get; } = [];

    public List<string> Cleaned { get; } = [];

    public string Kind => RunnerKinds.T3;

    public RunnerHandle LastImplement => Starts.Last(s => s.Request.Role == AgentRole.Implement).Handle;

    public RunnerHandle LastReview => Starts.Last(s => s.Request.Role == AgentRole.Review).Handle;

    public Task PrepareAsync(string repositoryPath, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<RunnerHandle> StartAsync(RunnerStartRequest request, CancellationToken cancellationToken)
    {
        var id = $"thread-{Starts.Count + 1}";
        var worktree = Path.Combine(root, id);
        Directory.CreateDirectory(worktree);
        var handle = new RunnerHandle(Kind, id, worktree, $"https://t3.test/{id}");
        Starts.Add((request, handle));
        _status[id] = new RunnerStatus(RunnerActivity.Running, worktree);
        return Task.FromResult(handle);
    }

    public Task<RunnerStatus> GetStatusAsync(RunnerHandle handle, CancellationToken cancellationToken) =>
        Task.FromResult(_status.TryGetValue(handle.Id, out var s) ? s : new RunnerStatus(RunnerActivity.Unknown, Error: "unknown thread"));

    public Task SendAsync(RunnerHandle handle, string message, CancellationToken cancellationToken)
    {
        Sent.Add((handle.Id, message));
        _status[handle.Id] = new RunnerStatus(RunnerActivity.Running, handle.WorktreePath);
        return Task.CompletedTask;
    }

    public Task CleanupAsync(RunnerHandle handle, string repositoryPath, CancellationToken cancellationToken)
    {
        Cleaned.Add(handle.Id);
        return Task.CompletedTask;
    }

    public void Set(RunnerHandle handle, RunnerActivity activity, string? lastMessage = null) =>
        _status[handle.Id] = new RunnerStatus(activity, handle.WorktreePath, lastMessage);

    /// <summary>The implementer ends its turn and leaves a result file.</summary>
    public void FinishImplementation(string status = "done", string summary = "Implemented it.", string? blockedReason = null, params string[] questions)
    {
        var handle = LastImplement;
        WriteJson(handle, AgentResult.RelativePath, new { status, summary, blockedReason, questions, testsAdded = new[] { "tests/HelloTests.cs" } });
        Set(handle, RunnerActivity.Finished);
    }

    /// <summary>The reviewer ends its turn with a verdict.</summary>
    public void FinishReview(string verdict, params (string Severity, string Message)[] findings)
    {
        var handle = LastReview;
        WriteJson(handle, ReviewResult.RelativePath, new
        {
            verdict,
            summary = $"Review says {verdict}.",
            findings = findings.Select(f => new { severity = f.Severity, file = "src/Hello.cs", line = 3, message = f.Message }),
        });
        Set(handle, RunnerActivity.Finished);
    }

    private static void WriteJson(RunnerHandle handle, string relativePath, object value)
    {
        var path = Path.Combine(handle.WorktreePath!, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }
}

internal sealed class FakeGate : IScriptGate
{
    public Queue<bool> Outcomes { get; } = new();

    public int Calls { get; private set; }

    public Task<IReadOnlyList<GateResult>> RunAsync(string worktree, ProjectOptions project, string logDirectory, int round, CancellationToken cancellationToken)
    {
        Calls++;
        var passed = Outcomes.Count == 0 || Outcomes.Dequeue();
        IReadOnlyList<GateResult> results =
        [
            new GateResult("build", "dotnet build", 0, false, TimeSpan.FromSeconds(3), "Build succeeded.", Path.Combine(logDirectory, "build.log")),
            new GateResult("test", "dotnet test", passed ? 0 : 1, false, TimeSpan.FromSeconds(5), passed ? "Passed: 12" : "Failed HelloTests.Greets", Path.Combine(logDirectory, "test.log")),
        ];
        return Task.FromResult(results);
    }
}

internal sealed class FakeGit : IGit
{
    public List<string> Uncommitted { get; set; } = [];

    public int CommitsAhead { get; set; } = 2;

    public List<string> Changed { get; set; } = ["src/Hello.cs", "tests/HelloTests.cs"];

    public List<(string Url, string Branch, AccessToken? Token)> Pushes { get; } = [];

    public int Fetches { get; private set; }

    public Task<ProcessResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken cancellationToken, TimeSpan? timeout = null) =>
        Task.FromResult(new ProcessResult(0, "", "", false, TimeSpan.Zero));

    public Task<IReadOnlyList<string>> ChangedFilesAsync(string worktree, string baseRef, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>(Changed);

    public Task<IReadOnlyList<string>> UncommittedFilesAsync(string worktree, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>(Uncommitted);

    public Task<int> CommitsAheadAsync(string worktree, string baseRef, CancellationToken cancellationToken) => Task.FromResult(CommitsAhead);

    public Task FetchAsync(string repository, string remote, CancellationToken cancellationToken)
    {
        Fetches++;
        return Task.CompletedTask;
    }

    public Task<string?> RemoteUrlAsync(string repository, string remote, CancellationToken cancellationToken) => Task.FromResult<string?>("https://example.test/o/r.git");

    public Task PushAsync(string repository, string remoteUrl, string branch, AccessToken? token, CancellationToken cancellationToken)
    {
        Pushes.Add((remoteUrl, branch, token));
        return Task.CompletedTask;
    }

    public Task AddWorktreeAsync(string repository, string path, string branch, string startPoint, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task AddDetachedWorktreeAsync(string repository, string path, string commitish, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task RemoveWorktreeAsync(string repository, string path, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task EnsureLocalExcludeAsync(string repository, string pattern, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>A complete factory with fakes around the real engine, store and state machine.</summary>
internal sealed class Factory : IDisposable
{
    private readonly TempDirectory _temp = new();

    public Factory(Action<FactoryConfig>? configure = null, Action<ProjectOptions>? project = null, IBoardMirror? board = null)
    {
        Paths = AppPaths.Resolve(
            name => name switch
            {
                AppPaths.ConfigDirVariable => Path.Combine(_temp.Path, "config"),
                AppPaths.StateDirVariable => Path.Combine(_temp.Path, "state"),
                "HOME" => _temp.Path,
                _ => null,
            },
            OperatingSystemKind.Linux);
        Paths.EnsureDirectories();

        Config = new FactoryConfig();
        configure?.Invoke(Config);
        Project = new ProjectOptions
        {
            Name = "demo",
            Tracker = new TrackerOptions { Kind = TrackerKinds.GitHub, GitHub = new GitHubTrackerOptions { Owner = "o", Repo = "r" } },
            Repository = new RepositoryOptions { Kind = RepositoryKinds.GitHub, Name = "o/r", LocalPath = Path.Combine(_temp.Path, "repo") },
            AuthorizedUsers = ["alice"],
            Gates = [new GateOptions { Name = "build", Run = "dotnet build" }, new GateOptions { Name = "test", Run = "dotnet test" }],
        };
        project?.Invoke(Project);
        Config.Projects.Add(Project);

        Tracker = new FakeTracker { Signals = Config.Signals };
        Host = new FakeGitHost();
        Runner = new FakeRunner(Path.Combine(_temp.Path, "threads"));
        Gate = new FakeGate();
        Git = new FakeGit();
        Bus = new EventBus();
        Store = new RunStore(Paths.DatabaseFile);
        Context = new ProjectContext(Project, Tracker, Host, new AgentOptions(), board);
        Engine = new FactoryEngine(Config, Paths, Store, Runner, Gate, Git, Bus, NullLogger.Instance, Time, [Context]);
    }

    public ManualTime Time { get; } = new(new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero));

    public AppPaths Paths { get; }

    public FactoryConfig Config { get; }

    public ProjectOptions Project { get; }

    public FakeTracker Tracker { get; }

    public FakeGitHost Host { get; }

    public FakeRunner Runner { get; }

    public FakeGate Gate { get; }

    public FakeGit Git { get; }

    public EventBus Bus { get; }

    public RunStore Store { get; }

    public ProjectContext Context { get; }

    public FactoryEngine Engine { get; }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public WorkItem AddTicket(string id, string title = "Add a greeting endpoint", string? readySetBy = "alice", bool acceptanceCriteria = true, string? parentTag = "spec-approved", string description = "")
    {
        var item = new WorkItem
        {
            Id = id,
            Title = title,
            Url = $"https://example.test/o/r/issues/{id}",
            Description = (description.Length > 0 ? description : "Return a friendly greeting from GET /hello.") +
                          (acceptanceCriteria ? "\n\n## Acceptance criteria\n\n- GET /hello returns 200 with \"hello\"" : ""),
            Tags = [Config.Signals.Ready],
            Parent = parentTag is null ? null : new WorkItemParent("10", "Greeting spec", "https://example.test/o/r/issues/10", "The spec.", [parentTag]),
            ReadySetBy = readySetBy,
            CommitReference = "#" + id,
        };
        Tracker.Items[id] = item;
        return item;
    }

    public Task TickAsync() => Engine.TickAsync(Ct);

    /// <summary>Moves time past the poll interval, so the next tick polls and checks merges.</summary>
    public Task TickWithPollAsync()
    {
        Time.Advance(TimeSpan.FromSeconds(Config.Factory.PollIntervalSeconds + 1));
        return Engine.TickAsync(Ct);
    }

    public RunRecord SingleRun() => Assert.Single(Store.Recent());

    public void Dispose() => _temp.Dispose();
}
