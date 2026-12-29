using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Infrastructure;
using SpecSmelter.Core.Runners;

namespace SpecSmelter.Core.Engine;

/// <summary>
/// What happens at the same time, and what is kept apart. A round (<see cref="TickAsync"/>) takes one step
/// with every run, with all of them together, and ends when the last step has ended. So a run never has two
/// steps at once, and nothing goes on after its round. What the runs share has a lock. They are taken in
/// this order only, so nobody waits in a circle: the round, the merges of a project or the start of its
/// agents, its clone.
/// Nothing here has to survive a restart: the run records say where every run goes on.
/// </summary>
public sealed partial class FactoryEngine
{
    /// <summary>Runs that take their step at the same time. The next one follows when one is done.</summary>
    private const int MaxParallelSteps = 8;

    /// <summary>After a push or a merge the result comes soon, so the engine looks often, but only for this long.</summary>
    private static readonly TimeSpan LooksOftenFor = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The time between two rounds while a run waits for something that ends soon. Such a quick round only
    /// looks at these runs. The agents are asked every <see cref="WatchInterval"/>: each question starts a program.
    /// </summary>
    private static readonly TimeSpan QuickInterval = TimeSpan.FromSeconds(3);

    /// <summary>A round that is older starts no further agents, see <see cref="StartInTimeAsync"/>.</summary>
    private static readonly TimeSpan StartsWithin = TimeSpan.FromSeconds(5);

    /// <summary>One pull request of a project at a time decides whether it is merged or updated next.</summary>
    private readonly KeyedLock _merging = new();

    /// <summary>Git refuses two commands that write to the same clone at the same time.</summary>
    private readonly KeyedLock _clones = new();

    private readonly KeyedLock _askingForChecks = new();

    /// <summary>Agents of a project start one by one. Taken before the lock of the clone, and never together with the one for merges.</summary>
    private readonly KeyedLock _starting = new();
    private readonly ConcurrentDictionary<string, FetchCount> _fetches = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Guards <see cref="_reserved"/> and the counters in <see cref="ProjectHealth"/>. Nothing waits for the network inside.</summary>
    private readonly Lock _counters = new();

    /// <summary>Runs that got a slot in this round, and whose record does not show it yet.</summary>
    private readonly HashSet<string> _reserved = new(StringComparer.Ordinal);

    /// <summary>Tickets that this poll decided to start. They start together when the poll has decided about all of them.</summary>
    private readonly List<Claim> _claims = [];

    private sealed record Claim(RunRecord Run, ProjectContext Context, Func<CancellationToken, Task> Start);

    private sealed class FetchCount
    {
        public int Started;
        public int Succeeded;
    }

