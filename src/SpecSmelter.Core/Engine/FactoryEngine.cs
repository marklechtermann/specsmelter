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
    private const string LastTickSetting = "last-tick";
    private static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TurnGrace = TimeSpan.FromSeconds(90);

    /// <summary>A longer break between two ticks means that the factory was down or the machine slept.</summary>
    private static readonly TimeSpan DowntimeAfter = TimeSpan.FromMinutes(5);

    private readonly FactoryConfig _config;
    private readonly AppPaths _paths;
    private readonly RunStore _store;
    private readonly IRunner _runner;
    private readonly IScriptGate _gate;
    private readonly IGit _git;
    private readonly EventBus _bus;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly IProjectUpdates? _updates;
    private readonly Dictionary<string, ProjectContext> _projects;
    private readonly SemaphoreSlim _tickLock = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly HashSet<string> _shadowSeen = [];
    private readonly HashSet<string> _ignoredComments = [];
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
        IEnumerable<ProjectContext> projects,
        IProjectUpdates? updates = null)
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
        _updates = updates;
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
            project.Health.AutoMergeOff = _store.GetSetting(AutoMergeOffKey(project.Name));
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
        context.Health.AutoMergeOff = null;
        _store.SetSetting(LaneKey(project), null);
        _store.SetSetting(FailureKey(project), null);
        _store.SetSetting(AutoMergeOffKey(project), null);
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
            ExcuseDowntime(now);
            _store.SetSetting(LastTickSetting, now.ToString("O", CultureInfo.InvariantCulture));
            var pollDue = _forcePoll || now - _lastPoll >= TimeSpan.FromSeconds(_config.Factory.PollIntervalSeconds);

            if (pollDue)
            {
                await ReleaseLeftoversAsync(cancellationToken);
                await SendUnsentAsync(cancellationToken);
                foreach (var context in _projects.Values.ToList())
                {
                    await WatchBaseAfterMergeAsync(context, cancellationToken);
                }
            }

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

            _store.SetSetting(LastTickSetting, _time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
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
            var stopped = await StopAgentsAsync(run, cancellationToken);
            await MoveAsync(run, context, FactoryState.Cancelled, RunPhase.Finished, $"Cancelled: {reason}",
                comment: $"Run cancelled from SpecSmelter: {reason}. {stopped}",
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
        foreach (var project in _projects.Values.Where(p => p.Options.Enabled).ToList())
        {
            var context = await RefreshProjectAsync(project, cancellationToken);
            context.Health.Waiting.Clear();
            if (context.Options.SettingsError is { } broken)
            {
                context.Health.LastError = broken;
                continue;
            }

            await PollProjectAsync(context, paused, cancellationToken);
            await UpdateSpecsAsync(context, cancellationToken);
        }
    }

    private async Task PollProjectAsync(ProjectContext context, bool paused, CancellationToken cancellationToken)
    {
        IReadOnlyList<WorkItem> ready;
        try
        {
            ready = await context.Tracker.FindReadyAsync(cancellationToken);
            context.Health.LastPollAt = _time.GetUtcNow();
            context.Health.LastError = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            context.Health.LastError = ex.Message;
            _bus.Publish("poll", $"{context.Name}: polling failed: {ex.Message}", level: "error");
            return;
        }

        var fromSpecs = _store.OpenReleases(context.Name).Where(r => r.IsOpen).Sum(r => r.Tickets.Count(t => t.IsPending));
        context.Health.ReadyCount = ready.Count + fromSpecs;
        if (paused || context.Health.LanePaused)
        {
            if (context.Health.ReadyCount > 0)
            {
                context.Health.Waiting.Add(paused ? "factory paused" : "lane paused by the circuit breaker");
            }

            return;
        }

        if (LimitedUntil(context) is { } until)
        {
            if (context.Health.ReadyCount > 0)
            {
                context.Health.Waiting.Add($"usage limit of {context.Agents.Implement.Harness} reached, next try at {until.ToLocalTime():HH:mm}");
            }

            return;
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
                await StopAgentsAsync(existing, cancellationToken);
                await MoveAsync(existing, context, FactoryState.Cancelled, RunPhase.Finished,
                    "Superseded: the ready signal was set again.", writeTracker: false, cancellationToken: cancellationToken);
            }

            IReadOnlyList<ChildItem> children;
            try
            {
                children = await context.Tracker.GetChildrenAsync(light.Id, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                context.Health.Waiting.Add($"{light.Id}: cannot read the ticket: {ex.Message}");
                continue;
            }

            if (children.Count > 0)
            {
                await ReleaseSpecAsync(context, light, children, cancellationToken);
            }
            else if (FreeSlots() <= 0)
            {
                context.Health.Waiting.Add($"{light.Id}: waiting for a free run slot");
            }
            else
            {
                await TryDispatchAsync(context, light.Id, null, cancellationToken);
            }
        }

        await DispatchFromSpecsAsync(context, cancellationToken);
    }

    private enum DispatchResult
    {
        /// <summary>The ticket could not be read, or shadow mode is on.</summary>
        NotNow,
        WaitsForOthers,
        Rejected,
        Claimed,
    }

    /// <summary>
    /// Tickets of the same spec build on each other: the next one starts from the base branch, so it
    /// waits until the one before is merged. A run that gave up does not block the others.
    /// </summary>
    private RunRecord? SiblingInTheWay(ProjectContext context, string? specId, string? workItemId) =>
        specId is null ? null : _store.OpenRuns().FirstOrDefault(r =>
            r.Project == context.Name && r.ParentId == specId && r.WorkItemId != workItemId
            && (r.State.IsActive() || r.State == FactoryState.Published || r is { State: FactoryState.NeedsHuman, Phase: RunPhase.AwaitingAnswer }));

    /// <param name="release">The release of its spec that covers the ticket, or null when the ticket itself carries the ready signal.</param>
    private async Task<DispatchResult> TryDispatchAsync(ProjectContext context, string id, SpecRelease? release, CancellationToken cancellationToken)
    {
        WorkItem item;
        Approval approval;
        var problems = new List<string>();
        try
        {
            // First the text, then its history: an edit in between is noticed.
            item = await context.Tracker.GetAsync(id, cancellationToken);
            if (SiblingInTheWay(context, item.Parent?.Id, item.Id) is { } sibling)
            {
                context.Health.Waiting.Add($"{item.Id}: waits until ticket {sibling.WorkItemId} of the same spec {item.Parent!.Id} is merged");
                return DispatchResult.WaitsForOthers;
            }

            if (release is not null && (await context.Tracker.GetChildrenAsync(id, cancellationToken)).Count > 0)
            {
                problems.Add($"The ticket has sub-items itself. Set `{_config.Signals.Ready}` on it to release them.");
            }

            // A ticket without a spec is its own spec.
            approval = await ReadApprovalAsync(context, item.Parent?.Id ?? item.Id, item.Parent?.Tags ?? item.Tags, cancellationToken);
            var released = new Release(_config.Signals.Ready, release is null ? item.ReadySetAt : release.ReleasedAt);
            problems.AddRange(await UnreadChangesAsync(context, "The ticket", id, item.Parent is null ? approval.Release ?? released : released, cancellationToken));
            if (item.Parent is { } parent && released.At is not null)
            {
                problems.AddRange(await UnreadChangesAsync(context, $"The spec {parent.Id}", parent.Id, approval.Release ?? released, cancellationToken));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            context.Health.Waiting.Add($"{id}: cannot read the ticket: {ex.Message}");
            return DispatchResult.NotNow;
        }

        var intake = IntakeCheck.Evaluate(item, context.Options, _config.Signals, release);
        intake = intake with { Problems = [.. intake.Problems, .. problems], Approval = approval.Problem };
        if (await WaitsAsync(context, item.Parent?.Id ?? item.Id, item.Id, intake, cancellationToken))
        {
            return DispatchResult.WaitsForOthers;
        }

        if (_config.Factory.ShadowMode)
        {
            ReportShadow(context, item, intake.Ok ? "would claim it" : "would set needs-info: " + string.Join(" ", intake.Problems));
            return DispatchResult.NotNow;
        }

        if (!intake.Ok)
        {
            await RejectAsync(context, item, "The ticket is not ready for the factory yet:", intake, cancellationToken);
            return DispatchResult.Rejected;
        }

        var run = NewRun(context, item);
        await MoveAsync(run, context, FactoryState.Claimed, RunPhase.Preparing, $"Claimed by run {run.RunId}.",
            comment: $"Claimed by run `{run.RunId}`{(release is null ? "" : $", released with the spec {release.SpecId}")}. SpecSmelter now prepares the workspace and starts the agent.",
            cancellationToken: cancellationToken);
        await StartImplementationAsync(run, context, item, cancellationToken);
        return DispatchResult.Claimed;
    }

    private void ReportShadow(ProjectContext context, WorkItem item, string verdict)
    {
        if (_shadowSeen.Add($"{context.Name}:{item.Id}"))
        {
            _bus.Publish("shadow", $"{context.Name} {item.Id} \"{item.Title}\": {verdict}");
        }

        context.Health.Waiting.Add($"{item.Id}: shadow mode");
    }

    private RunRecord NewRun(ProjectContext context, WorkItem item)
    {
        var run = new RunRecord
        {
            RunId = NewRunId(),
            Project = context.Name,
            WorkItemId = item.Id,
            WorkItemTitle = item.Title,
            WorkItemUrl = item.Url,
            ParentId = item.Parent?.Id,
            Ticket = item,
            State = FactoryState.Ready,
            Phase = RunPhase.Intake,
            CreatedAt = _time.GetUtcNow(),
        };
        _store.Save(run);
        _store.AddEvent(run.RunId, "intake", $"Found {item.Id}: {item.Title}");
        _bus.Publish("intake", $"{context.Name} {item.Id} \"{item.Title}\" is ready.", run.RunId);
        return run;
    }

    /// <summary>Hands a ticket or a spec back to people. The run record keeps the reason and shows it on the dashboard.</summary>
    private Task RejectAsync(ProjectContext context, WorkItem item, string headline, IntakeResult intake, CancellationToken cancellationToken) =>
        MoveAsync(NewRun(context, item), context, FactoryState.NeedsInfo, RunPhase.Finished, "Intake check failed: " + string.Join(" ", intake.Problems),
            comment: NeedsText(headline, intake.Problems, context) + $"\n\nFix it and set `{_config.Signals.Ready}` again.",
            cancellationToken: cancellationToken);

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

        if (context.Options.SettingsError is not null)
        {
            // Without the settings there are no gates, and nobody knows whose word counts.
            if (run.LastError is null)
            {
                run.LastError = "The run waits: the settings of the project cannot be read.";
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
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Advancing run {RunId} failed", run.RunId);
            var repeated = run.LastError == ex.Message;
            run.LastError = ex.Message;
            _store.Save(run);
            if (repeated)
            {
                return;
            }

            _store.AddEvent(run.RunId, "error", ex.Message);
            _bus.Publish("error", $"{run.RunId}: {ex.Message}", run.RunId, "error");
        }
    }

    private async Task AdvanceAsync(RunRecord run, ProjectContext context, bool pollDue, CancellationToken cancellationToken)
    {
        if (run.RetryAt is { } retryAt)
        {
            if (_time.GetUtcNow() >= retryAt)
            {
                await ResumeAfterLimitAsync(run, context, cancellationToken);
            }

            return;
        }

        if (run.State is FactoryState.Running or FactoryState.Review && (run.WorkingSince ?? run.StartedAt) is { } since
            && _time.GetUtcNow() - since > TimeSpan.FromMinutes(_config.Factory.RunTimeoutMinutes))
        {
            var stopped = await StopAgentsAsync(run, cancellationToken);
            await ToNeedsHumanAsync(run, context, $"The run exceeded the timeout of {_config.Factory.RunTimeoutMinutes} minutes. {stopped}", RunPhase.Finished, cancellationToken);
            return;
        }

        if (pollDue && run.PullRequestNumber is not null && run.State != FactoryState.Published
            && (run.PublishedAt is not null || run.State == FactoryState.NeedsHuman)
            && await FinishedByPeopleAsync(run, context, cancellationToken))
        {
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
            case FactoryState.Review when run.Verdict is not null:
                await ApplyVerdictAsync(run, context, run.Verdict, cancellationToken);
                break;
            case FactoryState.Review when run.ReviewThreadId is null:
                await StartReviewAsync(run, context, cancellationToken);
                break;
            case FactoryState.Review:
                await WatchReviewAsync(run, context, cancellationToken);
                break;
            case FactoryState.Published when pollDue:
                await CheckPullRequestAsync(run, context, cancellationToken);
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
            // The agent gets the text that passed the intake check, not a later edit.
            item ??= run.Ticket ?? await context.Tracker.GetAsync(run.WorkItemId, cancellationToken);
            var repo = context.Options.Repository;
            await FetchAsync(context, cancellationToken);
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
            run.AgentProcess = handle.Process;
            run.Harness = harnessRef.Harness;
            run.Model = harnessRef.Model ?? harness.DefaultModel;
            run.StartedAt ??= _time.GetUtcNow();
            run.WorkingSince = _time.GetUtcNow();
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
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Starting run {RunId} failed", run.RunId);
            await ToNeedsHumanAsync(run, context, "Could not start the agent run: " + ex.Message, RunPhase.Finished, cancellationToken);
        }
    }

    private async Task WatchImplementationAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        var handle = ImplementationHandle(run);
        var status = await _runner.GetStatusAsync(handle, cancellationToken);
        NoteRunnerDetails(run, status);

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
            case RunnerActivity.Lost:
                await RestartLostTurnAsync(run, context, status, cancellationToken);
                return;
            case RunnerActivity.Failed:
                if (WithinTurnGrace(run) || await WaitForLimitAsync(run, context, status, cancellationToken))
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
            if (WithinTurnGrace(run) || await WaitForLimitAsync(run, context, status, cancellationToken))
            {
                return;
            }

            await ToNeedsHumanAsync(run, context,
                $"The agent stopped without writing `{AgentResult.RelativePath}`. Its last message: {Shorten(status.LastMessage) ?? "(none)"}",
                RunPhase.AwaitingAnswer, cancellationToken);
            return;
        }

        NoteTurnEnded(run);
        await PostDiscoveriesAsync(run, context, result.Discoveries, cancellationToken);
        if (result.IsBlocked || !result.IsDone)
        {
            var questions = result.Questions.Count > 0 ? " Questions: " + string.Join(" ", result.Questions.Select((q, i) => $"({i + 1}) {q}")) : "";
            await ToNeedsHumanAsync(run, context, $"The agent is blocked: {result.BlockedReason ?? result.Summary}{questions}", RunPhase.AwaitingAnswer, cancellationToken);
            return;
        }

        run.Summary = result.Summary;
        if (result.Criteria.Count > 0)
        {
            run.Proofs = result.Criteria.Where(c => !string.IsNullOrWhiteSpace(c.Criterion)).Take(50).ToList();
        }

        await RunGatesAsync(run, context, worktree, cancellationToken);
    }

    private async Task RunGatesAsync(RunRecord run, ProjectContext context, string worktree, CancellationToken cancellationToken)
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

        if (run.PushedCommit is { } pushed && !await _git.ContainsCommitAsync(worktree, pushed, cancellationToken))
        {
            problems.Add($"The branch does not contain the pushed commit {pushed} any more. Do not rewrite pushed commits: bring it back (see `git reflog`) and commit on top of it.");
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
            await RepairOrEscalateAsync(run, context, Briefs.Scope(problems), "Worktree check failed: " + string.Join(" ", problems), cancellationToken);
            return;
        }

        var failed = await RunScriptGateAsync(run, context, worktree, cancellationToken);
        if (failed.Count > 0)
        {
            await RepairOrEscalateAsync(run, context, Briefs.Repair(failed, run.RepairRound + 1, _config.Factory.RepairRounds), "Script gate failed: " + run.GateSummary, cancellationToken);
            return;
        }

        await MoveAsync(run, context, FactoryState.Review, RunPhase.OpeningPullRequest, "Script gate green: " + run.GateSummary,
            comment: $"Script gate green ({run.GateSummary}). SpecSmelter pushes the branch, opens a draft pull request and starts an independent review.",
            cancellationToken: cancellationToken);
        await HandOverAsync(run, context, cancellationToken);
    }

    /// <summary>Runs the project's commands on the current commit. Returns the failed ones; when none failed, the commit counts as tested.</summary>
    private async Task<IReadOnlyList<GateResult>> RunScriptGateAsync(RunRecord run, ProjectContext context, string worktree, CancellationToken cancellationToken)
    {
        var commit = await _git.CommitAsync(worktree, "HEAD", cancellationToken);
        var results = await _gate.RunAsync(worktree, context.Options, _paths.RunDirectory(run.RunId), run.RepairRound, cancellationToken);
        run.GateSummary = results.Count == 0
            ? "no gates configured"
            : string.Join(", ", results.Select(r => $"{r.Name} {(r.Passed ? "passed" : r.TimedOut ? "timed out" : $"failed ({r.ExitCode})")}"));
        _store.AddEvent(run.RunId, "gate", "Script gate: " + run.GateSummary);
        var failed = results.Where(r => !r.Passed).ToList();
        run.GatedCommit = failed.Count == 0 ? commit : null;
        _store.Save(run);
        return failed;
    }

    private async Task RepairOrEscalateAsync(RunRecord run, ProjectContext context, string message, string reason, CancellationToken cancellationToken)
    {
        if (run.RepairRound >= _config.Factory.RepairRounds)
        {
            await ToNeedsHumanAsync(run, context, $"{reason}. No repair round left ({_config.Factory.RepairRounds} used).", RunPhase.Finished, cancellationToken);
            return;
        }

        run.RepairRound++;
        await SendToImplementerAsync(run, context, message, cancellationToken);
        await MoveAsync(run, context, FactoryState.Running, RunPhase.Repairing, $"{reason}. Repair round {run.RepairRound} of {_config.Factory.RepairRounds}.", cancellationToken: cancellationToken);
    }

    private async Task HandOverAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        run.Phase = RunPhase.OpeningPullRequest;
        _store.Save(run);
        var repo = context.Options.Repository;
        await PushAsync(run, context, cancellationToken);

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
        run.FeedbackSince ??= _time.GetUtcNow();
        run.Phase = RunPhase.Reviewing;
        run.ReviewThreadId = null;
        _store.Save(run);
        if (isNew)
        {
            _store.AddEvent(run.RunId, "pull-request", $"Draft pull request {pr.Url}");
            _bus.Publish("pull-request", $"{run.RunId}: draft pull request {pr.Url}", run.RunId);
            await SafeCommentAsync(run, context, $"Draft pull request opened: {pr.Url}", cancellationToken);
        }

        await StartReviewAsync(run, context, cancellationToken);
    }

    private async Task StartReviewAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        var item = await context.Tracker.GetAsync(run.WorkItemId, cancellationToken);
        var harnessRef = context.Agents.Review;
        var harness = _config.ResolveHarness(harnessRef.Harness);
        var number = Math.Max(run.ReviewsStarted, run.ReviewRound) + 1;

        // The review judges against the text that passed the intake check, not against a later edit.
        var brief = Briefs.Review(run, run.Ticket ?? item, context.Options, _config.Factory, context.BaseRef);
        var runDirectory = _paths.RunDirectory(run.RunId);
        await File.WriteAllTextAsync(Path.Combine(runDirectory, $"review-brief-{number}.md"), brief, cancellationToken);

        var handle = await _runner.StartAsync(
            new RunnerStartRequest
            {
                RunId = run.RunId,
                Role = AgentRole.Review,
                Title = $"Review {context.Name} {item.CommitReference} round {number}",
                Prompt = brief,
                RepositoryPath = context.Options.Repository.LocalPath,
                StartPoint = run.Branch!,
                Branch = string.Create(CultureInfo.InvariantCulture, $"{run.Branch}-review-{number}"),
                WorktreePath = Path.Combine(_paths.WorktreeDirectory, run.RunId, string.Create(CultureInfo.InvariantCulture, $"review-{number}")),
                HarnessName = harnessRef.Harness,
                Harness = harness,
                Model = harnessRef.Model,
                LogDirectory = runDirectory,
            },
            cancellationToken);

        run.ReviewThreadId = handle.Id;
        run.ReviewThreadLink = handle.Link;
        run.ReviewWorktreePath = handle.WorktreePath;
        run.ReviewProcess = handle.Process;
        run.ReviewsStarted = number;
        run.ReviewCommit = run.GatedCommit;
        run.ReviewHarness = harnessRef.Harness;
        run.ReviewModel = harnessRef.Model ?? harness.DefaultModel;
        run.Phase = RunPhase.Reviewing;
        run.AwaitingTurnSince = _time.GetUtcNow();
        _store.Save(run);
        _store.AddEvent(run.RunId, "review", $"Review {number} started with {run.ReviewHarness}{ModelSuffix(run.ReviewModel)}.");
        _bus.Publish("review", $"{run.RunId}: review {number} started with {run.ReviewHarness}.", run.RunId);
    }

    private async Task WatchReviewAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        var handle = ReviewHandle(run);
        var status = await _runner.GetStatusAsync(handle, cancellationToken);
        if (status.WorktreePath is not null && run.ReviewWorktreePath != status.WorktreePath)
        {
            run.ReviewWorktreePath = status.WorktreePath;
        }

        if (status.Link is not null)
        {
            run.ReviewThreadLink = status.Link;
        }

        CountUsage(run, status);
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
            case RunnerActivity.Lost:
                await RestartLostTurnAsync(run, context, status, cancellationToken);
                return;
            case RunnerActivity.Failed:
                if (!WithinTurnGrace(run) && !await WaitForLimitAsync(run, context, status, cancellationToken))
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
            if (!WithinTurnGrace(run) && !await WaitForLimitAsync(run, context, status, cancellationToken))
            {
                await ToNeedsHumanAsync(run, context, $"The review run ended without `{ReviewResult.RelativePath}`.", RunPhase.Finished, cancellationToken);
            }

            return;
        }

        run.ReviewRound++;
        NoteTurnEnded(run);
        run.Reviews.Add(new ReviewNote(run.ReviewsStarted, run.ReviewCommit, review.Verdict, Shorten(review.Summary) ?? "", review.Findings.Select(f => f.ToString()).ToList(), review.NeedsPerson));
        run.Verdict = review;
        run.VerdictPosted = false;
        _store.Save(run);
        _store.AddEvent(run.RunId, "review", $"Review {run.ReviewsStarted}: {review.Verdict}, {review.Findings.Count} finding(s), {review.BlockingFindings.Count} blocking.");
        await ApplyVerdictAsync(run, context, review, cancellationToken);
    }

    /// <summary>
    /// Acts on a verdict that is already in the run record. When the host fails in between, the next
    /// tick goes on here; the review itself is never paid for or counted twice.
    /// </summary>
    private async Task ApplyVerdictAsync(RunRecord run, ProjectContext context, ReviewResult review, CancellationToken cancellationToken)
    {
        var pr = PullRequestOf(run);
        if (!run.VerdictPosted)
        {
            await context.GitHost.CommentOnPullRequestAsync(pr, ReviewComment(run, review), cancellationToken);
            run.VerdictPosted = true;
            _store.Save(run);
        }

        await PostDiscoveriesAsync(run, context, review.Discoveries, cancellationToken);

        // The verdict is about one commit. If the branch moved on during the review, it says nothing about the rest.
        var head = await _git.CommitAsync(run.WorktreePath!, "HEAD", cancellationToken);
        var moved = run.ReviewCommit is not null && head != run.ReviewCommit;

        if (review.Approves && !moved)
        {
            run.ReviewedChangeId = await _git.ChangeIdAsync(run.WorktreePath!, context.BaseRef, cancellationToken);
            await context.GitHost.PublishPullRequestAsync(pr, cancellationToken);
            var again = run.PublishedAt is not null;
            run.PublishedAt ??= _time.GetUtcNow();
            run.ReviewsToPublish ??= run.Reviews.Count;
            await CleanupReviewAsync(run, context, cancellationToken);
            run.Verdict = null;
            await MoveAsync(run, context, FactoryState.Published, RunPhase.WaitingForMerge, $"Review approved in round {run.ReviewRound}; pull request {(again ? "updated" : "published")}.",
                comment: $"Independent review approved. The pull request is {(again ? "updated and " : "")}ready for people: {run.PullRequestUrl}\n\n{WhoMerges(context)}",
                cancellationToken: cancellationToken);
            return;
        }

        if (run.ReviewRound >= _config.Factory.ReviewRounds)
        {
            await CleanupReviewAsync(run, context, cancellationToken);
            run.Verdict = null;
            await ToNeedsHumanAsync(run, context,
                moved
                    ? $"The branch changed during the review, and no review round is left ({run.ReviewRound} used). See {run.PullRequestUrl}."
                    : $"The review still has blocking findings after {run.ReviewRound} round(s). See {run.PullRequestUrl}.",
                RunPhase.Finished, cancellationToken);
            return;
        }

        if (review.Approves)
        {
            // The result file is still there, so the next step runs the gates and a review of the new commit.
            await EndReviewAsync(run, context, cancellationToken);
            await MoveAsync(run, context, FactoryState.Running, RunPhase.Gating, $"The branch moved to {head} during the review of {run.ReviewCommit}; gates and review run again.", cancellationToken: cancellationToken);
            return;
        }

        await SendToImplementerAsync(run, context, Briefs.Fix(review, run.ReviewRound, _config.Factory.ReviewRounds), cancellationToken);
        run.FixRounds++;
        await EndReviewAsync(run, context, cancellationToken);
        await MoveAsync(run, context, FactoryState.Running, RunPhase.Fixing, $"Review found {review.BlockingFindings.Count} blocking finding(s); fix round {run.ReviewRound}.", cancellationToken: cancellationToken);
    }

    /// <summary>Forgets a verdict that led back to the implementer. The next move saves the record.</summary>
    private async Task EndReviewAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        await CleanupReviewAsync(run, context, cancellationToken);
        run.Verdict = null;
        run.ReviewThreadId = null;
        run.RepairRound = 0;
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

        var written = (await context.Tracker.GetCommentsAsync(run.WorkItemId, run.WaitingSince.Value, cancellationToken))
            .Where(c => !c.IsFromFactory)
            .ToList();
        foreach (var ignored in written.Where(c => !context.Trusts(c.Author, c.AuthorHasAccess) && _ignoredComments.Add($"{run.RunId}:{c.Id}")))
        {
            _bus.Publish("answer", $"{run.RunId}: the comment by {ignored.Author} was not forwarded; only people in authorizedUsers answer agents.", run.RunId, "warn");
        }

        var comments = written.Where(c => context.Trusts(c.Author, c.AuthorHasAccess)).ToList();
        if (comments.Count == 0)
        {
            return;
        }

        await SendToImplementerAsync(run, context, Briefs.Answer(comments), cancellationToken);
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

            await CleanupReviewAsync(run, context, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Cleanup of run {RunId} failed", run.RunId);
        }
    }

    /// <summary>A review worktree is of no use after the verdict; the findings are in the run record.</summary>
    private async Task CleanupReviewAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        if (!_config.Factory.CleanupWorktrees || run.ReviewThreadId is null || run.ReviewWorktreePath is null)
        {
            return;
        }

        try
        {
            await _runner.CleanupAsync(ReviewHandle(run), context.Options.Repository.LocalPath, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Removing the review worktree of run {RunId} failed", run.RunId);
        }

        run.ReviewWorktreePath = null;
        _store.Save(run);
    }

    // ------------------------------------------------------------------ transitions

    private async Task ToNeedsHumanAsync(RunRecord run, ProjectContext context, string reason, RunPhase phase, CancellationToken cancellationToken, bool countsAsFailure = true)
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

        if (wasWorking && countsAsFailure && phase != RunPhase.AwaitingAnswer)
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

        if (!to.IsActive())
        {
            run.RetryAt = null;
        }
        else if (!from.IsActive())
        {
            run.WorkingSince = _time.GetUtcNow();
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
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                run.SignalUnsent = true;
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
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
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
        var state = StateMachine.SignalFor(run.State, _config.Signals) ?? run.State.ToString().ToLowerInvariant();
        var comment = $"{TrackerText.CommentPrefix} · run `{run.RunId}` · `{state}`\n\n{text}";
        try
        {
            await context.Tracker.CommentAsync(run.WorkItemId, comment, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (run.UnsentComments.Count < MaxUnsentComments)
            {
                run.UnsentComments.Add(comment);
                _store.Save(run);
            }

            _bus.Publish("tracker", $"{run.RunId}: comment failed, SpecSmelter tries again: {ex.Message}", run.RunId, "error");
        }
    }

    /// <summary>
    /// Writes what the ticket still misses after an outage of the tracker, so that nobody waits for a
    /// signal that never came. The signal of a run that another run replaced is dropped.
    /// </summary>
    private async Task SendUnsentAsync(CancellationToken cancellationToken)
    {
        foreach (var run in _store.UnsentRuns())
        {
            if (!_projects.TryGetValue(run.Project, out var context))
            {
                continue;
            }

            try
            {
                if (run.SignalUnsent)
                {
                    if ((_store.OpenRunFor(run.Project, run.WorkItemId)?.RunId ?? run.RunId) == run.RunId)
                    {
                        await context.Tracker.SetStateAsync(run.WorkItemId, run.State, cancellationToken);
                    }

                    run.SignalUnsent = false;
                    _store.Save(run);
                }

                while (run.UnsentComments.Count > 0)
                {
                    await context.Tracker.CommentAsync(run.WorkItemId, run.UnsentComments[0], cancellationToken);
                    run.UnsentComments.RemoveAt(0);
                    _store.Save(run);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("Ticket {Ticket} of run {RunId} is still not up to date: {Message}", run.WorkItemId, run.RunId, ex.Message);
            }
        }
    }

    // ------------------------------------------------------------------ helpers

    private void NoteRunnerDetails(RunRecord run, RunnerStatus status)
    {
        var changed = CountUsage(run, status);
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
    }

    private RunnerHandle ImplementationHandle(RunRecord run) =>
        new(run.Runner ?? _runner.Kind, run.ThreadId!, run.WorktreePath, run.ThreadLink, run.AgentProcess);

    private RunnerHandle ReviewHandle(RunRecord run) =>
        new(run.Runner ?? _runner.Kind, run.ReviewThreadId!, run.ReviewWorktreePath, run.ReviewThreadLink, run.ReviewProcess);

    private static PullRequestInfo PullRequestOf(RunRecord run) =>
        new(run.PullRequestId ?? "", run.PullRequestNumber ?? 0, run.PullRequestUrl ?? "", run.Branch ?? "");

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
        if (run.Proofs.Count > 0)
        {
            b.AppendLine("The agent names these proofs for the acceptance criteria; the review checks them:");
            b.AppendLine();
            foreach (var proof in run.Proofs)
            {
                b.AppendLine($"- {OneLine(proof.Criterion)}: {OneLine(proof.Proof)}");
            }

            b.AppendLine();
        }

        b.AppendLine($"- Script gate: {run.GateSummary}");
        b.AppendLine($"- Agent: {run.Harness}{ModelSuffix(run.Model)}; review: {context.Agents.Review.Harness}{ModelSuffix(context.Agents.Review.Model)}");
        b.AppendLine($"- Run: `{run.RunId}`" + (run.ThreadLink is null ? "" : $" ([agent thread]({run.ThreadLink}))"));
        b.AppendLine();
        b.AppendLine("Opened by SpecSmelter. An independent review run comments on this pull request. " + WhoMerges(context));
        if (context.Options.Repository.Kind == RepositoryKinds.GitHub && context.Options.Tracker.Kind == TrackerKinds.GitHub)
        {
            b.AppendLine();
            b.AppendLine($"Closes #{item.Id}");
        }

        return b.ToString();
    }

    private static string WhoMerges(ProjectContext context) => context.Options.AutoMerge.Mode == AutoMergeModes.On
        ? "A person merges it, or SpecSmelter does when a person released it and every rule for automatic merging passes."
        : "A person merges it.";

    private static string OneLine(string? text) => TrackerText.Sanitize(text).ReplaceLineEndings(" ");

    private static string ReviewComment(RunRecord run, ReviewResult review)
    {
        var b = new StringBuilder();
        b.AppendLine($"{TrackerText.CommentPrefix} · independent review {run.ReviewsStarted} ({run.ReviewHarness}{ModelSuffix(run.ReviewModel)})");
        b.AppendLine();
        b.AppendLine($"**Verdict:** {review.Verdict}" + (run.ReviewCommit is null ? "" : $" for commit `{run.ReviewCommit}`"));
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

        if (!string.IsNullOrWhiteSpace(review.NeedsPerson))
        {
            b.AppendLine();
            b.AppendLine($"**A person should look at this before the merge:** {OneLine(review.NeedsPerson)}");
        }

        b.AppendLine();
        b.AppendLine("An AI review is decision support, not an approval.");
        return b.ToString();
    }

    private static string ModelSuffix(string? model) => string.IsNullOrWhiteSpace(model) ? "" : $" / {model}";

    private static string? Shorten(string? text) => text is null ? null : text.Length <= 600 ? text : text[..600] + " ...";

    private static string LaneKey(string project) => $"lane-paused:{project}";

    private static string ApprovalAskedKey(string project, string specId) => $"approval-asked:{project}:{specId}";

    private static string FailureKey(string project) => $"failures:{project}";

    private static string AutoMergeOffKey(string project) => $"auto-merge-off:{project}";

    private static string MergeWatchKey(string project) => $"auto-merge-watch:{project}";

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex SlugRegex();
}
