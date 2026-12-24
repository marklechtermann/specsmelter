using Microsoft.Extensions.Logging;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Core.Engine;

/// <summary>
/// Working through a spec. A person sets the ready signal on the spec, and its tickets need none of
/// their own. The engine remembers which tickets the spec had then, starts them one after the other
/// and shows on the spec how it goes.
/// </summary>
public sealed partial class FactoryEngine
{
    private async Task ReleaseSpecAsync(ProjectContext context, WorkItem light, IReadOnlyList<ChildItem> children, CancellationToken cancellationToken)
    {
        WorkItem spec;
        IntakeResult intake;
        try
        {
            spec = await context.Tracker.GetAsync(light.Id, cancellationToken);
            intake = await CheckSpecAsync(context, spec, children, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            context.Health.Waiting.Add($"{light.Id}: cannot read the spec: {ex.Message}");
            return;
        }

        if (_store.ReleaseOf(context.Name, spec.Id) is { ReleasedAt: not null } known && known.ReleasedAt == spec.ReadySetAt)
        {
            // Taken in already; only the signal on the spec could not be written.
            known.WrittenState = null;
            _store.Save(known);
            return;
        }

        // The ready signal stays on the spec until a person approves it.
        if (await WaitsAsync(context, spec.Id, spec.Id, intake, cancellationToken))
        {
            return;
        }

        if (_config.Factory.ShadowMode)
        {
            ReportShadow(context, spec, intake.Ok
                ? "would work through its tickets " + string.Join(", ", children.Where(c => c.IsTicket && !c.IsDone).Select(c => c.Id))
                : "would set needs-info: " + string.Join(" ", intake.Problems));
            return;
        }

        if (!intake.Ok)
        {
            await RejectAsync(context, spec, "The spec is not ready for the factory yet:", intake, cancellationToken);
            return;
        }

        var tickets = new List<SpecTicket>();
        foreach (var child in children.Where(c => c.IsTicket && !c.IsDone))
        {
            var ticket = new SpecTicket { Id = child.Id, Title = child.Title };
            var last = _store.LastRunFor(context.Name, child.Id);
            if (last?.State == FactoryState.NeedsInfo)
            {
                // No agent worked on it yet, so nothing gets lost when it starts again.
                await MoveAsync(last, context, FactoryState.Cancelled, RunPhase.Finished, $"Superseded: the spec {spec.Id} was released again.", cancellationToken: cancellationToken);
            }
            else if (last?.State == FactoryState.Done)
            {
                ticket.Skipped = "merged before";
            }
            else if (last is not null && !last.State.IsTerminal())
            {
                ticket.Started = true;
            }

            tickets.Add(ticket);
        }

        var release = new SpecRelease
        {
            Project = context.Name,
            SpecId = spec.Id,
            Title = spec.Title,
            ReleasedBy = spec.ReadySetBy,
            ReleasedAt = spec.ReadySetAt,
            Tickets = tickets,
        };
        MoveSpec(release, FactoryState.Running,
            $"Released by {spec.ReadySetBy ?? "an unknown person"}. SpecSmelter works through these tickets, one after the other:\n\n{TicketList(release)}\n\n" +
            $"Tickets that are added later do not start by themselves. Set `{_config.Signals.Ready}` on this spec again to take them in, or on one ticket to start only that one. To stop, close this spec.");
        _bus.Publish("spec", $"{context.Name} {spec.Id} \"{spec.Title}\" was released with {tickets.Count(t => t.IsPending)} ticket(s) to start.");
    }

    private async Task<IntakeResult> CheckSpecAsync(ProjectContext context, WorkItem spec, IReadOnlyList<ChildItem> children, CancellationToken cancellationToken)
    {
        var approval = await ReadApprovalAsync(context, spec.Id, spec.Tags, cancellationToken);
        var released = approval.Release ?? new Release(_config.Signals.Ready, spec.ReadySetAt);
        return new IntakeResult(
            [
                .. IntakeCheck.EvaluateSpec(spec, children, context.Options, _config.Signals).Problems,
                .. await UnreadChangesAsync(context, "The spec", spec.Id, released, cancellationToken),
            ],
            approval.Problem);
    }

    /// <summary>Starts what can start of the released specs.</summary>
    private async Task DispatchFromSpecsAsync(ProjectContext context, CancellationToken cancellationToken)
    {
        foreach (var release in _store.OpenReleases(context.Name).Where(r => r.IsOpen))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var ticket in release.Tickets.Where(t => t.IsPending && _store.OpenRunFor(context.Name, t.Id) is not null))
            {
                // A person released the ticket by itself in the meantime.
                ticket.Started = true;
            }

            release.Blocked = false;
            await StartNextTicketAsync(context, release, cancellationToken);
            _store.Save(release);
        }
    }

    private async Task StartNextTicketAsync(ProjectContext context, SpecRelease release, CancellationToken cancellationToken)
    {
        var pending = release.Tickets.Where(t => t.IsPending).ToList();
        if (pending.Count == 0)
        {
            return;
        }

        if (SiblingInTheWay(context, release.SpecId, null) is { } sibling)
        {
            release.Blocked = sibling.State == FactoryState.NeedsHuman;
            WaitFor(sibling.WorkItemId, pending.Count);
            return;
        }

        if (FreeSlots() <= 0)
        {
            context.Health.Waiting.Add($"{release.SpecId}: {pending.Count} ticket(s) wait for a free run slot");
            return;
        }

        WorkItem spec;
        IReadOnlyList<ChildItem> children;
        IntakeResult intake;
        try
        {
            spec = await context.Tracker.GetAsync(release.SpecId, cancellationToken);
            children = await context.Tracker.GetChildrenAsync(release.SpecId, cancellationToken);
            if (ReleasedAgain(spec, release))
            {
                // Released again a moment ago: the next poll takes that in.
                return;
            }

            spec = spec with { ReadySetBy = release.ReleasedBy, ReadySetAt = release.ReleasedAt };
            intake = await CheckSpecAsync(context, spec, children, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            context.Health.Waiting.Add($"{release.SpecId}: cannot read the spec: {ex.Message}");
            return;
        }

        release.SpecClosed = spec.IsDone;
        foreach (var ticket in pending)
        {
            var child = children.FirstOrDefault(c => c.Id == ticket.Id);
            ticket.Skipped = spec.IsDone ? "not started, the spec was closed"
                : child is not { IsTicket: true } ? "not started, it does not belong to this spec any more"
                : child.IsDone ? "closed without a run"
                : null;
        }

        pending.RemoveAll(t => !t.IsPending);
        if (pending.Count == 0)
        {
            return;
        }

        if (await WaitsAsync(context, spec.Id, spec.Id, intake, cancellationToken))
        {
            // A person took the approval back. Nothing new starts until it is there again.
            return;
        }

        if (!intake.Ok)
        {
            // The release does not hold any more. What already runs goes on; a new signal takes in the rest.
            release.State = FactoryState.Cancelled;
            release.WrittenState = release.State;
            release.FinishedAt = _time.GetUtcNow();
            _store.Save(release);
            await RejectAsync(context, spec, "SpecSmelter starts no more tickets of this spec:", intake, cancellationToken);
            return;
        }

        release.Blocked = true;
        foreach (var ticket in pending)
        {
            var result = await TryDispatchAsync(context, ticket.Id, release, cancellationToken);
            ticket.Started = result is DispatchResult.Claimed or DispatchResult.Rejected;
            release.Blocked &= result is DispatchResult.WaitsForOthers or DispatchResult.Rejected;
            if (result == DispatchResult.Claimed)
            {
                if (pending.Count(t => t.IsPending) is > 0 and var rest)
                {
                    WaitFor(ticket.Id, rest);
                }

                return;
            }
        }

        void WaitFor(string ticket, int count) =>
            context.Health.Waiting.Add($"{release.SpecId}: {count} more ticket(s) wait until ticket {ticket} is merged");
    }

    /// <summary>Shows on each released spec how its tickets are doing. Runs in every poll, also while the factory is paused.</summary>
    private async Task UpdateSpecsAsync(ProjectContext context, CancellationToken cancellationToken)
    {
        foreach (var release in _store.OpenReleases(context.Name))
        {
            if (release.IsOpen)
            {
                Reassess(context, release);
            }

            try
            {
                await WriteSpecAsync(context, release, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("Spec {Spec} of {Project} is not up to date: {Message}", release.SpecId, context.Name, ex.Message);
                context.Health.Waiting.Add($"{release.SpecId}: could not update the spec: {ex.Message}");
            }
        }
    }

    private void Reassess(ProjectContext context, SpecRelease release)
    {
        var open = release.Tickets.Where(t => t.Started).Select(t => _store.OpenRunFor(context.Name, t.Id)).OfType<RunRecord>().ToList();
        var pending = release.Tickets.Any(t => t.IsPending);
        if (open.Count == 0 && !pending)
        {
            release.FinishedAt = _time.GetUtcNow();
            MoveSpec(release, release.SpecClosed ? FactoryState.Cancelled : FactoryState.Done, release.SpecClosed
                ? $"The spec was closed, so SpecSmelter starts no more of its tickets:\n\n{TicketList(release)}"
                : $"SpecSmelter is through with the tickets of this release:\n\n{TicketList(release)}\n\nIt does not close the spec. Check the result as a whole, then close it.");
        }
        else if (open.Count > 0 && open.All(r => r.State.WaitsForHuman()) && (!pending || release.Blocked))
        {
            if (release.State != FactoryState.NeedsHuman)
            {
                MoveSpec(release, FactoryState.NeedsHuman,
                    NeedsText("The factory cannot go on with this spec. These tickets need a person; the comments there say why:", open.Select(r => $"{r.WorkItemId}: {OneLine(r.WorkItemTitle)}"), context));
            }
        }
        else if (release.State != FactoryState.Running)
        {
            MoveSpec(release, FactoryState.Running, null);
        }
    }

    /// <summary>Records the new state of the spec; <see cref="WriteSpecAsync"/> brings it to the tracker, again after an outage.</summary>
    private void MoveSpec(SpecRelease release, FactoryState to, string? comment)
    {
        StateMachine.EnsureSpecCanMove(release.State, to);
        release.State = to;
        if (comment is not null)
        {
            var state = StateMachine.SignalFor(to, _config.Signals) ?? to.ToString().ToLowerInvariant();
            release.UnsentComments.Add($"{TrackerText.CommentPrefix} · `{state}`\n\n{comment}");
        }

        _store.Save(release);
    }

    private async Task WriteSpecAsync(ProjectContext context, SpecRelease release, CancellationToken cancellationToken)
    {
        if (release.WrittenState != release.State)
        {
            var spec = await context.Tracker.GetAsync(release.SpecId, cancellationToken);
            if (ReleasedAgain(spec, release))
            {
                // Released again a moment ago: writing now would remove that signal before a poll saw it.
                return;
            }

            await context.Tracker.SetStateAsync(release.SpecId, release.State, cancellationToken);
            release.WrittenState = release.State;
            _store.Save(release);
        }

        while (release.UnsentComments.Count > 0)
        {
            await context.Tracker.CommentAsync(release.SpecId, release.UnsentComments[0], cancellationToken);
            release.UnsentComments.RemoveAt(0);
            _store.Save(release);
        }
    }

    private bool ReleasedAgain(WorkItem spec, SpecRelease release) =>
        spec.HasTag(_config.Signals.Ready) && spec.ReadySetAt != release.ReleasedAt;

    private string TicketList(SpecRelease release) => string.Join('\n', release.Tickets.Select(t =>
    {
        var note = t.Skipped ?? (t.Started ? ResultOf(release.Project, t.Id) : null);
        return $"- {t.Id}: {OneLine(t.Title)}" + (note is null ? "" : $" ({note})");
    }));

    private string ResultOf(string project, string ticket) => _store.LastRunFor(project, ticket)?.State switch
    {
        FactoryState.Done => "merged",
        FactoryState.Cancelled => "cancelled",
        FactoryState.NeedsInfo or FactoryState.NeedsHuman => "waits for a person",
        FactoryState.Published => "pull request is ready",
        _ => "in progress",
    };
}
