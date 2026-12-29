using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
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

    /// <summary>Only the search for ready tickets fails.</summary>
    public bool SearchFails { get; set; }

    /// <summary>Happens before the search for ready tickets answers.</summary>
    public Action Searching { get; set; } = () => { };

    public Task<IReadOnlyList<WorkItem>> FindReadyAsync(CancellationToken cancellationToken)
    {
        Searching();
        return SearchFails ? throw new TrackerException("503 Service Unavailable") : Task.FromResult<IReadOnlyList<WorkItem>>(Items.Values.Where(i => i.HasTag(Signals.Ready)).OrderBy(i => i.Id, StringComparer.Ordinal).ToList());
    }

    public Task<WorkItem> GetAsync(string id, CancellationToken cancellationToken) =>
        Items.TryGetValue(id, out var item) ? Task.FromResult(item) : throw new TrackerException($"no item {id}");

    public Task SetStateAsync(string id, FactoryState state, CancellationToken cancellationToken)
    {
        ThrowIfDown();
        States.Add((id, state));
        Items[id] = Items[id] with { Tags = TrackerText.MergeSignals(Items[id].Tags, Signals, state) };
        return Task.CompletedTask;
    }

    /// <summary>The tracker does not answer.</summary>
    public bool Down { get; set; }

    public Task CommentAsync(string id, string markdown, CancellationToken cancellationToken)
    {
        ThrowIfDown();
        Comments.Add((id, markdown));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<TrackerComment>> GetCommentsAsync(string id, DateTimeOffset since, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<TrackerComment>>(HumanComments.Where(c => c.CreatedAt > since).ToList());

    /// <summary>Items that are linked below others, by the id of the spec.</summary>
    public Dictionary<string, List<ChildItem>> Children { get; } = [];

    public Task<IReadOnlyList<ChildItem>> GetChildrenAsync(string id, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ChildItem>>(Children.TryGetValue(id, out var children)
            ? children.Select(c => c with { IsDone = c.IsDone || (Items.TryGetValue(c.Id, out var item) && item.IsDone) }).ToList()
            : []);

    public List<(string Id, TextChange Change)> Changes { get; } = [];

    public Task<IReadOnlyList<TextChange>> GetTextChangesAsync(string id, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<TextChange>>(Changes.Where(c => c.Id == id).Select(c => c.Change).ToList());

    /// <summary>Who set a signal, by "id:signal". Alice, if nothing else is said.</summary>
    public Dictionary<string, string?> Setters { get; } = [];

    /// <summary>When a signal was set, by "id:signal".</summary>
    public Dictionary<string, DateTimeOffset> SetAt { get; } = [];

    public Task<SignalSetter?> FindSignalSetterAsync(string id, string signal, CancellationToken cancellationToken)
    {
        var by = Setters.TryGetValue($"{id}:{signal}", out var setter) ? setter : "alice";
        return Task.FromResult(by is null ? null : new SignalSetter(by, SetAt.TryGetValue($"{id}:{signal}", out var at) ? at : DateTimeOffset.UnixEpoch));
    }

    public List<string> MissingSignals { get; } = [];

    public int SignalChecks { get; private set; }

    public Task<IReadOnlyList<string>> MissingSignalsAsync(bool create, CancellationToken cancellationToken)
    {
        SignalChecks++;
        ThrowIfDown();
        IReadOnlyList<string> missing = [.. MissingSignals];
        if (create)
        {
            MissingSignals.Clear();
        }

        return Task.FromResult(missing);
    }

    private void ThrowIfDown()
    {
        if (Down)
        {
            throw new TrackerException("503 Service Unavailable");
        }
    }

    public void SetReady(string id, DateTimeOffset? at = null, string by = "alice") =>
        Items[id] = Items[id] with { Tags = [.. Items[id].Tags.Where(t => !Signals.All.Contains(t)), Signals.Ready], ReadySetBy = by, ReadySetAt = at ?? Items[id].ReadySetAt };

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
        var number = HeadOf is null ? 7 : 6 + Created.Count;
        return Task.FromResult(new PullRequestInfo($"PR_{number}", number, $"https://example.test/o/r/pull/{number}", draft.SourceBranch));
    }

    public bool PublishFails { get; set; }

    public Task PublishPullRequestAsync(PullRequestInfo pullRequest, CancellationToken cancellationToken)
    {
        if (PublishFails)
        {
            throw new TrackerException("502 Bad Gateway");
        }

        Published = true;
        Status = PullRequestStatus.Open;
        return Task.CompletedTask;
    }

    public Task<PullRequestStatus> GetPullRequestStatusAsync(PullRequestInfo pullRequest, CancellationToken cancellationToken) => Task.FromResult(Status);

    public Task<string?> CommentOnPullRequestAsync(PullRequestInfo pullRequest, string markdown, CancellationToken cancellationToken)
    {
        PullRequestComments.Add(markdown);
        return Task.FromResult<string?>($"{pullRequest.Url}#comment-{PullRequestComments.Count}");
    }

    /// <summary>What the pull request looks like; the status comes from <see cref="Status"/>, the head from <see cref="Head"/>.</summary>
    public PullRequestDetails Details { get; set; } = new() { Status = PullRequestStatus.Open, HasConflicts = false };

    public Func<string> Head { get; set; } = () => "";

    /// <summary>Set for tests with several pull requests: each has its own number, head and end.</summary>
    public Func<PullRequestInfo, string?>? HeadOf { get; set; }

    /// <summary>Set for tests in which one of several pull requests looks different, by its number.</summary>
    public Func<int, PullRequestDetails?>? DetailsOf { get; set; }

    private readonly HashSet<string> _merged = [];

    /// <summary>Checks per commit on the base branch.</summary>
    public Dictionary<string, List<CheckInfo>> BaseChecks { get; } = [];

    public List<(string Commit, string Method)> Merges { get; } = [];

    public Func<MergeOutcome>? OnMerge { get; set; }

    /// <summary>The connection breaks after the host did what it was asked for.</summary>
    public bool MergeAnswerLost { get; set; }

    /// <summary>What has to happen before the host answers a question about a pull request, by its number.</summary>
    public Func<int, CancellationToken, Task> BeforeAnswer { get; set; } = (_, _) => Task.CompletedTask;

    public async Task<PullRequestDetails> GetPullRequestAsync(PullRequestInfo pullRequest, CancellationToken cancellationToken)
    {
        await BeforeAnswer(pullRequest.Number, cancellationToken);
        return HeadOf is not null
            ? (DetailsOf?.Invoke(pullRequest.Number) ?? Details) with { Status = _merged.Contains(pullRequest.Url) ? PullRequestStatus.Merged : PullRequestStatus.Open, HeadCommit = HeadOf(pullRequest) ?? "" }
            : Details with { Status = Status, HeadCommit = Details.HeadCommit.Length > 0 ? Details.HeadCommit : Head() };
    }

    /// <summary>The commits whose checks were asked for.</summary>
    public List<string> CheckQuestions { get; } = [];

    public Task<IReadOnlyList<CheckInfo>> GetCommitChecksAsync(string branch, string commit, CancellationToken cancellationToken)
    {
        CheckQuestions.Add(commit);
        return Task.FromResult<IReadOnlyList<CheckInfo>>(BaseChecks.TryGetValue(commit, out var checks) ? checks : []);
    }

    public bool NearLimit { get; set; }

    public bool IsNearLimit(DateTimeOffset now) => NearLimit;

    /// <summary>What has to happen before the host merges.</summary>
    public Func<Task> BeforeMerge { get; set; } = () => Task.CompletedTask;

    public ExpectedChecks Expected { get; set; } = ExpectedChecks.None;

    public Task<ExpectedChecks> GetExpectedChecksAsync(string branch, DateTimeOffset mergedBefore, CancellationToken cancellationToken) => Task.FromResult(Expected);

    public Task<string?> GetCheckLogAsync(CheckInfo check, CancellationToken cancellationToken) => Task.FromResult<string?>($"log of {check.Name}: expected 200 but was 500");

    public async Task<MergeOutcome> MergePullRequestAsync(PullRequestInfo pullRequest, string commit, string method, CancellationToken cancellationToken)
    {
        await BeforeMerge();
        Merges.Add((commit, method));
        var outcome = OnMerge?.Invoke() ?? new MergeOutcome(Merged: true, Accepted: true);
        if (outcome.Merged)
        {
            Status = PullRequestStatus.Merged;
            _merged.Add(pullRequest.Url);
        }

        return MergeAnswerLost ? throw new HttpRequestException("The connection broke.") : outcome;
    }

    public Task<string> VerifyAsync(CancellationToken cancellationToken) => Task.FromResult("ok");

    public Task<string?> CurrentUserAsync(CancellationToken cancellationToken) => Task.FromResult<string?>("alice");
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

    /// <summary>Happens before an agent starts.</summary>
    public Action Starting { get; set; } = () => { };

    public Task<RunnerHandle> StartAsync(RunnerStartRequest request, CancellationToken cancellationToken)
    {
        Starting();
        if (FailStartOf is not null && request.ReviewName == FailStartOf)
        {
            throw new RunnerException("the runner is not available");
        }

        var id = $"thread-{Starts.Count + 1}";
        var worktree = Path.Combine(root, id);
        Directory.CreateDirectory(worktree);
        var handle = new RunnerHandle(Kind, id, worktree, $"https://t3.test/{id}");
        Starts.Add((request, handle));
        _status[id] = new RunnerStatus(RunnerActivity.Running, worktree);
        return Task.FromResult(handle);
    }

    public int StatusQuestions { get; private set; }

    public Task<RunnerStatus> GetStatusAsync(RunnerHandle handle, CancellationToken cancellationToken)
    {
        StatusQuestions++;
        return Task.FromResult(_status.TryGetValue(handle.Id, out var s) ? s : new RunnerStatus(RunnerActivity.Unknown, Error: "unknown thread"));
    }

    public Task<RunnerHandle> SendAsync(RunnerHandle handle, RunnerFollowUp followUp, CancellationToken cancellationToken)
    {
        Sent.Add((handle.Id, followUp.Message));
        _status[handle.Id] = new RunnerStatus(RunnerActivity.Running, handle.WorktreePath);
        return Task.FromResult(handle);
    }

    /// <summary>The name of a review whose start fails.</summary>
    public string? FailStartOf { get; set; }

    public List<string> Stopped { get; } = [];

    /// <summary>False behaves like T3 Code, which cannot interrupt a thread from the command line.</summary>
    public bool CanStop { get; set; } = true;

    public Task<bool> StopAsync(RunnerHandle handle, CancellationToken cancellationToken)
    {
        if (CanStop)
        {
            Stopped.Add(handle.Id);
            _status[handle.Id] = new RunnerStatus(RunnerActivity.Failed, handle.WorktreePath);
        }

        return Task.FromResult(CanStop);
    }

    public List<string> Settled { get; } = [];

    public bool SettleFails { get; set; }

    public Task SettleAsync(RunnerHandle handle, CancellationToken cancellationToken)
    {
        if (SettleFails)
        {
            throw new RunnerException("t3 is not running");
        }

        Settled.Add(handle.Id);
        return Task.CompletedTask;
    }

    public Task CleanupAsync(RunnerHandle handle, string repositoryPath, CancellationToken cancellationToken)
    {
        Cleaned.Add(handle.Id);
        return Task.CompletedTask;
    }

    public void Set(RunnerHandle handle, RunnerActivity activity, string? lastMessage = null, AgentUsage? usage = null, string? turn = null) =>
        _status[handle.Id] = new RunnerStatus(activity, handle.WorktreePath, lastMessage) { Usage = usage, Turn = turn };

    public List<(string Criterion, string Proof)> Criteria { get; } = [];

    public List<string> Discoveries { get; } = [];

    public string? NeedsPerson { get; set; }

    /// <summary>The implementer of one ticket ends its turn.</summary>
    public void FinishImplementationOf(string ticket)
    {
        var handle = Starts.Last(s => s.Request.Role == AgentRole.Implement && s.Request.Title.Contains($"#{ticket} ", StringComparison.Ordinal)).Handle;
        WriteJson(handle, AgentResult.RelativePath, new { status = "done", summary = "Implemented it." });
        Set(handle, RunnerActivity.Finished);
    }

    /// <summary>The implementer ends its turn and leaves a result file.</summary>
    public void FinishImplementation(string status = "done", string summary = "Implemented it.", string? blockedReason = null, params string[] questions)
    {
        var handle = LastImplement;
        WriteJson(handle, AgentResult.RelativePath, new
        {
            status,
            summary,
            blockedReason,
            questions,
            testsAdded = new[] { "tests/HelloTests.cs" },
            criteria = Criteria.Select(c => new { criterion = c.Criterion, proof = c.Proof }),
            discoveries = Discoveries,
        });
        Set(handle, RunnerActivity.Finished);
    }

    /// <summary>The reviewer ends its turn with a verdict.</summary>
    public void FinishReview(string verdict, params (string Severity, string Message)[] findings) => FinishReview(LastReview, verdict, findings);

    /// <summary>The handle of the newest agent of a named review; null is the general one.</summary>
    public RunnerHandle ReviewOf(string? name) => Starts.Last(s => s.Request.Role == AgentRole.Review && s.Request.ReviewName == name).Handle;

    public void FinishReview(RunnerHandle handle, string verdict, params (string Severity, string Message)[] findings)
    {
        WriteJson(handle, ReviewResult.RelativePath, new
        {
            verdict,
            summary = $"Review says {verdict}.",
            findings = findings.Select(f => new { severity = f.Severity, file = "src/Hello.cs", line = 3, message = f.Message }),
            needsPerson = NeedsPerson,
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

    /// <summary>What has to happen before the gates end.</summary>
    public Func<CancellationToken, Task> BeforeEnd { get; set; } = _ => Task.CompletedTask;

    public async Task<IReadOnlyList<GateResult>> RunAsync(string worktree, ProjectOptions project, string logDirectory, int round, CancellationToken cancellationToken)
    {
        await BeforeEnd(cancellationToken);
        Calls++;
        var passed = Outcomes.Count == 0 || Outcomes.Dequeue();
        IReadOnlyList<GateResult> results =
        [
            new GateResult("build", "dotnet build", 0, false, TimeSpan.FromSeconds(3), "Build succeeded.", Path.Combine(logDirectory, "build.log")),
            new GateResult("test", "dotnet test", passed ? 0 : 1, false, TimeSpan.FromSeconds(5), passed ? "Passed: 12" : "Failed HelloTests.Greets", Path.Combine(logDirectory, "test.log")),
        ];
        return results;
    }
}

internal sealed class FakeGit : IGit
{
    public List<string> Uncommitted { get; set; } = [];

    public int CommitsAhead { get; set; } = 2;

    public List<string> Changed { get; set; } = ["src/Hello.cs", "tests/HelloTests.cs"];

    public List<(string Url, string Branch, AccessToken? Token)> Pushes { get; } = [];

    public int Fetches { get; private set; }

    public Action Pushed { get; set; } = () => { };

    public Task<ProcessResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken cancellationToken, TimeSpan? timeout = null) =>
        Task.FromResult(new ProcessResult(0, "", "", false, TimeSpan.Zero));

    public Task<IReadOnlyList<string>> ChangedFilesAsync(string worktree, string baseRef, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>(Changed);

    public Task<IReadOnlyList<string>> UncommittedFilesAsync(string worktree, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>(Uncommitted);

    /// <summary>Paths that are no file on the base branch.</summary>
    public HashSet<string> MissingFiles { get; } = [];

    public Task<bool> HasFileAsync(string repository, string revision, string path, CancellationToken cancellationToken) => Task.FromResult(!MissingFiles.Contains(path));

    /// <summary>Files on the base branch. Every other one has a short text.</summary>
    public Dictionary<string, string> Files { get; } = [];

    public Task<string?> ReadFileAsync(string repository, string revision, string path, CancellationToken cancellationToken) =>
        Task.FromResult(MissingFiles.Contains(path) ? null : Files.GetValueOrDefault(path, "Look closely."));

    public Task<int> CommitsAheadAsync(string worktree, string baseRef, CancellationToken cancellationToken) => Task.FromResult(CommitsAhead);

    /// <summary>HEAD of the implementation worktree. Every agent turn that commits sets a new one.</summary>
    public string Head { get; set; } = "c1";

    /// <summary>Commits that are part of HEAD's history besides HEAD itself.</summary>
    public HashSet<string> History { get; } = ["c1"];

    public string BaseTip { get; set; } = "b1";

    public int Behind { get; set; }

    public bool MergeConflicts { get; set; }

    /// <summary>Set for tests with several pull requests: the worktrees that have the newest base branch. The others are one commit behind.</summary>
    public HashSet<string>? UpToDate { get; set; }

    private readonly Dictionary<string, string> _heads = [];

    public string ChangeId { get; set; } = "change-1";

    public List<DiffEntry> Diff { get; set; } = [new("src/Hello.cs", 20, 2), new("tests/HelloTests.cs", 15, 0)];

    public void Commit(string id)
    {
        Head = id;
        History.Add(id);
    }

    public Task<string> CommitAsync(string worktree, string revision, CancellationToken cancellationToken) => Task.FromResult(revision == "HEAD" ? _heads.GetValueOrDefault(worktree, Head) : BaseTip);

    public Task<int> CommitsBehindAsync(string worktree, string baseRef, CancellationToken cancellationToken) => Task.FromResult(UpToDate is null ? Behind : UpToDate.Contains(worktree) ? 0 : 1);

    public Task<bool> ContainsCommitAsync(string worktree, string commit, CancellationToken cancellationToken) => Task.FromResult(History.Contains(commit));

    public Task<IReadOnlyList<DiffEntry>> DiffAsync(string worktree, string baseRef, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<DiffEntry>>(Diff);

    public Task<string> ChangeIdAsync(string worktree, string baseRef, CancellationToken cancellationToken) => Task.FromResult(ChangeId);

    public Task<bool> MergeBaseAsync(string worktree, string baseRef, CancellationToken cancellationToken)
    {
        if (!MergeConflicts && UpToDate is not null)
        {
            UpToDate.Add(worktree);
            History.Add(_heads[worktree] = _heads.GetValueOrDefault(worktree, Head) + "+" + BaseTip);
        }
        else if (!MergeConflicts)
        {
            Behind = 0;
            Commit(Head + "+" + BaseTip);
        }

        return Task.FromResult(!MergeConflicts);
    }

    public bool FetchFails { get; set; }

    /// <summary>Set for tests in which the clone knows a new base branch only after a fetch.</summary>
    public string? RemoteTip { get; set; }

    public Action Fetched { get; set; } = () => { };

    public Task FetchAsync(string repository, string remote, string? hostUrl, AccessToken? token, CancellationToken cancellationToken)
    {
        Fetches++;
        if (RemoteTip is not null && RemoteTip != BaseTip)
        {
            BaseTip = RemoteTip;
            UpToDate?.Clear();
        }

        Fetched();
        return FetchFails ? throw new GitException("the remote end hung up unexpectedly") : Task.CompletedTask;
    }

    public Task<string?> RemoteUrlAsync(string repository, string remote, CancellationToken cancellationToken) => Task.FromResult<string?>("https://example.test/o/r.git");

    /// <summary>The connection breaks after the host took the push.</summary>
    public bool PushAnswerLost { get; set; }

    public Task PushAsync(string repository, string remoteUrl, string branch, AccessToken? token, CancellationToken cancellationToken)
    {
        Pushes.Add((remoteUrl, branch, token));
        Pushed();
        return PushAnswerLost ? throw new GitException("the remote end hung up unexpectedly") : Task.CompletedTask;
    }

    public Task AddWorktreeAsync(string repository, string path, string branch, string startPoint, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task AddDetachedWorktreeAsync(string repository, string path, string commitish, CancellationToken cancellationToken) => Task.CompletedTask;

    public List<string> RemovedWorktrees { get; } = [];

    public Task RemoveWorktreeAsync(string repository, string path, CancellationToken cancellationToken)
    {
        RemovedWorktrees.Add(path);
        return Task.CompletedTask;
    }

    public Task EnsureLocalExcludeAsync(string repository, string pattern, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Keeps the lines of the log.</summary>
internal sealed class ListLogger : ILogger
{
    private readonly Lock _sync = new();

    public List<string> Lines { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_sync)
        {
            Lines.Add($"{logLevel}: {formatter(state, exception)}");
        }
    }
}

/// <summary>A complete factory with fakes around the real engine, store and state machine.</summary>
internal sealed class Factory : IDisposable
{
    private readonly TempDirectory _temp = new();

    private string _pushed = "";

    public Factory(Action<FactoryConfig>? configure = null, Action<ProjectOptions>? project = null, IBoardMirror? board = null, AgentOptions? agents = null, IProjectUpdates? updates = null)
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

        // Most tests are about something else than CI before the review; those about it set a time.
        Config = new FactoryConfig();
        Config.Factory.ChecksWaitMinutes = 0;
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
        Host.Head = () => _pushed;
        Git.Pushed = () => _pushed = Git.Head;
        Bus = new EventBus();
        Store = new RunStore(Paths.DatabaseFile);
        Context = new ProjectContext(Project, Tracker, Host, agents ?? new AgentOptions(), board);
        Engine = new FactoryEngine(Config, Paths, Store, Runner, Gate, Git, Bus, Log, Time, [Context], updates);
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

    public ListLogger Log { get; } = new();

    public RunStore Store { get; }

    public ProjectContext Context { get; }

    public FactoryEngine Engine { get; }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public WorkItem AddTicket(string id, string title = "Add a greeting endpoint", string? readySetBy = "alice", bool acceptanceCriteria = true, bool inSpec = true, string description = "")
    {
        var item = new WorkItem
        {
            Id = id,
            Title = title,
            Url = $"https://example.test/o/r/issues/{id}",
            Description = (description.Length > 0 ? description : "Return a friendly greeting from GET /hello.") +
                          (acceptanceCriteria ? "\n\n## Acceptance criteria\n\n- GET /hello returns 200 with \"hello\"" : ""),
            Tags = [Config.Signals.Ready],
            Parent = inSpec ? new WorkItemParent("10", "Greeting spec", "https://example.test/o/r/issues/10", "The spec.", []) : null,
            ReadySetBy = readySetBy,
            ReadySetAt = Time.Now,
            CommitReference = "#" + id,
        };
        Tracker.Items[id] = item;
        return item;
    }

    /// <summary>The spec 10 with linked tickets. Only the spec carries the ready signal.</summary>
    public void AddSpec(params string[] tickets)
    {
        foreach (var id in tickets)
        {
            AddTicket(id, $"Step {id}");
            Tracker.Items[id] = Tracker.Items[id] with { Tags = ["bug"], ReadySetBy = null, ReadySetAt = null };
        }

        Tracker.Items["10"] = new WorkItem { Id = "10", Title = "Greeting spec", Url = "https://example.test/o/r/issues/10", Description = "The spec.", CommitReference = "#10" };
        Tracker.Children["10"] = [.. tickets.Select(id => new ChildItem(id, $"Step {id}", IsDone: false))];
        Tracker.SetReady("10", Time.Now);
    }

    /// <summary>A new engine that knows only what is in the store.</summary>
    public FactoryEngine Restarted() => new(Config, Paths, Store, Runner, Gate, Git, Bus, NullLogger.Instance, Time, [Context]);

    public Task TickAsync() => Engine.TickAsync(Ct);

    /// <summary>Moves time past the poll interval, so the next tick polls and checks merges.</summary>
    public Task TickWithPollAsync()
    {
        Time.Advance(TimeSpan.FromSeconds(Config.Factory.PollIntervalSeconds + 1));
        return Engine.TickAsync(Ct);
    }

    /// <summary>Lets time pass while the factory runs, in steps short enough not to look like downtime.</summary>
    public async Task WorkAsync(TimeSpan duration)
    {
        for (var passed = TimeSpan.Zero; passed < duration; passed += TimeSpan.FromMinutes(1))
        {
            Time.Advance(TimeSpan.FromMinutes(1));
            await Engine.TickAsync(Ct);
        }
    }

    /// <summary>Brings a ticket through gates and review to a published pull request.</summary>
    public async Task<RunRecord> PublishAsync(string id = "12", bool inSpec = true)
    {
        AddTicket(id, inSpec: inSpec);
        await TickWithPollAsync();
        Runner.FinishImplementation();
        await TickAsync();
        Time.Advance(TimeSpan.FromMinutes(3));
        Runner.FinishReview("approve");
        await TickAsync();
        var run = Store.OpenRunFor("demo", id)!;
        Assert.Equal(FactoryState.Published, run.State);
        return run;
    }

    public RunRecord SingleRun() => Assert.Single(Store.Recent());

    public void Dispose() => _temp.Dispose();
}
