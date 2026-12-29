using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Engine;
using SpecSmelter.Core.Infrastructure;
using SpecSmelter.Core.Runners;
using SpecSmelter.Core.Storage;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Tests;

/// <summary>
/// The engine with many tickets at the same time in a world where answers are slow, fail or get lost,
/// where merges cause conflicts, and where the factory is stopped in the middle of a round. Whatever
/// happens, every ticket has to end merged, once, and none of the rules below may be broken on the way.
/// </summary>
public sealed class ChaosTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    public async Task Every_ticket_is_merged_once_and_nothing_is_left_behind(int seed, bool trouble)
    {
        const int Tickets = 8;
        const int Slots = 4;
        using var temp = new TempDirectory();
        var time = new ManualTime(new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero));
        var world = new ChaosWorld(seed, trouble, time, Path.Combine(temp.Path, "threads"));
        var paths = AppPaths.Resolve(
            name => name switch
            {
                AppPaths.ConfigDirVariable => Path.Combine(temp.Path, "config"),
                AppPaths.StateDirVariable => Path.Combine(temp.Path, "state"),
                "HOME" => temp.Path,
                _ => null,
            },
            OperatingSystemKind.Linux);
        paths.EnsureDirectories();
        var config = new FactoryConfig();
        config.Factory.PollIntervalSeconds = 30;
        config.Factory.MaxParallelRuns = Slots;
        config.Factory.RepairRounds = config.Factory.ReviewRounds = config.Factory.PullRequestRounds = config.Factory.ConflictRounds = 50;
        config.Factory.FailuresBeforePause = 1000;
        var project = new ProjectOptions
        {
            Name = "demo",
            Tracker = new TrackerOptions { Kind = TrackerKinds.GitHub, GitHub = new GitHubTrackerOptions { Owner = "o", Repo = "r" } },
            Repository = new RepositoryOptions { Kind = RepositoryKinds.GitHub, Name = "o/r", LocalPath = Path.Combine(temp.Path, "repo") },
            AuthorizedUsers = ["alice"],
            Gates = [new GateOptions { Name = "test", Run = "dotnet test" }],
        };
        project.AutoMerge.Mode = AutoMergeModes.On;
        project.AutoMerge.MaxFixRounds = 100;
        config.Projects.Add(project);
        var agents = new AgentOptions
        {
            Implement = new AgentRef { Harness = "claude", Model = "claude-opus-5-6" },
            Review = new AgentRef { Harness = "codex", Model = "gpt-5.5" },
        };
        var store = new RunStore(paths.DatabaseFile);
        for (var i = 1; i <= Tickets; i++)
        {
            world.AddTicket(i.ToString(CultureInfo.InvariantCulture));
        }

        var engine = Start();
        var random = new Random(seed);
        var (rounds, quickRounds) = (0, 0);
        while (world.Merged.Count < Tickets || store.OpenRuns().Count > 0)
        {
            Assert.True(++rounds < 1500, $"Not done after {rounds} rounds: {string.Join("; ", store.OpenRuns().Select(r => $"{r.WorkItemId} {r.State}/{r.Phase} {r.Question ?? r.LastError ?? r.PullRequestNote} {string.Join(' ', r.AutoMerge?.Reasons ?? [])}"))}");
            var (after, quick) = engine.NextRound();
            quickRounds += quick ? 1 : 0;
            time.Advance(after + TimeSpan.FromSeconds(1));
            world.LetAgentsWork();
            world.AnswerAsPerson(store);
            var crash = trouble && random.Next(12) == 0;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Factory.Ct);
            if (crash)
            {
                stop.CancelAfter(random.Next(1, 12));
            }

            try
            {
                await engine.TickAsync(stop.Token, quick).WaitAsync(TimeSpan.FromSeconds(30), Factory.Ct);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && !Factory.Ct.IsCancellationRequested)
            {
            }

            Assert.True(world.InFlight == 0, "Something goes on after its round.");
            Assert.True(engine.BusySlots <= Slots, $"{engine.BusySlots} of {Slots} slots are in use.");
            Assert.True(world.RunsAtWork <= Slots, $"Agents of {world.RunsAtWork} runs work at the same time.");
            if (crash)
            {
                engine = Start();
            }
        }

        Assert.Empty(world.Violations);
        Assert.Equal(Tickets, world.Merged.Distinct().Count());
        Assert.Equal(Tickets, world.Merged.Count);
        Assert.Equal(0, engine.BusySlots);
        Assert.All(Enumerable.Range(1, Tickets), i => Assert.Equal(FactoryState.Done, store.LastRunFor("demo", i.ToString(CultureInfo.InvariantCulture))!.State));
        Assert.True(world.MostAtOnce > 1, "Nothing happened at the same time.");
        Assert.True(quickRounds > 0, "There was no quick round.");

        FactoryEngine Start()
        {
            var next = new FactoryEngine(config, paths, store, world, world, world, new EventBus(), NullLogger.Instance, time, [new ProjectContext(project, world, world, agents)]);
            world.Wake = () => next.Wake(forcePoll: true);
            return next;
        }
    }
}

