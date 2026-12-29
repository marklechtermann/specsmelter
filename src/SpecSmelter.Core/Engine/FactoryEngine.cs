using System.Collections.Concurrent;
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

    /// <summary>Replaced as a whole when a project comes or goes, because the API reads it from other threads.</summary>
    private Dictionary<string, ProjectContext> _projects;
    private readonly SemaphoreSlim _tickLock = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly HashSet<string> _shadowSeen = [];
    private readonly ConcurrentDictionary<string, bool> _ignoredComments = new(StringComparer.Ordinal);
    private DateTimeOffset _lastPoll = DateTimeOffset.MinValue;

    /// <summary>1 when somebody asked for a poll. A round takes the wish at its start, so one that comes later counts for the next round.</summary>
    private int _pollAsked = 1;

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
            RestoreHealth(project);
        }
    }

    private void RestoreHealth(ProjectContext project)
    {
        project.Health.LanePaused = _store.GetSetting(LaneKey(project.Name)) == "true";
        project.Health.ConsecutiveFailures = int.TryParse(_store.GetSetting(FailureKey(project.Name)), CultureInfo.InvariantCulture, out var f) ? f : 0;
        project.Health.AutoMergeOff = _store.GetSetting(AutoMergeOffKey(project.Name));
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
        Announce("factory", "Dispatching paused. Running runs continue.", level: "warn");
    }

    public void Resume()
    {
        _store.SetSetting(PausedSetting, null);
        Announce("factory", "Dispatching resumed.");
        Wake(forcePoll: true);
    }

    public bool ResumeLane(string project)
    {
        if (!_projects.TryGetValue(project, out var context))
        {
            return false;
        }

        lock (_counters)
        {
            context.Health.LanePaused = false;
            context.Health.ConsecutiveFailures = 0;
            context.Health.AutoMergeOff = null;
            _store.SetSetting(LaneKey(project), null);
            _store.SetSetting(FailureKey(project), null);
            _store.SetSetting(AutoMergeOffKey(project), null);
        }

        Announce("lane", $"Lane of project {project} resumed.");
        Wake(forcePoll: true);
        return true;
    }

    /// <summary>
    /// Wakes the loop. With <paramref name="forcePoll"/> the trackers are polled now, or right after the
    /// round that is at work.
    /// </summary>
    public void Wake(bool forcePoll = false)
    {
        if (forcePoll)
        {
            Interlocked.Exchange(ref _pollAsked, 1);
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
        Announce("factory", $"SpecSmelter started with {_projects.Count} project(s), runner '{_runner.Kind}'.");
        var resumed = _store.OpenRuns();
        if (resumed.Count > 0)
        {
            Announce("factory", $"Resuming {resumed.Count} open run(s) from the run records.");
        }

        var quick = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(cancellationToken, quick);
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
                (var after, quick) = NextRound();
                await _wake.WaitAsync(after, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        Announce("factory", "SpecSmelter stopped.");
    }

    /// <summary>One round: advance every open run, all at the same time, then poll the trackers when it is time.</summary>
    /// <param name="quick">Only the runs whose wait ends soon, see <see cref="NextRound"/>. A round that polls is never quick.</param>
    public async Task TickAsync(CancellationToken cancellationToken, bool quick = false)
    {
        await _tickLock.WaitAsync(cancellationToken);
        var asked = Interlocked.Exchange(ref _pollAsked, 0) == 1;
        var full = true;
        try
        {
            TickCount++;
            var now = _time.GetUtcNow();
            (_roundBegan, _agentsStarted) = (now, 0);
            LastTickAt = now;
            ExcuseDowntime(now);
            _store.SetSetting(LastTickSetting, now.ToString("O", CultureInfo.InvariantCulture));
            var pollDue = asked || now - _lastPoll >= TimeSpan.FromSeconds(_config.Factory.PollIntervalSeconds);
            full = pollDue || !quick;
            _startsLeft &= !full;

            if (pollDue)
            {
                await ReleaseLeftoversAsync(cancellationToken);
                await SendUnsentAsync(cancellationToken);
            }

            var runs = _store.OpenRuns();
            var soon = pollDue ? [] : runs.Where(r => ChangesSoon(r, runs)).ToList();
            var projects = _projects.Values.Where(p => pollDue || soon.Any(r => string.Equals(r.Project, p.Name, StringComparison.OrdinalIgnoreCase))).ToList();
            await TogetherAsync(projects, p => WatchBaseAfterMergeAsync(p, cancellationToken));
            await TakeStepsAsync(InOrder(full ? runs : soon), runs, r => pollDue || soon.Contains(r), (r, look) => AdvanceSafeAsync(r, pollDue, look, cancellationToken));

            if (pollDue)
            {
                _lastPoll = now;
                await PollAsync(cancellationToken);
            }

            _store.SetSetting(LastTickSetting, _time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        }
        catch when (asked)
        {
            // The wish is not fulfilled yet. The loop waits before it tries again.
            Interlocked.Exchange(ref _pollAsked, 1);
            throw;
        }
        finally
        {
            _lastFullRound = full ? _time.GetUtcNow() : _lastFullRound;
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
        await ReadProjectListAsync(cancellationToken);
        foreach (var project in _projects.Values.Where(p => p.Options.Enabled).ToList())
        {
            var started = _time.GetTimestamp();
            var context = await RefreshProjectAsync(project, SettingsInterval, cancellationToken);
            context.Health.Waiting.Clear();
            try
            {
                await LookAtProjectAsync(context, paused, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // The other projects are not to blame.
                _logger.LogError(ex, "Polling {Project} failed", context.Name);
                context.Health.LastError = ex.Message;
            }
            finally
            {
                DropClaims();
            }

            LogPoll(context, _time.GetElapsedTime(started));
        }

        if (_projects.Count == 0)
        {
            _logger.LogInformation("Poll: there are no projects yet");
        }
    }

    private async Task LookAtProjectAsync(ProjectContext context, bool paused, CancellationToken cancellationToken)
    {
        if (context.Options.SettingsError is { } broken)
        {
            context.Health.LastError = broken;
            return;
        }

        if (context.Options.Position < 0)
        {
            context.Health.ReadyCount = 0;
            context.Health.Waiting.Add("removed from the config, only its open runs go on");
            return;
        }

        if (context.GitHost.IsNearLimit(_time.GetUtcNow()))
        {
            context.Health.Waiting.Add("the git host allows only few more requests for now, so CI and merges are checked at the polls only");
        }

        await EnsureSignalsExistAsync(context, cancellationToken);
        if (context.Options.SettingsMissing)
        {
            context.Health.LastError = null;
            context.Health.Waiting.Add($"waits for {ProjectFile.FileName}");
            return;
        }

        await PollProjectAsync(context, paused, cancellationToken);
        await StartClaimsAsync(cancellationToken);
        await UpdateSpecsAsync(context, cancellationToken);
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
            // LogPoll writes it to the log.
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

        if (context.Health.ReadyCount > 0 && FreeSlots() > 0)
        {
            // Whoever pushes a review or a gate and then releases a ticket means that ticket too.
            context = await RefreshProjectAsync(context, SettingsAgeAtStart, cancellationToken);
            if (context.Options.SettingsMissing)
            {
                return;
            }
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
            && (r.State.IsActive() || HasReservation(r) || r.State == FactoryState.Published || r is { State: FactoryState.NeedsHuman, Phase: RunPhase.AwaitingAnswer }));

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

        // Whoever decides here has to see every slot that is taken, so this goes one by one. What takes
        // long, the tracker and the start of the agent, comes afterwards for all these tickets together.
        var run = NewRun(context, item);
        if (!TryReserveSlot(run))
        {
            throw new InvalidOperationException($"There is no free run slot for {item.Id} any more.");
        }

        _claims.Add(new Claim(run, context, async token =>
        {
            await MoveAsync(run, context, FactoryState.Claimed, RunPhase.Preparing, $"Claimed by run {run.RunId}.",
                comment: $"Claimed by run `{run.RunId}`{(release is null ? "" : $", released with the spec {release.SpecId}")}. SpecSmelter now prepares the workspace and starts the agent.",
                cancellationToken: token);
            await StartImplementationAsync(run, context, item, token);
        }));
        return DispatchResult.Claimed;
    }

    private void ReportShadow(ProjectContext context, WorkItem item, string verdict)
    {
        if (_shadowSeen.Add($"{context.Name}:{item.Id}"))
        {
            Announce("shadow", $"{context.Name} {item.Id} \"{item.Title}\": {verdict}");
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
        Record(run.RunId, "intake", $"Found {item.Id}: {item.Title}");
        _bus.Publish("intake", $"{context.Name} {item.Id} \"{item.Title}\" is ready.", run.RunId);
        return run;
    }

    /// <summary>Hands a ticket or a spec back to people. The run record keeps the reason and shows it on the dashboard.</summary>
    private Task RejectAsync(ProjectContext context, WorkItem item, string headline, IntakeResult intake, CancellationToken cancellationToken) =>
        MoveAsync(NewRun(context, item), context, FactoryState.NeedsInfo, RunPhase.Finished, "Intake check failed: " + string.Join(" ", intake.Problems),
            comment: NeedsText(headline, intake.Problems, context) + $"\n\nFix it and set `{_config.Signals.Ready}` again.",
            cancellationToken: cancellationToken);

    // ------------------------------------------------------------------ advancing runs

    /// <param name="look">Whether to ask the host about the pull request: at every poll, and more often while its answer is about to change.</param>
    private async Task AdvanceSafeAsync(RunRecord run, bool pollDue, bool look, CancellationToken cancellationToken)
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

        if (context.Options.SettingsError is not null || context.Options.SettingsMissing)
        {
            // Without the settings there are no gates, and nobody knows whose word counts.
            if (run.LastError is null)
            {
                run.LastError = "The run waits: the settings of the project cannot be read.";
                _store.Save(run);
            }

            return;
        }

        await StepAsync(run, context, Step, cancellationToken);

        async Task Step(CancellationToken token)
        {
            await AdvanceAsync(run, context, pollDue, look, token);
            // A published run is not looked at every time, so a step that did not look says nothing about its error.
            if (run.LastError is not null && !run.State.WaitsForHuman() && (look || run.State != FactoryState.Published))
            {
                run.LastError = null;
                _store.Save(run);
            }
        }
    }

    private async Task AdvanceAsync(RunRecord run, ProjectContext context, bool pollDue, bool look, CancellationToken cancellationToken)
    {
        if (run.RetryAt is { } retryAt)
        {
            if (_time.GetUtcNow() >= retryAt)
            {
                await ResumeAfterLimitAsync(run, context, cancellationToken);
            }

            return;
        }

        if (run.State is FactoryState.Running or FactoryState.Review && run.Phase != RunPhase.WaitingForChecks && (run.WorkingSince ?? run.StartedAt) is { } since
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
            case FactoryState.Review when run.Phase == RunPhase.WaitingForChecks:
                if (look && !pollDue && await StillWaitsAsync(run, context, cancellationToken))
                {
                    break;
                }

                if (look && run.Verdict is not null)
                {
                    await ApplyVerdictAsync(run, context, run.Verdict, cancellationToken);
                }
                else if (look)
                {
                    await CheckBeforeReviewAsync(run, context, cancellationToken);
                }

                break;
            case FactoryState.Review when run.Verdict is not null:
                await ApplyVerdictAsync(run, context, run.Verdict, cancellationToken);
                break;
            case FactoryState.Review:
                await AdvanceReviewsAsync(run, context, cancellationToken);
                break;
            case FactoryState.Published when look:
                if (pollDue || !await StillWaitsAsync(run, context, cancellationToken))
                {
                    await CheckPullRequestAsync(run, context, cancellationToken);
                }

                break;
            case FactoryState.NeedsHuman when pollDue && run.Refusal is { AcceptedBy: null } refusal:
                await CheckForAcceptanceAsync(run, context, refusal, cancellationToken);
                break;
            case FactoryState.NeedsHuman when run.Phase == RunPhase.AwaitingAnswer:
                await CheckForAnswerAsync(run, context, pollDue, cancellationToken);
                break;
            default:
                break;
        }
    }

    /// <summary>If the round has no time left for it, the run stays as it is, and the next round starts the agent.</summary>
    private Task StartImplementationAsync(RunRecord run, ProjectContext context, WorkItem? item, CancellationToken cancellationToken) =>
        StartInTimeAsync(context, () => StartImplementerAsync(run, context, item, cancellationToken), cancellationToken);

    private async Task StartImplementerAsync(RunRecord run, ProjectContext context, WorkItem? item, CancellationToken cancellationToken)
    {
        try
        {
            // The agent gets the text that passed the intake check, not a later edit.
            item ??= run.Ticket ?? await context.Tracker.GetAsync(run.WorkItemId, cancellationToken);
            var repo = context.Options.Repository;
            await FetchAsync(context, cancellationToken);
            using (await _clones.EnterAsync(repo.LocalPath, cancellationToken))
            {
                await _git.EnsureLocalExcludeAsync(repo.LocalPath, ".specsmelter/", cancellationToken);
                await _runner.PrepareAsync(repo.LocalPath, cancellationToken);
            }

            var harnessRef = context.Agents.Implement;
            var harness = _config.ResolveHarness(harnessRef.Harness);
            run.Branch ??= BranchName(run, item);
            var brief = Briefs.Implement(run, item, context.Options, _config.Factory);
            var runDirectory = _paths.RunDirectory(run.RunId);
            Directory.CreateDirectory(runDirectory);
            await File.WriteAllTextAsync(Path.Combine(runDirectory, "brief.md"), brief, cancellationToken);

            var handle = await StartAgentAsync(
                context,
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
            run.OpenThreads.Add(handle.Id);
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
                Record(run.RunId, "agent", $"Agent started again on branch {run.Branch}.");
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
        Announce("gate", $"{run.RunId}: checking the worktree{(context.Options.Gates.Count == 0 ? "" : " and running the script gate")}.", run.RunId);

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

        await MoveAsync(run, context, FactoryState.Review, RunPhase.OpeningPullRequest, context.Options.Gates.Count == 0 ? "The work is committed and touches no protected path." : "Script gate green: " + run.GateSummary,
            comment: (context.Options.Gates.Count == 0 ? "The agent is done." : $"Script gate green ({run.GateSummary}).")
                + (run.PullRequestNumber is null ? " SpecSmelter pushes the branch and opens a draft pull request." : " SpecSmelter pushes the new commits.")
                + (!WaitsForCi ? " An independent review starts now." : context.Options.CiBeforeReview ? " An independent review starts when CI is green." : " CI and an independent review check it at the same time."),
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
        if (results.Count > 0)
        {
            Record(run.RunId, "gate", "Script gate: " + run.GateSummary);
        }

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
        await MoveAsync(run, context, FactoryState.Running, RunPhase.Repairing, $"{reason}. Repair round {run.RepairRound} of {_config.Factory.RepairRounds}.",
            comment: $"The work goes back to the agent (repair round {run.RepairRound} of {_config.Factory.RepairRounds}). {OneLine(reason)}",
            cancellationToken: cancellationToken);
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
        run.Phase = AfterPush(context);
        run.ChecksNote = null;
        run.CurrentReviews = [];
        _store.Save(run);
        if (isNew)
        {
            Record(run.RunId, "pull-request", $"Draft pull request {pr.Url}");
            _bus.Publish("pull-request", $"{run.RunId}: draft pull request {pr.Url}", run.RunId);
            await SafeCommentAsync(run, context, $"Draft pull request opened: {pr.Url}", cancellationToken);
        }

        if (run.Phase == RunPhase.WaitingForChecks)
        {
            // A repository without CI does not have to wait for the next poll.
            await CheckBeforeReviewAsync(run, context, cancellationToken);
            return;
        }

        await AdvanceReviewsAsync(run, context, cancellationToken);
    }

    /// <summary>
    /// Acts on the combined verdict of a round that is already in the run record. When the host fails in
    /// between, the next tick goes on here; the reviews themselves are never paid for or counted twice.
    /// </summary>
    private async Task ApplyVerdictAsync(RunRecord run, ProjectContext context, ReviewResult review, CancellationToken cancellationToken)
    {
        var pr = PullRequestOf(run);
        if (!run.VerdictPosted)
        {
            run.VerdictUrl = await context.GitHost.CommentOnPullRequestAsync(pr, ReviewComment(run), cancellationToken);
            run.VerdictPosted = true;
            _store.Save(run);
        }

        if (!run.VerdictOnTicket)
        {
            // Every round, also one that approves: the ticket tells the whole story of the run.
            await SafeCommentAsync(run, context, ReviewOnTicket(run), cancellationToken);
            run.VerdictOnTicket = true;
            _store.Save(run);
        }

        await PostDiscoveriesAsync(run, context, review.Discoveries, cancellationToken);

        // The verdict is about one commit. If the branch moved on during the review, it says nothing about the rest.
        var head = await _git.CommitAsync(run.WorktreePath!, "HEAD", cancellationToken);
        var moved = run.ReviewCommit is not null && head != run.ReviewCommit;

        if (review.Approves && !moved)
        {
            var ciNote = "";
            if (WaitsForCi)
            {
                if (await AskCiAsync(run, context, cancellationToken) is not { } ci)
                {
                    return;
                }

                if (ci.Checks.Answer == ChecksAnswer.Red)
                {
                    await CleanupReviewsAsync(run, context, cancellationToken);
                    run.Verdict = null;
                    run.CurrentReviews = [];
                    await RepairChecksAsync(run, context, ci.Details, ci.Checks, cancellationToken);
                    return;
                }

                Record(run.RunId, "ci", ci.Checks.Text);
                ciNote = ci.Checks.Answer == ChecksAnswer.Green ? " CI is green." : $" CI gave no result: {ci.Checks.Text}";
            }

            run.ReviewedChangeId = await _git.ChangeIdAsync(run.WorktreePath!, context.BaseRef, cancellationToken);
            run.Refusal = null;
            await context.GitHost.PublishPullRequestAsync(pr, cancellationToken);
            var again = run.PublishedAt is not null;
            run.PublishedAt ??= _time.GetUtcNow();
            run.ReviewsToPublish ??= run.Reviews.Select(r => r.Number).Distinct().Count();
            await CleanupReviewsAsync(run, context, cancellationToken);
            run.Verdict = null;
            LookAgainAtOnce();
            await MoveAsync(run, context, FactoryState.Published, RunPhase.WaitingForMerge, $"Review approved in round {run.ReviewRound}; pull request {(again ? "updated" : "published")}.",
                comment: $"{(run.CurrentReviews.Count > 1 ? $"All independent reviews approved ({Names(run)})." : "Independent review approved.")}{ciNote} The pull request is {(again ? "updated and " : "")}ready for people: {run.PullRequestUrl}\n\n{WhoMerges(context)}",
                cancellationToken: cancellationToken);
            return;
        }

        if (run.ReviewRound >= _config.Factory.ReviewRounds)
        {
            run.Refusal = moved ? null : await RefusalOfAsync(run, context, review, head, cancellationToken);
            await CleanupReviewsAsync(run, context, cancellationToken);
            run.Verdict = null;
            await ToNeedsHumanAsync(run, context,
                moved
                    ? $"The branch changed during the review, and no review round is left ({run.ReviewRound} used). See {run.PullRequestUrl}."
                    : RefusedReason(run),
                RunPhase.Finished, cancellationToken);
            return;
        }

        if (review.Approves)
        {
            // The result file is still there, so the next step runs the gates and a review of the new commit.
            await EndReviewAsync(run, context, cancellationToken);
            await MoveAsync(run, context, FactoryState.Running, RunPhase.Gating, $"The branch moved to {head} during the review of {run.ReviewCommit}; gates and review run again.",
                comment: $"The branch moved to `{head}` during the review, and the approval counts only for the reviewed commit. The checks and the review run again.",
                cancellationToken: cancellationToken);
            return;
        }

        // The code changes in any case, so a slow CI is not waited for.
        var red = await FailuresSoFarAsync(run, context, cancellationToken);
        await SendToImplementerAsync(run, context, Briefs.Fix(review, run.ReviewRound, _config.Factory.ReviewRounds, red), cancellationToken);
        run.FixRounds++;
        run.ChecksNote = red.Count == 0 ? null : $"CI is red too: {string.Join(", ", red.Select(f => f.Name))}.";
        await EndReviewAsync(run, context, cancellationToken);
        await MoveAsync(run, context, FactoryState.Running, RunPhase.Fixing, $"Review found {review.BlockingFindings.Count} blocking finding(s){(red.Count == 0 ? "" : $", and CI is red ({string.Join(", ", red.Select(f => f.Name))})")}; fix round {run.ReviewRound}.", cancellationToken: cancellationToken);
    }

    /// <summary>Forgets a verdict that led back to the implementer. The next move saves the record.</summary>
    private async Task EndReviewAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        await CleanupReviewsAsync(run, context, cancellationToken);
        run.Verdict = null;
        run.CurrentReviews = [];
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
        foreach (var ignored in written.Where(c => !context.Trusts(c.Author, c.AuthorHasAccess) && _ignoredComments.TryAdd($"{run.RunId}:{c.Id}", true)))
        {
            Announce("answer", $"{run.RunId}: the comment by {ignored.Author} was not forwarded; only people in authorizedUsers answer agents.", run.RunId, "warn");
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
                await RemoveAgentAsync(context, ImplementationHandle(run), cancellationToken);
            }

            await CleanupReviewsAsync(run, context, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Cleanup of run {RunId} failed", run.RunId);
        }
    }

    // ------------------------------------------------------------------ transitions

    private async Task ToNeedsHumanAsync(RunRecord run, ProjectContext context, string reason, RunPhase phase, CancellationToken cancellationToken, bool countsAsFailure = true, bool canMerge = true)
    {
        if (!StateMachine.CanMove(run.State, FactoryState.NeedsHuman))
        {
            run.LastError = reason;
            _store.Save(run);
            return;
        }

        var wasWorking = run.State is FactoryState.Claimed or FactoryState.Running or FactoryState.Review or FactoryState.Published;
        var refusal = run.Refusal is { AcceptedBy: null } refused ? refused : null;
        run.Question = refusal is null ? reason : RefusedQuestion(run);
        run.WaitingSince = _time.GetUtcNow();
        run.AwaitingTurnSince = null;
        var answerHint = phase == RunPhase.AwaitingAnswer
            ? "Answer in the agent thread or as a comment on this ticket; SpecSmelter forwards it to the agent."
            : refusal is not null ? RefusalHint(refusal, context)
            : $"Sharpen the ticket or the spec and set `{_config.Signals.Ready}` again to start a fresh run."
                + (run.PullRequestNumber is null || !canMerge ? "" : " If the change is good as it is, mark the pull request as ready and merge it; SpecSmelter then finishes the ticket.");
        await MoveAsync(run, context, FactoryState.NeedsHuman, phase, reason,
            comment: NeedsText("The factory needs a human.", [reason], context) + "\n\n" + answerHint + LinkLine(run),
            cancellationToken: cancellationToken);

        if (wasWorking && countsAsFailure && phase != RunPhase.AwaitingAnswer)
        {
            CountFailure(context);
        }
    }

    private void CountFailure(ProjectContext context)
    {
        lock (_counters)
        {
            context.Health.ConsecutiveFailures++;
            _store.SetSetting(FailureKey(context.Name), context.Health.ConsecutiveFailures.ToString(CultureInfo.InvariantCulture));
            if (context.Health.ConsecutiveFailures >= _config.Factory.FailuresBeforePause && !context.Health.LanePaused)
            {
                context.Health.LanePaused = true;
                _store.SetSetting(LaneKey(context.Name), "true");
                Announce("lane", $"Circuit breaker: {context.Health.ConsecutiveFailures} failed runs in a row, the lane of {context.Name} is paused. Resume it with 'specsmelter resume --project {context.Name}'.", level: "warn");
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
        Record(run.RunId, "transition", message, from, to);
        _bus.Publish("transition", $"{run.Project} {run.WorkItemId}: {from} -> {to}. {message}", run.RunId, to == FactoryState.NeedsHuman || to == FactoryState.NeedsInfo ? "warn" : "info");

        if (to.IsTerminal())
        {
            await SettleAllAsync(run, cancellationToken);
        }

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
                Announce("tracker", $"{run.RunId}: {run.LastError}", run.RunId, "error");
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
                Announce("board", $"{run.RunId}: could not move the card on {board.Name}: {ex.Message}", run.RunId, "warn");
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

            Announce("tracker", $"{run.RunId}: comment failed, SpecSmelter tries again: {ex.Message}", run.RunId, "error");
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

    private static PullRequestInfo PullRequestOf(RunRecord run) =>
        new(run.PullRequestId ?? "", run.PullRequestNumber ?? 0, run.PullRequestUrl ?? "", run.Branch ?? "");

    private bool WithinTurnGrace(RunRecord run) => WithinTurnGrace(run.AwaitingTurnSince);

    private bool WithinTurnGrace(DateTimeOffset? awaitingSince) =>
        awaitingSince is { } since && _time.GetUtcNow() - since < TurnGrace;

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

        if (context.Options.Gates.Count > 0)
        {
            b.AppendLine($"- Script gate: {run.GateSummary}");
        }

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

    private static string ModelSuffix(string? model) => string.IsNullOrWhiteSpace(model) ? "" : $" / {model}";

    private static string? Shorten(string? text, int length = 600) => text is null ? null : text.Length <= length ? text : text[..length] + " ...";

    private static string LaneKey(string project) => $"lane-paused:{project}";

    private static string ApprovalAskedKey(string project, string specId) => $"approval-asked:{project}:{specId}";

    private static string FailureKey(string project) => $"failures:{project}";

    private static string AutoMergeOffKey(string project) => $"auto-merge-off:{project}";

    private static string MergeWatchKey(string project) => $"auto-merge-watch:{project}";

    private static string MergeTurnKey(string project) => $"auto-merge-turn:{project}";

    private static string ExpectedChecksKey(string project) => $"auto-merge-expected-checks:{project}";

    private static string BaseChecksKey(string project) => $"auto-merge-base-checks:{project}";

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex SlugRegex();
}
