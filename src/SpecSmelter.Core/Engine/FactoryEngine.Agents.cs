using System.Globalization;
using Microsoft.Extensions.Logging;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Runners;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Core.Engine;

/// <summary>Everything around an agent turn: sending, stopping, usage limits, lost processes, what it used and noticed.</summary>
public sealed partial class FactoryEngine
{
    private const int MaxLostTurns = 3;
    private const int MaxDiscoveries = 20;
    private const int MaxUnsentComments = 20;
    private static readonly TimeSpan LeftoverLimit = TimeSpan.FromHours(12);

    private async Task SendToImplementerAsync(RunRecord run, ProjectContext context, string message, CancellationToken cancellationToken)
    {
        if (run.WorktreePath is not null)
        {
            ResultFiles.Clear(run.WorktreePath, AgentResult.RelativePath);
        }

        var handle = await _runner.SendAsync(
            ImplementationHandle(run),
            new RunnerFollowUp
            {
                Message = message,
                Harness = _config.ResolveHarness(run.Harness ?? context.Agents.Implement.Harness),
                Model = run.Model,
                LogDirectory = _paths.RunDirectory(run.RunId),
            },
            cancellationToken);
        run.AgentProcess = handle.Process;
        run.LastInstruction = message;
        run.AwaitingTurnSince = _time.GetUtcNow();
        _store.Save(run);
    }

    private static void NoteTurnEnded(RunRecord run)
    {
        run.AwaitingTurnSince = null;
        run.LostTurns = 0;
        run.LimitRetries = 0;
    }

    private static bool CountUsage(RunRecord run, RunnerStatus status)
    {
        if (status.Usage is null || status.Turn is null || run.LastCountedTurn == status.Turn)
        {
            return false;
        }

        run.Usage = run.Usage?.Add(status.Usage) ?? status.Usage;
        run.LastCountedTurn = status.Turn;
        return true;
    }

    private static void CountUsage(RunRecord run, ReviewRun review, RunnerStatus status)
    {
        if (status.Usage is not null && status.Turn is not null && review.LastCountedTurn != status.Turn)
        {
            run.Usage = run.Usage?.Add(status.Usage) ?? status.Usage;
            review.LastCountedTurn = status.Turn;
        }
    }

    // ------------------------------------------------------------------ stopping

    private enum StopOutcome
    {
        WasNotAtWork,
        Stopped,
        StillRuns,
    }

    /// <summary>
    /// Stops the agents of a run that ends early. Returns a sentence for the ticket. Agents that
    /// cannot be stopped keep the slot of the run, so the limit on parallel runs stays true.
    /// </summary>
    private async Task<string> StopAgentsAsync(RunRecord run, CancellationToken cancellationToken)
    {
        var handles = run.State == FactoryState.Review ? run.CurrentReviews.Where(r => r.IsAtWork).Select(r => ReviewHandle(run, r)).ToList() : [];
        if (handles.Count == 0 && run.ThreadId is not null)
        {
            handles.Add(ImplementationHandle(run));
        }

        var outcomes = new List<StopOutcome>();
        foreach (var handle in handles)
        {
            outcomes.Add(await StopAgentAsync(run, handle, cancellationToken));
        }

        var stopped = outcomes.Count(o => o == StopOutcome.Stopped);
        var left = outcomes.Count(o => o == StopOutcome.StillRuns);
        return left > 0 ? CannotStop(left)
            : stopped == 0 ? "No agent was at work."
            : stopped == 1 ? "The agent was stopped."
            : $"{stopped} agents were stopped.";
    }

    private static string CannotStop(int count) => count == 1
        ? "SpecSmelter cannot stop the agent thread. Stop it in T3 Code; until it ends, it keeps its run slot."
        : $"SpecSmelter cannot stop {count} agent threads. Stop them in T3 Code; until the last one ends, they keep the run slot.";