/// <summary>Tracker, host, clone and agents of one project. It takes its time, and with trouble it fails now and then.</summary>
internal sealed class ChaosWorld(int seed, bool trouble, ManualTime time, string root) : ITracker, IGitHost, IRunner, IGit, IScriptGate
{
    private static readonly TimeSpan CiTakes = TimeSpan.FromSeconds(45);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Lock _sync = new();
    private readonly Random _random = new(seed);
    private readonly Dictionary<string, WorkItem> _items = [];
    private readonly Dictionary<string, Agent> _agents = [];
    private readonly List<Pull> _pulls = [];
    private readonly ConcurrentDictionary<string, int> _users = new();

    /// <summary>When each commit of the base branch got there. The place in the list is its name.</summary>
    private readonly List<DateTimeOffset> _main = [time.Now.AddDays(-1)];

    /// <summary>The newest commit of the base branch that the clone knows.</summary>
    private int _fetched;
    private int _commits;
    private int _inFlight;

    public Action Wake { get; set; } = () => { };

    public List<string> Violations { get; } = [];

    public List<string> Merged { get; } = [];

    public int InFlight => Volatile.Read(ref _inFlight);

    public int MostAtOnce { get; private set; }

    public int RunsAtWork
    {
        get
        {
            lock (_sync)
            {
                return _agents.Values.Where(a => a.Works).Select(a => a.RunId).Distinct().Count();
            }
        }
    }

    public string Kind => "chaos";

    public string PushUrl => "https://example.test/o/r.git";

    private string Tip => $"b{_main.Count - 1}";

    private sealed class Agent
    {
        public required string RunId { get; init; }

        public required bool Implements { get; init; }

        public required string Ticket { get; init; }

        public required string Worktree { get; init; }

        public required string Branch { get; init; }

        public string Head { get; set; } = "";

        public int Base { get; set; }

        public HashSet<string> History { get; } = [];

        public bool Works { get; set; } = true;

        public bool HasConflict { get; set; }

        public int Resolved { get; set; }
    }

    private sealed class Pull
    {
        public required int Number { get; init; }

        public required string Ticket { get; init; }

        public required string Branch { get; init; }

        public string Head { get; set; } = "";

        public int Base { get; set; }

        public DateTimeOffset PushedAt { get; set; }

        public bool IsPublished { get; set; }

        public bool IsMerged { get; set; }
    }

    // ------------------------------------------------------------------ what people and agents do

    public void AddTicket(string id) => _items[id] = new WorkItem
    {
        Id = id,
        Title = $"Ticket {id}",
        Url = $"https://example.test/o/r/issues/{id}",
        Description = "Write a file.\n\n## Acceptance criteria\n\n- The file is there",
        Tags = [new SignalOptions().Ready, new SignalOptions().AutoMerge],
        ReadySetBy = "alice",
        ReadySetAt = time.Now,
        CommitReference = "#" + id,
    };

