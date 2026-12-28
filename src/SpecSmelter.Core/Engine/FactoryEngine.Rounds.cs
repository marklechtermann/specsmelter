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
/// this order only, so nobody waits in a circle: the round, the merges of a project, its clone.
/// Nothing here has to survive a restart: the run records say where every run goes on.
/// </summary>
public sealed partial class FactoryEngine
{
    /// <summary>Runs that take their step at the same time. The next one follows when one is done.</summary>
    private const int MaxParallelSteps = 8;

    /// <summary>After a push or a merge the result comes soon, so the engine looks at every tick, but only for this long.</summary>
    private static readonly TimeSpan LooksOftenFor = TimeSpan.FromMinutes(10);

    /// <summary>One pull request of a project at a time decides whether it is merged or updated next.</summary>
    private readonly KeyedLock _merging = new();

    /// <summary>Git refuses two commands that write to the same clone at the same time.</summary>
    private readonly KeyedLock _clones = new();

    private readonly KeyedLock _askingForChecks = new();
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

    // ------------------------------------------------------------------ looking again soon

    /// <summary>Something changed that others wait for, for example a merge: the next round follows at once and polls.</summary>
    private void LookAgainAtOnce() => Wake(forcePoll: true);

    /// <summary>
    /// True while a run only waits for something that ends soon, above all CI. It is then looked at in every
    /// round instead of every poll. For a limited time, because the host allows only so many requests an hour.
    /// </summary>
    private bool ChangesSoon(RunRecord run)
    {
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

        return merge.Waits.Count > 0
            && merge.Waits.All(w => w is MergeWait.ChecksStarting or MergeWait.ChecksRunning or MergeWait.ChecksMissing or MergeWait.BaseTested or MergeWait.Host or MergeWait.Retry)
            && (IsRecent(run.PushedAt) || IsRecent(merge.RequestedAt) || (merge.Waits.Contains(MergeWait.BaseTested) && IsRecent(WatchOf(run.Project)?.Since)));

        bool IsRecent(DateTimeOffset? at) => at is { } time && _time.GetUtcNow() - time < LooksOftenFor;
    }

    private MergeWatch? WatchOf(string project) => _projects.TryGetValue(project, out var context) ? ReadWatch(context) : null;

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