    private async Task<StopOutcome> StopAgentAsync(RunRecord run, RunnerHandle handle, CancellationToken cancellationToken)
    {
        try
        {
            var status = await _runner.GetStatusAsync(handle, cancellationToken);
            if (status.Activity is not (RunnerActivity.Running or RunnerActivity.Unknown))
            {
                return StopOutcome.WasNotAtWork;
            }

            if (await _runner.StopAsync(handle, cancellationToken))
            {
                Record(run.RunId, "agent", "The agent was stopped.");
                return StopOutcome.Stopped;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Record(run.RunId, "agent", "Stopping the agent failed: " + ex.Message);
        }

        if (!run.LeftoverThreads.Contains(handle.Id))
        {
            run.LeftoverThreads.Add(handle.Id);
        }

        run.LeftoverSince = _time.GetUtcNow();
        _store.Save(run);
        return StopOutcome.StillRuns;
    }

    private async Task ReleaseLeftoversAsync(CancellationToken cancellationToken)
    {
        foreach (var run in _store.LeftoverRuns())
        {
            try
            {
                await ReleaseLeftoversAsync(run, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // One old agent must not stop the factory. The next poll asks again.
                _logger.LogWarning(ex, "Cannot tell whether the old agents of run {RunId} ended", run.RunId);
            }
        }
    }

    private async Task ReleaseLeftoversAsync(RunRecord run, CancellationToken cancellationToken)
    {
        var expired = _time.GetUtcNow() - run.LeftoverSince > LeftoverLimit;
        foreach (var thread in run.LeftoverThreads.ToList())
        {
            var status = await _runner.GetStatusAsync(new RunnerHandle(run.Runner ?? _runner.Kind, thread, null, null), cancellationToken);
            if (expired || status.Activity is not (RunnerActivity.Running or RunnerActivity.Unknown))
            {
                run.LeftoverThreads.Remove(thread);
                await SettleAsync(run, thread, cancellationToken);
            }
        }

        if (run.LeftoverThreads.Count == 0)
        {
            run.LeftoverSince = null;
            Record(run.RunId, "agent", expired ? "Gave up waiting for the old agent thread; its run slot is free." : "The old agent thread ended; its run slot is free.");
        }

        _store.Save(run);
    }

    // ------------------------------------------------------------------ threads that are done

    /// <summary>The run is over: none of its threads needs anybody any more, except one that still works.</summary>
    private async Task SettleAllAsync(RunRecord run, CancellationToken cancellationToken)
    {
        // Each one takes a second or more, and after a merge the next pull request waits for this step.
        var threads = run.OpenThreads.Except(run.LeftoverThreads, StringComparer.Ordinal).ToList();
        var settled = await Task.WhenAll(threads.Select(t => SettleThreadAsync(run, t, ended: false, cancellationToken)));
        foreach (var (thread, _) in threads.Zip(settled).Where(t => t.Second))
        {
            run.OpenThreads.Remove(thread);
        }

        _store.Save(run);
    }

    /// <summary>Keeps the runner's list of active work short. It is only tidiness, so a failure stops nothing.</summary>
    /// <param name="ended">The agent was just seen to have ended, so nobody has to ask again.</param>
    private async Task SettleAsync(RunRecord run, string? thread, CancellationToken cancellationToken, bool ended = false)
    {
        if (thread is not null && run.OpenThreads.Contains(thread) && await SettleThreadAsync(run, thread, ended, cancellationToken))
        {
            run.OpenThreads.Remove(thread);
            _store.Save(run);
        }
    }

    /// <summary>Leaves the record alone, because the threads of a run are settled at the same time.</summary>
    private async Task<bool> SettleThreadAsync(RunRecord run, string thread, bool ended, CancellationToken cancellationToken)
    {
        try
        {
            var handle = new RunnerHandle(run.Runner ?? _runner.Kind, thread, null, null);
            if (!ended && (await _runner.GetStatusAsync(handle, cancellationToken)).Activity == RunnerActivity.Running)
            {
                // Somebody works with the agent, so the thread stays in sight.
                return false;
            }

            await _runner.SettleAsync(handle, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Settling the thread {Thread} of run {RunId} failed", thread, run.RunId);
            return false;
        }
    }

    // ------------------------------------------------------------------ interruptions

    /// <summary>
    /// The agent's process is gone without a result: the machine or SpecSmelter restarted. The
    /// worktree is still there, so the agent continues in it.
    /// </summary>
    private async Task RestartLostTurnAsync(RunRecord run, ProjectContext context, RunnerStatus status, CancellationToken cancellationToken)
    {
        if (++run.LostTurns > MaxLostTurns)
        {
            await ToNeedsHumanAsync(run, context, $"The agent was lost {MaxLostTurns} times in a row. {status.Error}", RunPhase.AwaitingAnswer, cancellationToken);
            return;
        }

        run.WorkingSince = _time.GetUtcNow();
        Record(run.RunId, "agent", $"{status.Error} It starts again in the same worktree ({run.LostTurns} of {MaxLostTurns}).");
        _bus.Publish("agent", $"{run.RunId}: the agent was lost and starts again.", run.RunId, "warn");
        await RestartTurnAsync(run, context, "You were interrupted because SpecSmelter or the machine restarted.", cancellationToken);
    }

    /// <summary>
    /// The provider refuses work until later. That is nobody's mistake: the run waits and goes on by
    /// itself. Returns false when the turn did not end because of a limit.
    /// </summary>
    private async Task<bool> WaitForLimitAsync(RunRecord run, ProjectContext context, RunnerStatus status, CancellationToken cancellationToken)
    {
        if (!AgentOutput.IsUsageLimit(status.Error) && !AgentOutput.IsUsageLimit(status.LastMessage))
        {
            return false;
        }

        var harness = run.Harness;
        if (run.LimitRetries >= _config.Factory.UsageLimitRetries)
        {
            await ToNeedsHumanAsync(run, context, $"The usage limit of {harness} is still reached after {run.LimitRetries} tries.", RunPhase.AwaitingAnswer, cancellationToken, countsAsFailure: false);
            return true;
        }

        var first = run.LimitRetries == 0;
        run.LimitRetries++;
        run.RetryAt = _time.GetUtcNow().AddMinutes(_config.Factory.UsageLimitWaitMinutes);
        run.Phase = RunPhase.WaitingForLimit;
        _store.Save(run);
        Record(run.RunId, "limit", $"Usage limit of {harness} reached. Next try at {run.RetryAt:u} ({run.LimitRetries} of {_config.Factory.UsageLimitRetries}).");
        _bus.Publish("limit", $"{run.RunId}: usage limit of {harness} reached, next try at {run.RetryAt:u}.", run.RunId, "warn");
        if (first)
        {
            await SafeCommentAsync(run, context, LimitComment(harness), cancellationToken);
        }

        return true;
    }

    private string LimitComment(string? harness) =>
        $"The usage limit of {harness} is reached. The run waits and tries again every {_config.Factory.UsageLimitWaitMinutes} minutes. You do not need to do anything.";

    private async Task ResumeAfterLimitAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        run.RetryAt = null;
        run.WorkingSince = _time.GetUtcNow();
        Record(run.RunId, "limit", "Trying again after the usage limit.");
        await RestartTurnAsync(run, context, "You were interrupted because your usage limit was reached.", cancellationToken);
    }

    /// <summary>When the next ticket for the project's implementing agent makes sense, if it is at its limit now.</summary>
    private DateTimeOffset? LimitedUntil(ProjectContext context) =>
        _store.OpenRuns()
            .Where(r => r.State == FactoryState.Running && r.Harness == context.Agents.Implement.Harness)
            .Max(r => r.RetryAt);

    private async Task RestartTurnAsync(RunRecord run, ProjectContext context, string reason, CancellationToken cancellationToken)
    {
        if (run.State == FactoryState.Review)
        {
            // The next step starts the reviews that wait.
            run.Phase = RunPhase.Reviewing;
            _store.Save(run);
            return;
        }

        var instruction = run.LastInstruction;
        run.Phase = RunPhase.Implementing;
        await SendToImplementerAsync(run, context, Briefs.Continue(reason, instruction), cancellationToken);

        // Keep the original instruction, not the wrapped one, in case this turn is cut off too.
        run.LastInstruction = instruction;
        _store.Save(run);
    }

    /// <summary>
    /// Time in which nobody worked does not count against the run timeout: the factory was down, or
    /// the laptop slept.
    /// </summary>
    private void ExcuseDowntime(DateTimeOffset now)
    {
        if (!DateTimeOffset.TryParse(_store.GetSetting(LastTickSetting), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var last))
        {
            return;
        }

        var gap = now - last;
        if (gap <= DowntimeAfter)
        {
            return;
        }

        foreach (var run in _store.OpenRuns().Where(r => r.State.IsActive()))
        {
            run.WorkingSince = (run.WorkingSince ?? run.StartedAt) + gap;
            if (run.AwaitingTurnSince is not null)
            {
                run.AwaitingTurnSince = now;
            }

            foreach (var review in run.CurrentReviews.Where(r => r.AwaitingTurnSince is not null))
            {
                review.AwaitingTurnSince = now;
            }

            _store.Save(run);
        }
    }

    // ------------------------------------------------------------------ side findings

    /// <summary>What agents notice outside their ticket goes to the ticket as a comment. Nothing else happens with it.</summary>
    private async Task PostDiscoveriesAsync(RunRecord run, ProjectContext context, IReadOnlyList<string> discoveries, CancellationToken cancellationToken)
    {
        var fresh = discoveries
            .Select(d => TrackerText.Truncate(OneLine(d), 500))
            .Where(d => d.Length > 0 && !run.Discoveries.Contains(d, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(0, MaxDiscoveries - run.Discoveries.Count))
            .ToList();
        if (fresh.Count == 0)
        {
            return;
        }

        run.Discoveries.AddRange(fresh);
        _store.Save(run);
        Record(run.RunId, "discovery", $"{fresh.Count} side finding(s) outside the ticket.");
        await SafeCommentAsync(run, context,
            "The agent noticed something outside this ticket and left it alone:\n\n"
            + string.Join('\n', fresh.Select(d => $"- {d}"))
            + "\n\nIf a point matters, create a ticket for it. The run goes on without it.",
            cancellationToken);
    }
}