    /// <summary>Some agents end their turn, others need longer.</summary>
    public void LetAgentsWork()
    {
        lock (_sync)
        {
            foreach (var agent in _agents.Values.Where(a => a.Works && _random.Next(3) > 0).ToList())
            {
                agent.Works = false;
                object result;
                if (agent.Implements)
                {
                    if (agent.HasConflict)
                    {
                        agent.HasConflict = false;
                        agent.Base = _fetched;
                        agent.Resolved++;
                    }

                    Commit(agent);
                    result = new { status = "done", summary = "Done." };
                }
                else
                {
                    result = _random.Next(6) == 0
                        ? new { verdict = "changes", summary = "No.", findings = new[] { new { severity = "major", file = "a.txt", line = 1, message = "Wrong." } } }
                        : (object)new { verdict = "approve", summary = "Yes." };
                }

                var path = Path.Combine(agent.Worktree, agent.Implements ? AgentResult.RelativePath : ReviewResult.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(result, Json));
            }
        }
    }

    /// <summary>A person starts a ticket again that the factory gave back, for example because the tracker did not answer at its start.</summary>
    public void AnswerAsPerson(RunStore store)
    {
        foreach (var run in store.OpenRuns().Where(r => r.State.WaitsForHuman()))
        {
            lock (_sync)
            {
                var item = _items[run.WorkItemId];
                _items[run.WorkItemId] = item with { Tags = [new SignalOptions().Ready, new SignalOptions().AutoMerge], ReadySetAt = time.Now };
            }
        }
    }

    private void Commit(Agent agent)
    {
        agent.Head = $"c{++_commits}-on-b{agent.Base}";
        agent.History.Add(agent.Head);
    }

    // ------------------------------------------------------------------ slow, unreliable, and watched

