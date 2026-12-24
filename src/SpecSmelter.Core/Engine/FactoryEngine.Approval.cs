using Microsoft.Extensions.Logging;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Core.Engine;

/// <summary>
/// The second switch. A project can ask that a person approves the spec before anything starts. The
/// ready signal may come first, for example from the skill that wrote the tickets; it then waits.
/// </summary>
public sealed partial class FactoryEngine
{
    /// <summary>The moment since when nobody else may have changed the text, and the signal that marks it.</summary>
    private sealed record Release(string Signal, DateTimeOffset? At);

    /// <param name="Problem">Why the spec does not count as approved.</param>
    /// <param name="Release">When a person approved the text of the spec. Null when no approval is needed or there is none.</param>
    private sealed record Approval(string? Problem, Release? Release);

    private async Task<Approval> ReadApprovalAsync(ProjectContext context, string specId, IReadOnlyList<string> tags, CancellationToken cancellationToken)
    {
        if (!context.Options.RequireSpecApproval)
        {
            return new Approval(null, null);
        }

        var signal = _config.Signals.SpecApproved;
        var hasSignal = tags.Contains(signal, StringComparer.OrdinalIgnoreCase);
        var setter = hasSignal ? await context.Tracker.FindSignalSetterAsync(specId, signal, cancellationToken) : null;
        var problem = IntakeCheck.ApprovalProblem(specId, hasSignal, setter, context.Options, _config.Signals);
        return new Approval(problem, problem is null ? new Release(signal, setter!.At) : null);
    }

    private async Task<IReadOnlyList<string>> UnreadChangesAsync(ProjectContext context, string what, string id, Release release, CancellationToken cancellationToken) =>
        IntakeCheck.UnreadChanges(what, await context.Tracker.GetTextChangesAsync(id, cancellationToken), release.At, release.Signal, context.Trusts);

    /// <summary>
    /// True when nothing is wrong, but the work cannot start yet. A missing approval needs a person,
    /// so one comment on the spec asks for it; another one follows only when the reason changes.
    /// There is no run yet, so the note about the comment lives in the settings.
    /// </summary>
    private async Task<bool> WaitsAsync(ProjectContext context, string specId, string itemId, IntakeResult intake, CancellationToken cancellationToken)
    {
        if (context.Options.RequireSpecApproval && !_config.Factory.ShadowMode)
        {
            var key = ApprovalAskedKey(context.Name, specId);
            var asked = _store.GetSetting(key);
            if (intake.Approval is null)
            {
                if (asked is not null)
                {
                    _store.SetSetting(key, null);
                }
            }
            else if (intake.OnlyWaiting && asked != intake.Approval)
            {
                await AskForApprovalAsync(context, specId, key, intake.Approval, cancellationToken);
            }
        }

        if (!intake.OnlyWaiting)
        {
            return false;
        }

        context.Health.Waiting.Add($"{itemId}: {intake.WaitingFor}");
        return true;
    }

    private async Task AskForApprovalAsync(ProjectContext context, string specId, string key, string reason, CancellationToken cancellationToken)
    {
        var signal = _config.Signals.SpecApproved;
        var people = context.Options.AuthorizedUsers.Count == 0 ? "A person" : $"One of {string.Join(", ", context.Options.AuthorizedUsers)}";
        var text = NeedsText("The factory is ready to work on this spec and waits for its approval.", [reason], context)
            + $"\n\n{people} has to read the spec and set `{signal}` on it. If the signal is there already, remove it and set it again. The work then starts by itself.";
        try
        {
            await context.Tracker.CommentAsync(specId, $"{TrackerText.CommentPrefix}\n\n{text}", cancellationToken);
            _store.SetSetting(key, reason);
            _bus.Publish("spec", $"{context.Name}: spec {specId} waits for `{signal}`.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Could not ask for the approval of spec {Spec}, trying again at the next poll: {Message}", specId, ex.Message);
        }
    }
}