    /// <summary>
    /// The longest time for one step, without the project's gates, which have their own limit. Every command
    /// and every request in a step ends much earlier by itself; this is the last resort. The run goes on
    /// from its record in the next round.
    /// </summary>
    public TimeSpan StepLimit { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>Whether a round is at work right now.</summary>
    public bool IsWorking => _tickLock.CurrentCount == 0;

    /// <summary>Takes the step with all items at the same time and waits for every one of them, also when one fails.</summary>
    private static async Task TogetherAsync<T>(IEnumerable<T> items, Func<T, Task> step)
    {
        using var places = new SemaphoreSlim(MaxParallelSteps);
        await Task.WhenAll([.. items.Select(StepAsync)]);

        async Task StepAsync(T item)
        {
            await places.WaitAsync(CancellationToken.None);
            try
            {
                await step(item);
            }
            finally
            {
                places.Release();
            }
        }
    }

    /// <summary>One step of one run. Whatever goes wrong stays with this run, and the next round tries again.</summary>
    private async Task StepAsync(RunRecord run, ProjectContext context, Func<CancellationToken, Task> step, CancellationToken cancellationToken)
    {
        var limit = StepLimit + TimeSpan.FromMinutes(context.Options.Gates.Sum(g => g.TimeoutMinutes ?? _config.Factory.GateTimeoutMinutes));
        using var ends = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ends.CancelAfter(limit);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await step(ends.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Advancing run {RunId} failed", run.RunId);
            var problem = ends.IsCancellationRequested ? $"A step of the run took longer than {limit.TotalMinutes:0} minutes and was stopped." : ex.Message;
            var repeated = run.LastError == problem;
            run.LastError = problem;
            _store.Save(run);
            if (repeated)
            {
                return;
            }

            var message = $"{problem}\nThe run goes on: SpecSmelter tries again by itself.";
            _store.AddEvent(run.RunId, "error", message);
            _bus.Publish("error", $"{run.RunId}: {message}", run.RunId, "error");
        }
    }

    // ------------------------------------------------------------------ the time between rounds

    private DateTimeOffset _roundBegan = DateTimeOffset.MinValue;
    private DateTimeOffset _lastFullRound = DateTimeOffset.MinValue;
    private int _agentsStarted;
    private volatile bool _startsLeft;

    /// <summary>When the next round begins, and whether it is a quick one that only looks at runs whose wait ends soon.</summary>
    public (TimeSpan After, bool Quick) NextRound()
    {
        if (_startsLeft)
        {
            return (TimeSpan.Zero, false);
        }

        var full = _lastFullRound + WatchInterval - _time.GetUtcNow();
        if (full > QuickInterval)
        {
            var open = _store.OpenRuns();
            return open.Any(r => ChangesSoon(r, open)) ? (QuickInterval, true) : (full, false);
        }

        return (full > TimeSpan.Zero ? full : TimeSpan.Zero, false);
    }

    /// <summary>
    /// Starts an agent, or leaves it to the next round, which then follows at once. A start takes seconds,
    /// and they go one by one. With many of them in one round, everything else would wait for the last
    /// one, above all the merges. Every round starts at least one, so nobody waits forever.
    /// </summary>
    private async Task<bool> StartInTimeAsync(ProjectContext context, Func<Task> start, CancellationToken cancellationToken)
    {
        using (await _starting.EnterAsync(context.Options.Repository.LocalPath, cancellationToken))
        {
            if (Interlocked.Increment(ref _agentsStarted) > 1 && _time.GetUtcNow() - _roundBegan >= StartsWithin)
            {
                _startsLeft = true;
                return false;
            }

            await start();
            return true;
        }
    }

    /// <summary>Steps begin in this order. A merge comes first: the others then see the new base branch in the same round.</summary>
    private List<RunRecord> InOrder(IReadOnlyList<RunRecord> runs)
    {
        var turns = _projects.Values.Select(p => ReadTurn(p)?.RunId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return [.. runs.OrderBy(r => turns.Contains(r.RunId) ? 0 : r.State == FactoryState.Published ? 1 : 2).ThenBy(r => r.AutoMerge?.WaitingSince ?? DateTimeOffset.MaxValue)];
    }

    /// <summary>By project: tells the next one in the queue whether the one before it was merged in this round.</summary>
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _handOvers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The steps of a round. All begin at the same time, but the next one in the queue for the merge waits
    /// for the decision about the one before it. If that is merged, the next one takes in the new base
    /// branch at once, while the ticket of the first is still being finished.
    /// </summary>
    /// <param name="steps">The runs of this round, the ones whose turn it is first.</param>
    /// <param name="open">All open runs.</param>
    private async Task TakeStepsAsync(List<RunRecord> steps, IReadOnlyList<RunRecord> open, Func<RunRecord, bool> looks, Func<RunRecord, bool, Task> step)
    {
        _handOvers.Clear();
        var before = new Dictionary<string, TaskCompletionSource<bool>>(StringComparer.Ordinal);
        var after = new Dictionary<string, TaskCompletionSource<bool>>(StringComparer.Ordinal);
        List<RunRecord> all = [.. steps];
        foreach (var context in _projects.Values)
        {
            if (ReadTurn(context) is { } turn && steps.Any(r => r.RunId == turn.RunId && looks(r)) && FirstAfter(context, turn.RunId, open) is { } next)
            {
                before[turn.RunId] = after[next.RunId] = _handOvers[context.Name] = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                all.AddRange(steps.Any(r => r.RunId == next.RunId) ? [] : [next]);
            }
        }

        await TogetherAsync(all, async run =>
        {
            if (after.TryGetValue(run.RunId, out var decision))
            {
                await step(run, await decision.Task || looks(run));
                return;
            }

            try
            {
                await step(run, looks(run));
            }
            finally
            {
                before.GetValueOrDefault(run.RunId)?.TrySetResult(false);
            }
        });
    }

    // ------------------------------------------------------------------ looking again soon

    /// <summary>Something changed that others wait for, for example a merge: the next round follows at once and polls.</summary>
    private void LookAgainAtOnce() => Wake(forcePoll: true);

    /// <summary>
    /// True while a run only waits for something that ends soon, above all CI. It is then looked at in every
    /// round instead of every poll. For a limited time, because the host allows only so many requests an
    /// hour, and not at all when few of them are left.
    /// </summary>
    /// <param name="open">All open runs, to see whose turn it is.</param>
    private bool ChangesSoon(RunRecord run, IReadOnlyList<RunRecord> open)
    {
        if (!_projects.TryGetValue(run.Project, out var context) || context.GitHost.IsNearLimit(_time.GetUtcNow()))
        {
            return false;
        }

        if (run is { State: FactoryState.Review, Phase: RunPhase.WaitingForChecks })
        {
            return IsRecent(run.PushedAt);
        }

        if (run is not { State: FactoryState.Published, PullRequestNote: null, AutoMerge: { Verdict: not AutoMergeVerdict.Person } merge })
        {
            return false;
        }

        if (merge.Commit != run.PushedCommit)
        {
            return IsRecent(run.PushedAt);
        }

        if (merge.Waits is [MergeWait.Turn])
        {
            // The one before it went to a person or back to its agent. Nobody has to wait for a poll then.
            return run.LastError is null && BeforeInQueue(context, run, open).Count == 0;
        }

        return merge.Waits.Count > 0
            && merge.Waits.All(w => w is MergeWait.ChecksStarting or MergeWait.ChecksRunning or MergeWait.ChecksMissing or MergeWait.BaseTested or MergeWait.Host or MergeWait.Retry)
            && (IsRecent(run.PushedAt) || IsRecent(merge.RequestedAt)
                || (merge.Waits.Contains(MergeWait.Host) && IsRecent(merge.ChangedAt))
                || (merge.Waits.Contains(MergeWait.BaseTested) && IsRecent(ReadWatch(context)?.Since)));

        bool IsRecent(DateTimeOffset? at) => at is { } time && _time.GetUtcNow() - time < LooksOftenFor;
    }

    /// <summary>Whether the run is looked at every few seconds, for the dashboard.</summary>
    /// <param name="open">All open runs.</param>
    public bool LooksOftenAt(RunRecord run, IReadOnlyList<RunRecord> open) => ChangesSoon(run, open);

    /// <summary>
    /// Between two polls: is what the run waited for at its last look still not there? Then the complete
    /// look, with a dozen requests, would find nothing new.
    /// </summary>
    private async Task<bool> StillWaitsAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        if (run.AutoMerge?.Waits is [MergeWait.Turn])
        {
            return false;
        }

        if (run.AutoMerge is { Waits: [MergeWait.BaseTested] } merge && merge.Commit == run.PushedCommit && ReadWatch(context) is { } watch && (!watch.Merged || merge.UntestedBase is not null))
        {
            return true;
        }

        return await CiStillRunsAsync(run, context, cancellationToken);
    }

    // ------------------------------------------------------------------ run slots

    /// <summary>Run slots in use: active runs, runs that are about to start, and ended runs whose agent could not be stopped yet.</summary>
    public int BusySlots
    {
        get
        {
            lock (_counters)
            {
                return _store.OpenRuns().Count(r => r.State.UsesSlot() || _reserved.Contains(r.RunId)) + _store.LeftoverRuns().Count;
            }
        }
    }

    private int FreeSlots() => _config.Factory.MaxParallelRuns - BusySlots;

    /// <summary>
    /// Takes a free slot for a run that is about to become active, or returns false. Runs ask at the same
    /// time, so asking and taking is one step. <see cref="ReturnReservation"/> has to follow in any case.
    /// </summary>
    private bool TryReserveSlot(RunRecord run)
    {
        lock (_counters)
        {
            return FreeSlots() > 0 && _reserved.Add(run.RunId);
        }
    }

    /// <summary>From here on the state of the run says whether it uses a slot.</summary>
    private void ReturnReservation(RunRecord run)
    {
        lock (_counters)
        {
            _reserved.Remove(run.RunId);
        }
    }

    private bool HasReservation(RunRecord run)
    {
        lock (_counters)
        {
            return _reserved.Contains(run.RunId);
        }
    }

    // ------------------------------------------------------------------ starting tickets

    /// <summary>Starts what the poll decided to start. An error keeps the ticket: the next round goes on with it.</summary>
    private async Task StartClaimsAsync(CancellationToken cancellationToken)
    {
        Claim[] claims = [.. _claims];
        _claims.Clear();
        await TogetherAsync(claims, async claim =>
        {
            try
            {
                await StepAsync(claim.Run, claim.Context, claim.Start, cancellationToken);
            }
            finally
            {
                ReturnReservation(claim.Run);
            }
        });
    }

    /// <summary>A poll that broke off leaves no slot taken. The records of these runs end in the next round, and the tickets are found again.</summary>
    private void DropClaims()
    {
        foreach (var claim in _claims)
        {
            ReturnReservation(claim.Run);
        }

        _claims.Clear();
    }

    // ------------------------------------------------------------------ the clone

    /// <summary>Starting an agent creates a worktree and a branch in the clone.</summary>
    private async Task<RunnerHandle> StartAgentAsync(ProjectContext context, RunnerStartRequest request, CancellationToken cancellationToken)
    {
        using (await _clones.EnterAsync(context.Options.Repository.LocalPath, cancellationToken))
        {
            return await _runner.StartAsync(request, cancellationToken);
        }
    }

    private async Task RemoveAgentAsync(ProjectContext context, RunnerHandle handle, CancellationToken cancellationToken)
    {
        using (await _clones.EnterAsync(context.Options.Repository.LocalPath, cancellationToken))
        {
            await _runner.CleanupAsync(handle, context.Options.Repository.LocalPath, cancellationToken);
        }
    }

    /// <summary>
    /// Fetches with SpecSmelter's token if there is one; SSH clones work without. Runs that ask while another
    /// one fetches share the next fetch: it began after they asked, so it has everything they need.
    /// </summary>
    private async Task FetchAsync(ProjectContext context, CancellationToken cancellationToken)
    {
        var repo = context.Options.Repository;
        var fetches = _fetches.GetOrAdd(repo.LocalPath, _ => new FetchCount());
        var before = Volatile.Read(ref fetches.Started);
        using (await _clones.EnterAsync(repo.LocalPath, cancellationToken))
        {
            if (fetches.Succeeded > before)
            {
                return;
            }

            var number = Interlocked.Increment(ref fetches.Started);
            AccessToken? token = null;
            try
            {
                token = await context.GitHost.GetPushTokenAsync(cancellationToken);
            }
            catch (CredentialException)
            {
            }

            await _git.FetchAsync(repo.LocalPath, repo.Remote, context.GitHost.PushUrl, token, cancellationToken);
            fetches.Succeeded = number;
        }
    }
}