    /// <summary>Every call takes a while. With trouble, one of about thirty fails before it did anything.</summary>
    private async Task<IDisposable> CallAsync(string? alone, CancellationToken cancellationToken, Func<string, Exception>? failure = null)
    {
        int wait;
        bool fails, wakes;
        lock (_sync)
        {
            wait = _random.Next(4);
            fails = trouble && failure is not null && _random.Next(30) == 0;
            wakes = trouble && _random.Next(60) == 0;
        }

        var use = new Use(this, alone);
        try
        {
            if (wait == 0)
            {
                await Task.Yield();
            }
            else
            {
                await Task.Delay(wait - 1, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (wakes)
            {
                Wake();
            }

            return fails ? throw failure!("the connection broke") : use;
        }
        catch
        {
            use.Dispose();
            throw;
        }
    }

    /// <summary>Counts who is at work, and notes when two do what only one may do at a time.</summary>
    private sealed class Use : IDisposable
    {
        private readonly ChaosWorld _world;
        private readonly string? _alone;

        public Use(ChaosWorld world, string? alone)
        {
            (_world, _alone) = (world, alone);
            var all = Interlocked.Increment(ref world._inFlight);
            lock (world._sync)
            {
                world.MostAtOnce = Math.Max(world.MostAtOnce, all);
            }

            if (alone is not null && world._users.AddOrUpdate(alone, 1, (_, n) => n + 1) > 1)
            {
                world.Violate($"Two at the same time: {alone}.");
            }
        }

        public void Dispose()
        {
            if (_alone is not null)
            {
                _world._users.AddOrUpdate(_alone, 0, (_, n) => n - 1);
            }

            Interlocked.Decrement(ref _world._inFlight);
        }
    }

    private void Violate(string what)
    {
        lock (_sync)
        {
            Violations.Add(what);
        }
    }

    private static TrackerException Tracker(string message) => new(message);

    private static GitException Broken(string message) => new(message);

    private async Task<T> AskAsync<T>(string? alone, Func<T> answer, CancellationToken cancellationToken, Func<string, Exception>? failure = null)
    {
        using var call = await CallAsync(alone, cancellationToken, failure);
        lock (_sync)
        {
            return answer();
        }
    }

    private Task DoAsync(string? alone, Action action, CancellationToken cancellationToken, Func<string, Exception>? failure = null) =>
        AskAsync(alone, () => { action(); return true; }, cancellationToken, failure);

    // ------------------------------------------------------------------ tracker

    public Task<IReadOnlyList<WorkItem>> FindReadyAsync(CancellationToken cancellationToken) =>
        AskAsync<IReadOnlyList<WorkItem>>(null, () => [.. _items.Values.Where(i => i.HasTag(new SignalOptions().Ready) && !i.IsDone)], cancellationToken, Tracker);

    public Task<WorkItem> GetAsync(string id, CancellationToken cancellationToken) => AskAsync(null, () => _items[id], cancellationToken, Tracker);

    public Task<IReadOnlyList<ChildItem>> GetChildrenAsync(string id, CancellationToken cancellationToken) => AskAsync<IReadOnlyList<ChildItem>>(null, () => [], cancellationToken, Tracker);

    public Task<IReadOnlyList<TextChange>> GetTextChangesAsync(string id, CancellationToken cancellationToken) => AskAsync<IReadOnlyList<TextChange>>(null, () => [], cancellationToken, Tracker);

    public Task SetStateAsync(string id, FactoryState state, CancellationToken cancellationToken) =>
        DoAsync($"ticket {id}", () => _items[id] = _items[id] with { Tags = TrackerText.MergeSignals(_items[id].Tags, new SignalOptions(), state) }, cancellationToken, Tracker);

    public Task CommentAsync(string id, string markdown, CancellationToken cancellationToken) => DoAsync($"ticket {id}", () => { }, cancellationToken, Tracker);

    public Task<IReadOnlyList<TrackerComment>> GetCommentsAsync(string id, DateTimeOffset since, CancellationToken cancellationToken) =>
        AskAsync<IReadOnlyList<TrackerComment>>(null, () => [], cancellationToken, Tracker);

    public Task<SignalSetter?> FindSignalSetterAsync(string id, string signal, CancellationToken cancellationToken) =>
        AskAsync<SignalSetter?>(null, () => new SignalSetter("alice", time.Now), cancellationToken, Tracker);

    public Task<IReadOnlyList<string>> MissingSignalsAsync(bool create, CancellationToken cancellationToken) => AskAsync<IReadOnlyList<string>>(null, () => [], cancellationToken, Tracker);

    // ------------------------------------------------------------------ host

    public Task<AccessToken> GetPushTokenAsync(CancellationToken cancellationToken) => Task.FromResult(new AccessToken("secret", AccessTokenKind.GitHub, "test"));

    private Pull Of(PullRequestInfo info) => _pulls.Single(p => p.Number == info.Number);

    private static string Name(PullRequestInfo info) => $"pull request {info.Number}";

    /// <summary>Whether a merge between two commits of the base branch touches the same lines as the ticket. The same seed gives the same answer.</summary>
    private bool Conflicts(string ticket, int from) =>
        Enumerable.Range(from + 1, Math.Max(0, _main.Count - 1 - from)).Any(i => (((i * 7) + (int.Parse(ticket, CultureInfo.InvariantCulture) * 13) + seed) % 5) == 0);

    /// <summary>A few commits are red, but only without the base branch of the moment, so the agent can repair them.</summary>
    private static bool IsRed(string commit) => commit.StartsWith('c') && int.Parse(commit[1..commit.IndexOf('-', StringComparison.Ordinal)], CultureInfo.InvariantCulture) % 9 == 0;

    private CheckState CiOf(string commit, DateTimeOffset since) => time.Now - since < CiTakes ? CheckState.Pending : IsRed(commit) ? CheckState.Failed : CheckState.Passed;

    public Task<PullRequestInfo> CreatePullRequestAsync(PullRequestDraft draft, CancellationToken cancellationToken) => AskAsync(null, () =>
    {
        var pull = _pulls.Single(p => p.Branch == draft.SourceBranch);
        return new PullRequestInfo($"PR_{pull.Number}", pull.Number, $"https://example.test/o/r/pull/{pull.Number}", pull.Branch);
    }, cancellationToken, Tracker);

    public Task PublishPullRequestAsync(PullRequestInfo pullRequest, CancellationToken cancellationToken) =>
        DoAsync(Name(pullRequest), () => Of(pullRequest).IsPublished = true, cancellationToken, Tracker);

    public Task<PullRequestStatus> GetPullRequestStatusAsync(PullRequestInfo pullRequest, CancellationToken cancellationToken) =>
        AskAsync(Name(pullRequest), () => StatusOf(Of(pullRequest)), cancellationToken, Tracker);

    private static PullRequestStatus StatusOf(Pull pull) => pull.IsMerged ? PullRequestStatus.Merged : pull.IsPublished ? PullRequestStatus.Open : PullRequestStatus.Draft;

    public Task<string?> CommentOnPullRequestAsync(PullRequestInfo pullRequest, string markdown, CancellationToken cancellationToken) => AskAsync<string?>(Name(pullRequest), () => null, cancellationToken, Tracker);

    public Task<PullRequestDetails> GetPullRequestAsync(PullRequestInfo pullRequest, CancellationToken cancellationToken) => AskAsync(Name(pullRequest), () =>
    {
        var pull = Of(pullRequest);
        return new PullRequestDetails
        {
            Status = StatusOf(pull),
            HeadCommit = pull.Head,
            HasConflicts = Conflicts(pull.Ticket, pull.Base),
            Checks = [new CheckInfo("ci", "ci", CiOf(pull.Head, pull.PushedAt))],
        };
    }, cancellationToken, Tracker);

    public Task<IReadOnlyList<CheckInfo>> GetCommitChecksAsync(string branch, string commit, CancellationToken cancellationToken) =>
        AskAsync<IReadOnlyList<CheckInfo>>(null, () => [new CheckInfo("main-ci", "main-ci", CiOf(commit, _main[int.Parse(commit[1..], CultureInfo.InvariantCulture)]))], cancellationToken, Tracker);

    public Task<ExpectedChecks> GetExpectedChecksAsync(string branch, DateTimeOffset mergedBefore, CancellationToken cancellationToken) =>
        AskAsync(null, () => new ExpectedChecks([], ["ci"], ["main-ci"], 3), cancellationToken, Tracker);

    public Task<string?> GetCheckLogAsync(CheckInfo check, CancellationToken cancellationToken) => AskAsync<string?>(null, () => "red", cancellationToken, Tracker);

    public async Task<MergeOutcome> MergePullRequestAsync(PullRequestInfo pullRequest, string commit, string method, CancellationToken cancellationToken)
    {
        using var merging = await CallAsync("a merge", cancellationToken);
        using var call = await CallAsync(Name(pullRequest), cancellationToken);
        lock (_sync)
        {
            var pull = Of(pullRequest);
            var luck = trouble ? _random.Next(10) : 9;
            if (luck == 0)
            {
                return MergeOutcome.Refused(405, "Base branch was modified. Review and try the merge again.");
            }

            if (luck == 1)
            {
                return MergeOutcome.Refused(502, "Bad Gateway");
            }

            if (pull.Head != commit)
            {
                return MergeOutcome.Refused(409, "Head branch was modified. Review and try the merge again.");
            }

            Check(!pull.IsMerged, "it is merged already");
            Check(pull.Base == _main.Count - 1, $"it was tested with b{pull.Base}, and the base branch is at {Tip}");
            Check(CiOf(Tip, _main[^1]) == CheckState.Passed, $"the tests on {Tip} have not ended");
            Check(CiOf(pull.Head, pull.PushedAt) == CheckState.Passed, "its own tests are not green");
            pull.IsMerged = true;
            _main.Add(time.Now);
            Merged.Add(pull.Ticket);
            _items[pull.Ticket] = _items[pull.Ticket] with { IsDone = true };
            return luck == 2 ? throw new HttpRequestException("The answer got lost.") : new MergeOutcome(Merged: true, Accepted: true);

            void Check(bool holds, string what)
            {
                if (!holds)
                {
                    Violations.Add($"Pull request {pull.Number} was merged, but {what}.");
                }
            }
        }
    }

    public Task<string> VerifyAsync(CancellationToken cancellationToken) => Task.FromResult("ok");

    public Task<string?> CurrentUserAsync(CancellationToken cancellationToken) => Task.FromResult<string?>("alice");

    // ------------------------------------------------------------------ agents

    public Task PrepareAsync(string repositoryPath, CancellationToken cancellationToken) => DoAsync("the clone", () => { }, cancellationToken);

    public Task<RunnerHandle> StartAsync(RunnerStartRequest request, CancellationToken cancellationToken) => AskAsync("the clone", () =>
    {
        var id = $"thread-{_agents.Count + 1}";
        var worktree = Path.Combine(root, id);
        Directory.CreateDirectory(worktree);
        _agents[id] = new Agent
        {
            RunId = request.RunId,
            Implements = request.Role == AgentRole.Implement,
            Ticket = request.Title.Split('#')[1].Split(' ')[0],
            Worktree = worktree,
            Branch = request.Branch,
            Base = _fetched,
        };
        return new RunnerHandle(Kind, id, worktree, null);
    }, cancellationToken, message => new RunnerException(message));

    public Task<RunnerStatus> GetStatusAsync(RunnerHandle handle, CancellationToken cancellationToken) =>
        AskAsync(handle.Id, () => new RunnerStatus(_agents[handle.Id].Works ? RunnerActivity.Running : RunnerActivity.Finished, _agents[handle.Id].Worktree), cancellationToken);

    public Task<RunnerHandle> SendAsync(RunnerHandle handle, RunnerFollowUp followUp, CancellationToken cancellationToken) => AskAsync(handle.Id, () =>
    {
        var agent = _agents[handle.Id];
        agent.Works = true;
        agent.HasConflict = followUp.Message.Contains("conflict", StringComparison.OrdinalIgnoreCase);
        return handle;
    }, cancellationToken);

    public Task<bool> StopAsync(RunnerHandle handle, CancellationToken cancellationToken) => AskAsync(handle.Id, () =>
    {
        _agents[handle.Id].Works = false;
        return true;
    }, cancellationToken);

    public Task SettleAsync(RunnerHandle handle, CancellationToken cancellationToken) => DoAsync(handle.Id, () => { }, cancellationToken, message => new RunnerException(message));

    public Task CleanupAsync(RunnerHandle handle, string repositoryPath, CancellationToken cancellationToken) => DoAsync("the clone", () => { }, cancellationToken);

    public Task<IReadOnlyList<GateResult>> RunAsync(string worktree, ProjectOptions project, string logDirectory, int round, CancellationToken cancellationToken) =>
        AskAsync<IReadOnlyList<GateResult>>(worktree, () => [new GateResult("test", "dotnet test", _random.Next(12) == 0 ? 1 : 0, false, TimeSpan.Zero, "", "")], cancellationToken);

    // ------------------------------------------------------------------ git

    private Agent At(string worktree) => _agents.Values.Single(a => a.Worktree == worktree);

    public Task<ProcessResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken cancellationToken, TimeSpan? timeout = null) => throw new NotSupportedException();

    public Task<IReadOnlyList<string>> ChangedFilesAsync(string worktree, string baseRef, CancellationToken cancellationToken) => AskAsync<IReadOnlyList<string>>(null, () => ["a.txt"], cancellationToken);

    public Task<IReadOnlyList<string>> UncommittedFilesAsync(string worktree, CancellationToken cancellationToken) => AskAsync<IReadOnlyList<string>>(null, () => [], cancellationToken);

    public Task<bool> HasFileAsync(string repository, string revision, string path, CancellationToken cancellationToken) => Task.FromResult(true);

    public Task<string?> ReadFileAsync(string repository, string revision, string path, CancellationToken cancellationToken) => Task.FromResult<string?>("");

    public Task<int> CommitsAheadAsync(string worktree, string baseRef, CancellationToken cancellationToken) => AskAsync(null, () => 1, cancellationToken);

    public Task FetchAsync(string repository, string remote, string? hostUrl, AccessToken? token, CancellationToken cancellationToken) =>
        DoAsync("the clone", () => _fetched = _main.Count - 1, cancellationToken, Broken);

    public Task<string?> RemoteUrlAsync(string repository, string remote, CancellationToken cancellationToken) => Task.FromResult<string?>(PushUrl);

    public Task PushAsync(string repository, string remoteUrl, string branch, AccessToken? token, CancellationToken cancellationToken) => DoAsync(branch, () =>
    {
        var agent = _agents.Values.Single(a => a.Implements && a.Branch == branch);
        var pull = _pulls.SingleOrDefault(p => p.Branch == branch);
        if (pull is null)
        {
            _pulls.Add(pull = new Pull { Number = _pulls.Count + 1, Ticket = agent.Ticket, Branch = branch });
        }

        if (pull.Head != agent.Head)
        {
            (pull.Head, pull.Base, pull.PushedAt) = (agent.Head, agent.Base, time.Now);
        }

        if (trouble && _random.Next(25) == 0)
        {
            throw new GitException("the remote end hung up, but the host has the push");
        }
    }, cancellationToken, Broken);

    public Task AddWorktreeAsync(string repository, string path, string branch, string startPoint, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task AddDetachedWorktreeAsync(string repository, string path, string commitish, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task RemoveWorktreeAsync(string repository, string path, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task EnsureLocalExcludeAsync(string repository, string pattern, CancellationToken cancellationToken) => DoAsync("the clone", () => { }, cancellationToken);

    public Task<string> CommitAsync(string worktree, string revision, CancellationToken cancellationToken) => AskAsync(null, () => revision == "HEAD" ? At(worktree).Head : $"b{_fetched}", cancellationToken);

    public Task<int> CommitsBehindAsync(string worktree, string baseRef, CancellationToken cancellationToken) => AskAsync(null, () => _fetched - At(worktree).Base, cancellationToken);

    public Task<bool> ContainsCommitAsync(string worktree, string commit, CancellationToken cancellationToken) => AskAsync(null, () => At(worktree).History.Contains(commit), cancellationToken);

    public Task<IReadOnlyList<DiffEntry>> DiffAsync(string worktree, string baseRef, CancellationToken cancellationToken) => AskAsync<IReadOnlyList<DiffEntry>>(null, () => [new DiffEntry("a.txt", 1, 0)], cancellationToken);

    /// <summary>A resolved conflict changes how the change looks.</summary>
    public Task<string> ChangeIdAsync(string worktree, string baseRef, CancellationToken cancellationToken) => AskAsync(null, () => $"{At(worktree).Ticket}-{At(worktree).Resolved}", cancellationToken);

    public Task<bool> MergeBaseAsync(string worktree, string baseRef, CancellationToken cancellationToken) => AskAsync(worktree, () =>
    {
        var agent = At(worktree);
        if (Conflicts(agent.Ticket, agent.Base))
        {
            return false;
        }

        agent.Base = _fetched;
        Commit(agent);
        return true;
    }, cancellationToken);
}
