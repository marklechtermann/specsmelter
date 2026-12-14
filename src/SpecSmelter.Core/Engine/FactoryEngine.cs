using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Infrastructure;
using SpecSmelter.Core.Runners;
using SpecSmelter.Core.Storage;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Core.Engine;

/// <summary>
/// The deterministic factory loop. It polls the trackers, checks intake, claims tickets, starts one
/// agent run per ticket, runs the script gate, hands over to an independent review run, opens and
/// publishes the pull request and follows it to the merge. It is the only writer of factory state.
/// No LLM decides anything here; agents work only inside their runs.
/// </summary>
public sealed partial class FactoryEngine
{
    private const string PausedSetting = "paused";
    private static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TurnGrace = TimeSpan.FromSeconds(90);

    private readonly FactoryConfig _config;
    private readonly AppPaths _paths;
    private readonly RunStore _store;
    private readonly IRunner _runner;
    private readonly IScriptGate _gate;
    private readonly IGit _git;
    private readonly EventBus _bus;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, ProjectContext> _projects;
    private readonly SemaphoreSlim _tickLock = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly HashSet<string> _shadowSeen = [];
    private DateTimeOffset _lastPoll = DateTimeOffset.MinValue;
    private bool _forcePoll = true;

    public FactoryEngine(
        FactoryConfig config,
        AppPaths paths,
        RunStore store,
        IRunner runner,
        IScriptGate gate,
        IGit git,
        EventBus bus,
        ILogger logger,
        TimeProvider time,
        IEnumerable<ProjectContext> projects)
    {
        _config = config;
        _paths = paths;
        _store = store;
        _runner = runner;
        _gate = gate;
        _git = git;
        _bus = bus;
        _logger = logger;
        _time = time;
        _projects = projects.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        StartedAt = time.GetUtcNow();

        if (_store.GetSetting(PausedSetting) is null && config.Factory.StartPaused)
        {
            _store.SetSetting(PausedSetting, "true");
        }

        foreach (var project in _projects.Values)
        {
            project.Health.LanePaused = _store.GetSetting(LaneKey(project.Name)) == "true";
            project.Health.ConsecutiveFailures = int.TryParse(_store.GetSetting(FailureKey(project.Name)), CultureInfo.InvariantCulture, out var f) ? f : 0;
        }
    }

    public DateTimeOffset StartedAt { get; }

    public DateTimeOffset? LastTickAt { get; private set; }

    public DateTimeOffset? LastPollAt => _lastPoll == DateTimeOffset.MinValue ? null : _lastPoll;

    public long TickCount { get; private set; }

    public bool Paused => _store.GetSetting(PausedSetting) == "true";

    public FactoryConfig Config => _config;

    public IReadOnlyCollection<ProjectContext> Projects => _projects.Values;

    public string RunnerKind => _runner.Kind;

    public DateTimeOffset NextPollAt =>
        (_lastPoll == DateTimeOffset.MinValue ? _time.GetUtcNow() : _lastPoll).AddSeconds(_config.Factory.PollIntervalSeconds);

    public void Pause()
    {
        _store.SetSetting(PausedSetting, "true");
        _bus.Publish("factory", "Dispatching paused. Running runs continue.", level: "warn");
    }

    public void Resume()
    {
        _store.SetSetting(PausedSetting, null);
        _bus.Publish("factory", "Dispatching resumed.");
        Wake(forcePoll: true);
    }

    public bool ResumeLane(string project)
    {
        if (!_projects.TryGetValue(project, out var context))
        {
            return false;
        }

        context.Health.LanePaused = false;
        context.Health.ConsecutiveFailures = 0;
        _store.SetSetting(LaneKey(project), null);
        _store.SetSetting(FailureKey(project), null);
        _bus.Publish("lane", $"Lane of project {project} resumed.");
        Wake(forcePoll: true);
        return true;
    }

    /// <summary>Wakes the loop. With <paramref name="forcePoll"/> the trackers are polled now.</summary>
    public void Wake(bool forcePoll = false)
    {
        if (forcePoll)
        {
            _forcePoll = true;
        }

        if (_wake.CurrentCount == 0)
        {
            try
            {
                _wake.Release();
            }
            catch (SemaphoreFullException)
            {
            }
        }
    }

    public async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        _bus.Publish("factory", $"SpecSmelter started with {_projects.Count} project(s), runner '{_runner.Kind}'.");
        var resumed = _store.OpenRuns();
        if (resumed.Count > 0)
        {
            _bus.Publish("factory", $"Resuming {resumed.Count} open run(s) from the run records.");
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Factory tick failed");
                _bus.Publish("factory", "Tick failed: " + ex.Message, level: "error");
            }

            try
            {
                await _wake.WaitAsync(WatchInterval, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _bus.Publish("factory", "SpecSmelter stopped.");
    }

    /// <summary>One round: advance every open run, then poll the trackers when it is time.</summary>
    public async Task TickAsync(CancellationToken cancellationToken)
    {
        await _tickLock.WaitAsync(cancellationToken);
        try
        {
            TickCount++;
            var now = _time.GetUtcNow();
            LastTickAt = now;
            var pollDue = _forcePoll || now - _lastPoll >= TimeSpan.FromSeconds(_config.Factory.PollIntervalSeconds);

            foreach (var run in _store.OpenRuns())
            {
                cancellationToken.ThrowIfCancellationRequested();
                await AdvanceSafeAsync(run, pollDue, cancellationToken);
            }

            if (pollDue)
            {
                _forcePoll = false;
                _lastPoll = now;
                await PollAsync(cancellationToken);
            }
        }
        finally
        {
            _tickLock.Release();
        }
    }

    public async Task<bool> CancelRunAsync(string runId, string reason, CancellationToken cancellationToken)
    {
        await _tickLock.WaitAsync(cancellationToken);
        try
        {
            var run = _store.Get(runId);
            if (run is null || run.State.IsTerminal())
            {
                return false;
            }

            var context = _projects.GetValueOrDefault(run.Project);
            await MoveAsync(run, context, FactoryState.Cancelled, RunPhase.Finished, $"Cancelled: {reason}",
                comment: $"Run cancelled from SpecSmelter: {reason}. An agent thread that is still working keeps running until you stop it in T3 Code.",
                cancellationToken: cancellationToken);
            return true;
        }
        finally
        {
            _tickLock.Release();
        }
    }

    // ------------------------------------------------------------------ polling and dispatch

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        var paused = Paused;
        var slots = _config.Factory.MaxParallelRuns - _store.OpenRuns().Count(r => r.State.UsesSlot());

        foreach (var context in _projects.Values.Where(p => p.Options.Enabled))
        {
            context.Health.Waiting.Clear();
            IReadOnlyList<WorkItem> ready;
            try
            {
                ready = await context.Tracker.FindReadyAsync(cancellationToken);
                context.Health.LastPollAt = _time.GetUtcNow();
                context.Health.LastError = null;
                context.Health.ReadyCount = ready.Count;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                context.Health.LastError = ex.Message;
                _bus.Publish("poll", $"{context.Name}: polling failed: {ex.Message}", level: "error");
                continue;
            }

            if (paused || context.Health.LanePaused)
            {
                if (ready.Count > 0)
                {
                    context.Health.Waiting.Add(paused ? "factory paused" : "lane paused by the circuit breaker");
                }

                continue;
            }

            foreach (var light in ready)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var existing = _store.OpenRunFor(context.Name, light.Id);
                if (existing is not null)
                {
                    if (!existing.State.WaitsForHuman())
                    {
                        continue;
                    }

                    // A person set the ready signal again: the old run ends, a fresh one starts.
                    await MoveAsync(existing, context, FactoryState.Cancelled, RunPhase.Finished,
                        "Superseded: the ready signal was set again.", writeTracker: false, cancellationToken: cancellationToken);
                }

                if (slots <= 0)
                {
                    context.Health.Waiting.Add($"{light.Id}: waiting for a free run slot");
                    continue;
                }

                if (await TryDispatchAsync(context, light, cancellationToken))
                {
                    slots--;
                }
            }
        }
    }

    private async Task<bool> TryDispatchAsync(ProjectContext context, WorkItem light, CancellationToken cancellationToken)
    {
        WorkItem item;
        try
        {
            item = await context.Tracker.GetAsync(light.Id, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Health.Waiting.Add($"{light.Id}: cannot read the ticket: {ex.Message}");
            return false;
        }

        // Tickets of the same spec run one after the other.
        if (item.Parent is not null && _store.OpenRuns().Any(r => r.Project == context.Name && r.ParentId == item.Parent.Id && r.State.UsesSlot()))
        {
            context.Health.Waiting.Add($"{item.Id}: another ticket of spec {item.Parent.Id} is running");
            return false;
        }

        var intake = IntakeCheck.Evaluate(item, context.Options, _config.Signals);
        if (IntakeCheck.OnlyWaitingForPredecessors(intake))
        {
            context.Health.Waiting.Add($"{item.Id}: {intake.Problems[0]}");
            return false;
        }

        if (_config.Factory.ShadowMode)
        {
            if (_shadowSeen.Add($"{context.Name}:{item.Id}"))
            {
                var verdict = intake.Ok ? "would claim it" : "would set needs-info: " + string.Join(" ", intake.Problems);
                _bus.Publish("shadow", $"{context.Name} {item.Id} \"{item.Title}\": {verdict}");
            }

            context.Health.Waiting.Add($"{item.Id}: shadow mode");
            return false;
        }

        var run = new RunRecord
        {
            RunId = NewRunId(),
            Project = context.Name,
            WorkItemId = item.Id,
            WorkItemTitle = item.Title,
            WorkItemUrl = item.Url,
            ParentId = item.Parent?.Id,
            State = FactoryState.Ready,
            Phase = RunPhase.Intake,
            CreatedAt = _time.GetUtcNow(),
        };
        _store.Save(run);
        _store.AddEvent(run.RunId, "intake", $"Found ready ticket {item.Id}: {item.Title}");
        _bus.Publish("intake", $"{context.Name} {item.Id} \"{item.Title}\" is ready.", run.RunId);

        if (!intake.Ok)
        {
            await MoveAsync(run, context, FactoryState.NeedsInfo, RunPhase.Finished, "Intake check failed: " + string.Join(" ", intake.Problems),
                comment: NeedsText("The ticket is not ready for the factory yet:", intake.Problems, context) +
                         $"\n\nFix it and set `{_config.Signals.Ready}` again.",
                cancellationToken: cancellationToken);
            return false;
        }

        await MoveAsync(run, context, FactoryState.Claimed, RunPhase.Preparing, $"Claimed by run {run.RunId}.",
            comment: $"Claimed by run `{run.RunId}`. SpecSmelter now prepares the workspace and starts the agent.",
            cancellationToken: cancellationToken);
        await StartImplementationAsync(run, context, item, cancellationToken);
        return true;
    }

    // ------------------------------------------------------------------ advancing runs

    private async Task AdvanceSafeAsync(RunRecord run, bool pollDue, CancellationToken cancellationToken)
    {
        if (!_projects.TryGetValue(run.Project, out var context))
        {
            if (run.LastError is null)
            {
                run.LastError = $"Project '{run.Project}' is not in the configuration any more.";
                _store.Save(run);
            }

            return;
        }

        try
        {
            await AdvanceAsync(run, context, pollDue, cancellationToken);
            if (run.LastError is not null && !run.State.WaitsForHuman())
            {
                run.LastError = null;
                _store.Save(run);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Advancing run {RunId} failed", run.RunId);
            run.LastError = ex.Message;
            _store.Save(run);
            _store.AddEvent(run.RunId, "error", ex.Message);
            _bus.Publish("error", $"{run.RunId}: {ex.Message}", run.RunId, "error");
        }
    }

    private async Task AdvanceAsync(RunRecord run, ProjectContext context, bool pollDue, CancellationToken cancellationToken)
    {
        if (run.State is FactoryState.Running or FactoryState.Review && run.StartedAt is { } started
            && _time.GetUtcNow() - started > TimeSpan.FromMinutes(_config.Factory.RunTimeoutMinutes))
        {
            await ToNeedsHumanAsync(run, context, $"The run exceeded the timeout of {_config.Factory.RunTimeoutMinutes} minutes.", RunPhase.Finished, cancellationToken);
            return;
        }

        switch (run.State)
        {
            case FactoryState.Ready:
                // A crash between record and claim; the next poll sees the ticket again.
                await MoveAsync(run, context, FactoryState.Cancelled, RunPhase.Finished, "Interrupted before the claim.", writeTracker: false, cancellationToken: cancellationToken);
                break;
            case FactoryState.Claimed:
                await StartImplementationAsync(run, context, null, cancellationToken);
                break;
            case FactoryState.Running when run.ThreadId is null:
                await StartImplementationAsync(run, context, null, cancellationToken);
                break;
            case FactoryState.Running:
                await WatchImplementationAsync(run, context, cancellationToken);
                break;
            case FactoryState.Review when run.PullRequestNumber is null || run.Phase == RunPhase.OpeningPullRequest:
                await HandOverAsync(run, context, cancellationToken);
                break;
            case FactoryState.Review when run.ReviewThreadId is null:
                await StartReviewAsync(run, context, cancellationToken);
                break;
            case FactoryState.Review:
                await WatchReviewAsync(run, context, cancellationToken);
                break;
            case FactoryState.Published when pollDue:
                await CheckMergeAsync(run, context, cancellationToken);
                break;
            case FactoryState.NeedsHuman when run.Phase == RunPhase.AwaitingAnswer:
                await CheckForAnswerAsync(run, context, pollDue, cancellationToken);
                break;
            default:
                break;
        }
    }

    private async Task StartImplementationAsync(RunRecord run, ProjectContext context, WorkItem? item, CancellationToken cancellationToken)
    {
        try
        {
            item ??= await context.Tracker.GetAsync(run.WorkItemId, cancellationToken);
            var repo = context.Options.Repository;
            await _git.FetchAsync(repo.LocalPath, repo.Remote, cancellationToken);
            await _git.EnsureLocalExcludeAsync(repo.LocalPath, ".specsmelter/", cancellationToken);
            await _runner.PrepareAsync(repo.LocalPath, cancellationToken);

            var harnessRef = context.Agents.Implement;
            var harness = _config.ResolveHarness(harnessRef.Harness);
            run.Branch ??= BranchName(run, item);
            var brief = Briefs.Implement(run, item, context.Options, _config.Factory);
            var runDirectory = _paths.RunDirectory(run.RunId);
            Directory.CreateDirectory(runDirectory);
            await File.WriteAllTextAsync(Path.Combine(runDirectory, "brief.md"), brief, cancellationToken);

            var handle = await _runner.StartAsync(
                new RunnerStartRequest
                {
                    RunId = run.RunId,
                    Role = AgentRole.Implement,
                    Title = $"{context.Name} {item.CommitReference} {item.Title}",
                    Prompt = brief,
                    RepositoryPath = repo.LocalPath,
                    StartPoint = context.BaseRef,
                    Branch = run.Branch,
                    WorktreePath = Path.Combine(_paths.WorktreeDirectory, run.RunId, "impl"),
                    HarnessName = harnessRef.Harness,
                    Harness = harness,
                    Model = harnessRef.Model,
                    LogDirectory = runDirectory,
                },
                cancellationToken);

            run.Runner = handle.Kind;
            run.ThreadId = handle.Id;
            run.ThreadLink = handle.Link;
            run.WorktreePath = handle.WorktreePath;
            run.Harness = harnessRef.Harness;
            run.Model = harnessRef.Model ?? harness.DefaultModel;
            run.StartedAt ??= _time.GetUtcNow();
            run.AwaitingTurnSince = _time.GetUtcNow();

            if (run.State == FactoryState.Claimed)
            {
                await MoveAsync(run, context, FactoryState.Running, RunPhase.Implementing,
                    $"Agent started ({run.Harness}{ModelSuffix(run.Model)}) on branch {run.Branch}.",
                    comment: $"Agent run started with {run.Harness}{ModelSuffix(run.Model)} on branch `{run.Branch}` ({DescribeRunner()}).",
                    cancellationToken: cancellationToken);
            }
            else
            {
                run.Phase = RunPhase.Implementing;
                _store.Save(run);
                _store.AddEvent(run.RunId, "agent", $"Agent started again on branch {run.Branch}.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Starting run {RunId} failed", run.RunId);
            await ToNeedsHumanAsync(run, context, "Could not start the agent run: " + ex.Message, RunPhase.Finished, cancellationToken);
        }
    }

    private async Task WatchImplementationAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        var handle = ImplementationHandle(run);
        var status = await _runner.GetStatusAsync(handle, cancellationToken);
        await NoteRunnerDetailsAsync(run, status, cancellationToken);

        switch (status.Activity)
        {
            case RunnerActivity.Running:
                run.AwaitingTurnSince = null;
                if (run.Phase is RunPhase.AwaitingAnswer or RunPhase.Preparing)
                {
                    run.Phase = RunPhase.Implementing;
                }

                _store.Save(run);
                return;
            case RunnerActivity.Unknown:
                run.LastError = "Runner status unknown: " + status.Error;
                _store.Save(run);
                return;
            case RunnerActivity.WaitingForInput:
                await ToNeedsHumanAsync(run, context, "The agent asks: " + (status.LastMessage ?? "(see the thread)"), RunPhase.AwaitingAnswer, cancellationToken);
                return;
            case RunnerActivity.Failed:
                if (WithinTurnGrace(run))
                {
                    return;
                }

                await ToNeedsHumanAsync(run, context, "The agent run failed: " + (status.Error ?? status.LastMessage ?? "unknown error"), RunPhase.Finished, cancellationToken);
                return;
            case RunnerActivity.Finished:
                break;
            default:
                return;
        }

        var worktree = run.WorktreePath;
        if (worktree is null)
        {
            if (WithinTurnGrace(run))
            {
                return;
            }

            await ToNeedsHumanAsync(run, context, "The agent finished, but the worktree path is unknown.", RunPhase.Finished, cancellationToken);
            return;
        }

        var result = ResultFiles.ReadAgentResult(worktree);
        if (result is null)
        {
            if (WithinTurnGrace(run))
            {
                return;
            }

            await ToNeedsHumanAsync(run, context,
                $"The agent stopped without writing `{AgentResult.RelativePath}`. Its last message: {Shorten(status.LastMessage) ?? "(none)"}",
                RunPhase.AwaitingAnswer, cancellationToken);
            return;
        }

        run.AwaitingTurnSince = null;
        if (result.IsBlocked || !result.IsDone)
        {
            var questions = result.Questions.Count > 0 ? " Questions: " + string.Join(" ", result.Questions.Select((q, i) => $"({i + 1}) {q}")) : "";
            await ToNeedsHumanAsync(run, context, $"The agent is blocked: {result.BlockedReason ?? result.Summary}{questions}", RunPhase.AwaitingAnswer, cancellationToken);
            return;
        }

        run.Summary = result.Summary;
        await RunGatesAsync(run, context, worktree, handle, cancellationToken);
    }

    private async Task RunGatesAsync(RunRecord run, ProjectContext context, string worktree, RunnerHandle handle, CancellationToken cancellationToken)
    {
        run.Phase = RunPhase.Gating;
        _store.Save(run);
        _bus.Publish("gate", $"{run.RunId}: checking the worktree and running the script gate.", run.RunId);

        // Diff scope first: committed work, nothing left over, no protected paths.
        var problems = new List<string>();
        var uncommitted = await _git.UncommittedFilesAsync(worktree, cancellationToken);
        if (uncommitted.Count > 0)
        {
            problems.Add("Uncommitted changes: " + string.Join(", ", uncommitted.Take(20)));
        }

        var ahead = await _git.CommitsAheadAsync(worktree, context.BaseRef, cancellationToken);
        if (ahead == 0)
        {
            problems.Add($"There are no commits on the branch compared to {context.BaseRef}.");
        }

        var changed = await _git.ChangedFilesAsync(worktree, context.BaseRef, cancellationToken);
        var violations = DiffScope.Violations(changed, context.Options.ProtectedPaths);
        if (violations.Count > 0)
        {
            // Agents never change their own gates. A person decides.
            await ToNeedsHumanAsync(run, context,
                "The change touches protected paths: " + string.Join(", ", violations) + ". A person has to decide whether the ticket allows this.",
                RunPhase.Finished, cancellationToken);
            return;
        }

        if (problems.Count > 0)
        {
            await RepairOrEscalateAsync(run, context, handle, Briefs.Scope(problems), "Worktree check failed: " + string.Join(" ", problems), cancellationToken);
            return;
        }

        var results = await _gate.RunAsync(worktree, context.Options, _paths.RunDirectory(run.RunId), run.RepairRound, cancellationToken);
        run.GateSummary = results.Count == 0
            ? "no gates configured"
            : string.Join(", ", results.Select(r => $"{r.Name} {(r.Passed ? "passed" : r.TimedOut ? "timed out" : $"failed ({r.ExitCode})")}"));
        _store.AddEvent(run.RunId, "gate", "Script gate: " + run.GateSummary);

        var failed = results.Where(r => !r.Passed).ToList();
        if (failed.Count > 0)
        {
            await RepairOrEscalateAsync(run, context, handle, Briefs.Repair(failed, run.RepairRound + 1, _config.Factory.RepairRounds), "Script gate failed: " + run.GateSummary, cancellationToken);
            return;
        }

        await MoveAsync(run, context, FactoryState.Review, RunPhase.OpeningPullRequest, "Script gate green: " + run.GateSummary,
            comment: $"Script gate green ({run.GateSummary}). SpecSmelter pushes the branch, opens a draft pull request and starts an independent review.",
            cancellationToken: cancellationToken);
        await HandOverAsync(run, context, cancellationToken);
    }

    private async Task RepairOrEscalateAsync(RunRecord run, ProjectContext context, RunnerHandle handle, string message, string reason, CancellationToken cancellationToken)
    {
        if (run.RepairRound >= _config.Factory.RepairRounds)
        {
            await ToNeedsHumanAsync(run, context, $"{reason}. No repair round left ({_config.Factory.RepairRounds} used).", RunPhase.Finished, cancellationToken);
            return;
        }

        run.RepairRound++;
        ResultFiles.Clear(run.WorktreePath!, AgentResult.RelativePath);
        await _runner.SendAsync(handle, message, cancellationToken);
        run.AwaitingTurnSince = _time.GetUtcNow();
        await MoveAsync(run, context, FactoryState.Running, RunPhase.Repairing, $"{reason}. Repair round {run.RepairRound} of {_config.Factory.RepairRounds}.", cancellationToken: cancellationToken);
    }

    private async Task HandOverAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        run.Phase = RunPhase.OpeningPullRequest;
        _store.Save(run);
        var repo = context.Options.Repository;
        var token = await context.GitHost.GetPushTokenAsync(cancellationToken);
        await _git.PushAsync(repo.LocalPath, context.GitHost.PushUrl, run.Branch!, token, cancellationToken);
        _store.AddEvent(run.RunId, "push", $"Pushed {run.Branch} to {context.GitHost.PushUrl}.");

        var item = await context.Tracker.GetAsync(run.WorkItemId, cancellationToken);
        var pr = await context.GitHost.CreatePullRequestAsync(
            new PullRequestDraft(
                Title: $"{item.Title} ({item.CommitReference})",
                Body: PullRequestBody(run, item, context),
                SourceBranch: run.Branch!,
                TargetBranch: repo.BaseBranch,
                WorkItemId: run.WorkItemId),
            cancellationToken);

        var isNew = run.PullRequestNumber is null;
        run.PullRequestNumber = pr.Number;
        run.PullRequestId = pr.Id;
        run.PullRequestUrl = pr.Url;
        run.Phase = RunPhase.Reviewing;
        run.ReviewThreadId = null;
        _store.Save(run);
        _store.AddEvent(run.RunId, "pull-request", $"Draft pull request {pr.Url}");
        _bus.Publish("pull-request", $"{run.RunId}: draft pull request {pr.Url}", run.RunId);
        if (isNew)
        {
            await SafeCommentAsync(run, context, $"Draft pull request opened: {pr.Url}", cancellationToken);
        }

        await StartReviewAsync(run, context, cancellationToken);
    }

    private async Task StartReviewAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        var item = await context.Tracker.GetAsync(run.WorkItemId, cancellationToken);
        var harnessRef = context.Agents.Review;
        var harness = _config.ResolveHarness(harnessRef.Harness);
        var round = run.ReviewRound + 1;
        var brief = Briefs.Review(run, item, context.Options, _config.Factory, context.BaseRef);
        var runDirectory = _paths.RunDirectory(run.RunId);
        await File.WriteAllTextAsync(Path.Combine(runDirectory, $"review-brief-{round}.md"), brief, cancellationToken);

        var handle = await _runner.StartAsync(
            new RunnerStartRequest
            {
                RunId = run.RunId,
                Role = AgentRole.Review,
                Title = $"Review {context.Name} {item.CommitReference} round {round}",
                Prompt = brief,
                RepositoryPath = context.Options.Repository.LocalPath,
                StartPoint = run.Branch!,
                Branch = string.Create(CultureInfo.InvariantCulture, $"{run.Branch}-review-{round}"),
                WorktreePath = Path.Combine(_paths.WorktreeDirectory, run.RunId, string.Create(CultureInfo.InvariantCulture, $"review-{round}")),
                HarnessName = harnessRef.Harness,
                Harness = harness,
                Model = harnessRef.Model,
                LogDirectory = runDirectory,
            },
            cancellationToken);

        run.ReviewThreadId = handle.Id;
        run.ReviewThreadLink = handle.Link;
        run.ReviewWorktreePath = handle.WorktreePath;
        run.ReviewHarness = harnessRef.Harness;
        run.ReviewModel = harnessRef.Model ?? harness.DefaultModel;
        run.Phase = RunPhase.Reviewing;
        run.AwaitingTurnSince = _time.GetUtcNow();
        _store.Save(run);
        _store.AddEvent(run.RunId, "review", $"Review round {round} started with {run.ReviewHarness}{ModelSuffix(run.ReviewModel)}.");
        _bus.Publish("review", $"{run.RunId}: review round {round} started with {run.ReviewHarness}.", run.RunId);
    }

    private async Task WatchReviewAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        var handle = new RunnerHandle(run.Runner ?? _runner.Kind, run.ReviewThreadId!, run.ReviewWorktreePath, run.ReviewThreadLink);
        var status = await _runner.GetStatusAsync(handle, cancellationToken);
        if (status.WorktreePath is not null && run.ReviewWorktreePath != status.WorktreePath)
        {
            run.ReviewWorktreePath = status.WorktreePath;
        }

        if (status.Link is not null)
        {
            run.ReviewThreadLink = status.Link;
        }

        switch (status.Activity)
        {
            case RunnerActivity.Running:
                run.AwaitingTurnSince = null;
                _store.Save(run);
                return;
            case RunnerActivity.Unknown:
                return;
            case RunnerActivity.WaitingForInput:
                await ToNeedsHumanAsync(run, context, "The review agent asks: " + (status.LastMessage ?? "(see the thread)"), RunPhase.Finished, cancellationToken);
                return;
            case RunnerActivity.Failed:
                if (!WithinTurnGrace(run))
                {
                    await ToNeedsHumanAsync(run, context, "The review run failed: " + (status.Error ?? "unknown error"), RunPhase.Finished, cancellationToken);
                }

                return;
            default:
                break;
        }

        var review = run.ReviewWorktreePath is null ? null : ResultFiles.ReadReviewResult(run.ReviewWorktreePath);
        if (review is null)
        {
            if (!WithinTurnGrace(run))
            {
                await ToNeedsHumanAsync(run, context, $"The review run ended without `{ReviewResult.RelativePath}`.", RunPhase.Finished, cancellationToken);
            }

            return;
        }

        run.ReviewRound++;
        run.AwaitingTurnSince = null;
        var pr = new PullRequestInfo(run.PullRequestId ?? "", run.PullRequestNumber ?? 0, run.PullRequestUrl ?? "", run.Branch!);
        await context.GitHost.CommentOnPullRequestAsync(pr, ReviewComment(run, review), cancellationToken);
        _store.AddEvent(run.RunId, "review", $"Review round {run.ReviewRound}: {review.Verdict}, {review.Findings.Count} finding(s), {review.BlockingFindings.Count} blocking.");

        if (review.Approves)
        {
            await context.GitHost.PublishPullRequestAsync(pr, cancellationToken);
            await MoveAsync(run, context, FactoryState.Published, RunPhase.WaitingForMerge, $"Review approved in round {run.ReviewRound}; pull request published.",
                comment: $"Independent review approved. The pull request is ready for human review: {run.PullRequestUrl}\n\nThe branch policies and the risk tier decide the merge.",
                cancellationToken: cancellationToken);
            return;
        }

        if (run.ReviewRound >= _config.Factory.ReviewRounds)
        {
            await ToNeedsHumanAsync(run, context, $"The review still has blocking findings after {run.ReviewRound} round(s). See {run.PullRequestUrl}.", RunPhase.Finished, cancellationToken);
            return;
        }

        ResultFiles.Clear(run.WorktreePath!, AgentResult.RelativePath);
        run.ReviewThreadId = null;
        await _runner.SendAsync(ImplementationHandle(run), Briefs.Fix(review, run.ReviewRound, _config.Factory.ReviewRounds), cancellationToken);
        run.AwaitingTurnSince = _time.GetUtcNow();
        run.RepairRound = 0;
        await MoveAsync(run, context, FactoryState.Running, RunPhase.Fixing, $"Review found {review.BlockingFindings.Count} blocking finding(s); fix round {run.ReviewRound}.", cancellationToken: cancellationToken);
    }

    private async Task CheckMergeAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        var pr = new PullRequestInfo(run.PullRequestId ?? "", run.PullRequestNumber ?? 0, run.PullRequestUrl ?? "", run.Branch ?? "");
        var status = await context.GitHost.GetPullRequestStatusAsync(pr, cancellationToken);
        if (status == PullRequestStatus.Merged)
        {
            await MoveAsync(run, context, FactoryState.Done, RunPhase.Finished, "Pull request merged.",
                comment: $"Pull request merged: {run.PullRequestUrl}. The factory is done with this ticket.",
                cancellationToken: cancellationToken);
            context.Health.ConsecutiveFailures = 0;
            _store.SetSetting(FailureKey(context.Name), null);
            await CleanupAsync(run, context, cancellationToken);
        }
        else if (status == PullRequestStatus.Closed)
        {
            await ToNeedsHumanAsync(run, context, $"The pull request was closed without a merge: {run.PullRequestUrl}", RunPhase.Finished, cancellationToken);
        }
    }

    private async Task CheckForAnswerAsync(RunRecord run, ProjectContext context, bool pollDue, CancellationToken cancellationToken)
    {
        if (run.ThreadId is null)
        {
            return;
        }

        var handle = ImplementationHandle(run);
        var status = await _runner.GetStatusAsync(handle, cancellationToken);
        if (status.Activity == RunnerActivity.Running)
        {
            // Someone answered in the T3 Code thread directly.
            run.RepairRound = 0;
            await MoveAsync(run, context, FactoryState.Running, RunPhase.Implementing, "The agent works again (answered in the thread).",
                comment: "The agent continues; the question was answered in the agent thread.", cancellationToken: cancellationToken);
            return;
        }

        if (!pollDue || run.WaitingSince is null)
        {
            return;
        }

        var comments = (await context.Tracker.GetCommentsAsync(run.WorkItemId, run.WaitingSince.Value, cancellationToken))
            .Where(c => !c.IsFromFactory)
            .ToList();
        if (comments.Count == 0)
        {
            return;
        }

        if (run.WorktreePath is not null)
        {
            ResultFiles.Clear(run.WorktreePath, AgentResult.RelativePath);
        }

        await _runner.SendAsync(handle, Briefs.Answer(comments), cancellationToken);
        run.AwaitingTurnSince = _time.GetUtcNow();
        run.RepairRound = 0;
        await MoveAsync(run, context, FactoryState.Running, RunPhase.Implementing, $"Forwarded {comments.Count} answer(s) from the ticket to the agent.",
            comment: "Thanks. SpecSmelter forwarded the answer to the agent, which continues now.", cancellationToken: cancellationToken);
    }

    private async Task CleanupAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        if (!_config.Factory.CleanupWorktrees)
        {
            return;
        }

        try
        {
            if (run.ThreadId is not null)
            {
                await _runner.CleanupAsync(ImplementationHandle(run), context.Options.Repository.LocalPath, cancellationToken);
            }

            if (run.ReviewThreadId is not null)
            {
                await _runner.CleanupAsync(new RunnerHandle(run.Runner ?? _runner.Kind, run.ReviewThreadId, run.ReviewWorktreePath, null), context.Options.Repository.LocalPath, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Cleanup of run {RunId} failed", run.RunId);
        }
    }

    // ------------------------------------------------------------------ transitions

    private async Task ToNeedsHumanAsync(RunRecord run, ProjectContext context, string reason, RunPhase phase, CancellationToken cancellationToken)
    {
        if (!StateMachine.CanMove(run.State, FactoryState.NeedsHuman))
        {
            run.LastError = reason;
            _store.Save(run);
            return;
        }

        var wasWorking = run.State is FactoryState.Claimed or FactoryState.Running or FactoryState.Review or FactoryState.Published;
        run.Question = reason;
        run.WaitingSince = _time.GetUtcNow();
        run.AwaitingTurnSince = null;
        var answerHint = phase == RunPhase.AwaitingAnswer
            ? "Answer in the agent thread or as a comment on this ticket; SpecSmelter forwards it to the agent."
            : $"Sharpen the ticket or the spec and set `{_config.Signals.Ready}` again to start a fresh run.";
        await MoveAsync(run, context, FactoryState.NeedsHuman, phase, reason,
            comment: NeedsText("The factory needs a human.", [reason], context) + "\n\n" + answerHint + LinkLine(run),
            cancellationToken: cancellationToken);

        if (wasWorking && phase != RunPhase.AwaitingAnswer)
        {
            context.Health.ConsecutiveFailures++;
            _store.SetSetting(FailureKey(context.Name), context.Health.ConsecutiveFailures.ToString(CultureInfo.InvariantCulture));
            if (context.Health.ConsecutiveFailures >= _config.Factory.FailuresBeforePause && !context.Health.LanePaused)
            {
                context.Health.LanePaused = true;
                _store.SetSetting(LaneKey(context.Name), "true");
                _bus.Publish("lane", $"Circuit breaker: {context.Health.ConsecutiveFailures} failed runs in a row, the lane of {context.Name} is paused. Resume it with 'specsmelter resume --project {context.Name}'.", level: "warn");
            }
        }
    }

    private async Task MoveAsync(
        RunRecord run,
        ProjectContext? context,
        FactoryState to,
        RunPhase phase,
        string message,
        bool writeTracker = true,
        string? comment = null,
        CancellationToken cancellationToken = default)
    {
        var from = run.State;
        StateMachine.EnsureCanMove(from, to);
        run.State = to;
        run.Phase = phase;
        if (to.IsTerminal())
        {
            run.FinishedAt = _time.GetUtcNow();
        }

        if (!to.WaitsForHuman())
        {
            run.Question = null;
        }

        _store.Save(run);
        _store.AddEvent(run.RunId, "transition", message, from, to);
        _bus.Publish("transition", $"{run.Project} {run.WorkItemId}: {from} -> {to}. {message}", run.RunId, to == FactoryState.NeedsHuman || to == FactoryState.NeedsInfo ? "warn" : "info");
        _logger.LogInformation("Run {RunId} {From} -> {To}: {Message}", run.RunId, from, to, message);

        if (context is null)
        {
            return;
        }

        if (writeTracker && from != to)
        {
            try
            {
                await context.Tracker.SetStateAsync(run.WorkItemId, to, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                run.LastError = "Could not update the ticket's signal: " + ex.Message;
                _store.Save(run);
                _bus.Publish("tracker", $"{run.RunId}: {run.LastError}", run.RunId, "error");
            }
        }

        if (writeTracker && from != to && context.Board is { } board)
        {
            // The board only mirrors the labels; a failure is reported and the run goes on.
            try
            {
                await board.SyncAsync(run.WorkItemId, to, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Board {Board}: {Message}", board.Name, ex.Message);
                _bus.Publish("board", $"{run.RunId}: could not move the card on {board.Name}: {ex.Message}", run.RunId, "warn");
            }
        }

        if (comment is not null)
        {
            await SafeCommentAsync(run, context, comment, cancellationToken);
        }
    }

    private async Task SafeCommentAsync(RunRecord run, ProjectContext context, string text, CancellationToken cancellationToken)
    {
        try
        {
            var state = StateMachine.SignalFor(run.State, _config.Signals) ?? run.State.ToString().ToLowerInvariant();
            await context.Tracker.CommentAsync(run.WorkItemId, $"{TrackerText.CommentPrefix} · run `{run.RunId}` · `{state}`\n\n{text}", cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _bus.Publish("tracker", $"{run.RunId}: comment failed: {ex.Message}", run.RunId, "error");
        }
    }

    // ------------------------------------------------------------------ helpers

    private async Task NoteRunnerDetailsAsync(RunRecord run, RunnerStatus status, CancellationToken cancellationToken)
    {
        var changed = false;
        if (status.WorktreePath is not null && run.WorktreePath != status.WorktreePath)
        {
            run.WorktreePath = status.WorktreePath;
            changed = true;
        }

        if (status.Link is not null && run.ThreadLink != status.Link)
        {
            run.ThreadLink = status.Link;
            changed = true;
        }

        // The brief also goes into the worktree, so follow-ups and people can read it there.
        if (run.WorktreePath is not null && run.BriefWrittenTo != run.WorktreePath && Directory.Exists(run.WorktreePath))
        {
            var source = Path.Combine(_paths.RunDirectory(run.RunId), "brief.md");
            if (File.Exists(source))
            {
                var target = Path.Combine(run.WorktreePath, ".specsmelter", "brief.md");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target, overwrite: true);
                run.BriefWrittenTo = run.WorktreePath;
                changed = true;
            }
        }

        if (changed)
        {
            _store.Save(run);
        }

        await Task.CompletedTask;
    }

    private RunnerHandle ImplementationHandle(RunRecord run) =>
        new(run.Runner ?? _runner.Kind, run.ThreadId!, run.WorktreePath, run.ThreadLink);

    private bool WithinTurnGrace(RunRecord run) =>
        run.AwaitingTurnSince is { } since && _time.GetUtcNow() - since < TurnGrace;

    private string NewRunId()
    {
        var now = _time.GetUtcNow();
        return string.Create(CultureInfo.InvariantCulture, $"r{now:yyMMdd-HHmmss}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(2))}");
    }

    private string BranchName(RunRecord run, WorkItem item)
    {
        var slug = SlugRegex().Replace(item.Title.ToLowerInvariant(), "-").Trim('-');
        if (slug.Length > 40)
        {
            slug = slug[..40].TrimEnd('-');
        }

        var suffix = run.RunId[^4..];
        return $"{_config.Factory.BranchPrefix}{item.Id}-{(slug.Length == 0 ? "task" : slug)}-{suffix}";
    }

    private string DescribeRunner() => _runner.Kind == RunnerKinds.T3 ? "a T3 Code thread you can watch and steer" : "a headless agent process";

    private string NeedsText(string headline, IEnumerable<string> problems, ProjectContext context)
    {
        var b = new StringBuilder();
        if (context.Options.Notify.Count > 0)
        {
            b.Append(string.Join(' ', context.Options.Notify.Select(n => n.StartsWith('@') ? n : "@" + n))).Append(' ');
        }

        b.AppendLine(headline);
        b.AppendLine();
        foreach (var problem in problems)
        {
            b.AppendLine($"- {problem}");
        }

        return b.ToString().TrimEnd();
    }

    private static string LinkLine(RunRecord run)
    {
        var parts = new List<string>();
        if (run.ThreadLink is not null)
        {
            parts.Add($"agent thread: {run.ThreadLink}");
        }

        if (run.PullRequestUrl is not null)
        {
            parts.Add($"pull request: {run.PullRequestUrl}");
        }

        if (run.Branch is not null)
        {
            parts.Add($"branch: `{run.Branch}`");
        }

        return parts.Count == 0 ? "" : "\n\n" + string.Join(" · ", parts);
    }

    private string PullRequestBody(RunRecord run, WorkItem item, ProjectContext context)
    {
        var b = new StringBuilder();
        b.AppendLine($"Implements {item.CommitReference}: [{item.Title}]({item.Url})");
        if (item.Parent is not null)
        {
            b.AppendLine($"Spec: [{item.Parent.Title}]({item.Parent.Url})");
        }

        b.AppendLine();
        b.AppendLine("## Summary");
        b.AppendLine();
        b.AppendLine(string.IsNullOrWhiteSpace(run.Summary) ? "(the agent wrote no summary)" : TrackerText.Sanitize(run.Summary));
        b.AppendLine();
        b.AppendLine("## Evidence");
        b.AppendLine();
        b.AppendLine($"- Script gate: {run.GateSummary}");
        b.AppendLine($"- Agent: {run.Harness}{ModelSuffix(run.Model)}; review: {context.Agents.Review.Harness}{ModelSuffix(context.Agents.Review.Model)}");
        b.AppendLine($"- Run: `{run.RunId}`" + (run.ThreadLink is null ? "" : $" ([agent thread]({run.ThreadLink}))"));
        b.AppendLine();
        b.AppendLine("Opened by SpecSmelter. An independent review run comments on this pull request; a person approves the merge.");
        if (context.Options.Repository.Kind == RepositoryKinds.GitHub && context.Options.Tracker.Kind == TrackerKinds.GitHub)
        {
            b.AppendLine();
            b.AppendLine($"Closes #{item.Id}");
        }

        return b.ToString();
    }

    private static string ReviewComment(RunRecord run, ReviewResult review)
    {
        var b = new StringBuilder();
        b.AppendLine($"{TrackerText.CommentPrefix} · independent review, round {run.ReviewRound} ({run.ReviewHarness}{ModelSuffix(run.ReviewModel)})");
        b.AppendLine();
        b.AppendLine($"**Verdict:** {review.Verdict}");
        if (!string.IsNullOrWhiteSpace(review.Summary))
        {
            b.AppendLine();
            b.AppendLine(TrackerText.Sanitize(review.Summary));
        }

        if (review.Findings.Count > 0)
        {
            b.AppendLine();
            b.AppendLine("**Findings:**");
            foreach (var finding in review.Findings)
            {
                b.AppendLine($"- {TrackerText.Sanitize(finding.ToString())}");
            }
        }

        b.AppendLine();
        b.AppendLine("An AI review is decision support, not an approval.");
        return b.ToString();
    }

    private static string ModelSuffix(string? model) => string.IsNullOrWhiteSpace(model) ? "" : $" / {model}";

    private static string? Shorten(string? text) => text is null ? null : text.Length <= 600 ? text : text[..600] + " ...";

    private static string LaneKey(string project) => $"lane-paused:{project}";

    private static string FailureKey(string project) => $"failures:{project}";

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex SlugRegex();
}
