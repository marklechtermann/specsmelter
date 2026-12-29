namespace SpecSmelter.Core.Domain;

/// <summary>
/// The fixed task state machine. Illegal moves are refused in code.
/// <code>
/// ready --intake ok--> claimed --workspace ok--> running
/// ready --intake fails--> needs-info
/// running --script gate PASS--> review
/// running --script gate FAIL, repair round left--> running
/// review --findings, fix round left--> running
/// review --no open findings--> published --merged--> done
/// published --red CI, feedback from people or a conflict, follow-up round left--> running
/// published --the base branch changed the reviewed change--> review
/// running | review --a person merged the pull request during a follow-up--> done
/// any running state --BLOCKED, limit, timeout or budget--> needs-human
/// needs-human --answer forwarded to the agent--> running
/// needs-human --a person accepts the findings of the review--> published
/// needs-info | needs-human --person sets ready again--> ready
/// </code>
/// </summary>
public static class StateMachine
{
    private static readonly Dictionary<FactoryState, FactoryState[]> Allowed = new()
    {
        [FactoryState.Ready] = [FactoryState.Claimed, FactoryState.NeedsInfo, FactoryState.Cancelled],
        [FactoryState.Claimed] = [FactoryState.Running, FactoryState.NeedsHuman, FactoryState.Ready, FactoryState.Cancelled],
        [FactoryState.Running] = [FactoryState.Running, FactoryState.Review, FactoryState.Done, FactoryState.NeedsHuman, FactoryState.Cancelled],
        [FactoryState.Review] = [FactoryState.Running, FactoryState.Published, FactoryState.Done, FactoryState.NeedsHuman, FactoryState.Cancelled],
        [FactoryState.Published] = [FactoryState.Running, FactoryState.Review, FactoryState.Done, FactoryState.NeedsHuman, FactoryState.Cancelled],
        [FactoryState.NeedsInfo] = [FactoryState.Ready, FactoryState.Cancelled],
        [FactoryState.NeedsHuman] = [FactoryState.Ready, FactoryState.Running, FactoryState.Published, FactoryState.Done, FactoryState.Cancelled],
        [FactoryState.Done] = [],
        [FactoryState.Cancelled] = [],
    };

    /// <summary>A released spec only shows how its tickets are doing.</summary>
    private static readonly Dictionary<FactoryState, FactoryState[]> AllowedForSpecs = new()
    {
        [FactoryState.Ready] = [FactoryState.Running],
        [FactoryState.Running] = [FactoryState.NeedsHuman, FactoryState.Done, FactoryState.Cancelled],
        [FactoryState.NeedsHuman] = [FactoryState.Running, FactoryState.Done, FactoryState.Cancelled],
    };

    public static bool CanMove(FactoryState from, FactoryState to) =>
        Allowed.TryGetValue(from, out var targets) && Array.IndexOf(targets, to) >= 0;

    public static void EnsureCanMove(FactoryState from, FactoryState to)
    {
        if (!CanMove(from, to))
        {
            throw new IllegalTransitionException(from, to);
        }
    }

    public static void EnsureSpecCanMove(FactoryState from, FactoryState to)
    {
        if (!AllowedForSpecs.TryGetValue(from, out var targets) || !targets.Contains(to))
        {
            throw new IllegalTransitionException(from, to);
        }
    }

    public static IReadOnlyList<FactoryState> TargetsOf(FactoryState from) =>
        Allowed.TryGetValue(from, out var targets) ? targets : [];

    /// <summary>The tracker signal (tag or label) for a state, or null when the state removes all factory signals.</summary>
    public static string? SignalFor(FactoryState state, Configuration.SignalOptions signals) => state switch
    {
        FactoryState.Ready => signals.Ready,
        FactoryState.Claimed => signals.Claimed,
        FactoryState.Running => signals.Running,
        FactoryState.Review => signals.Review,
        FactoryState.Published => signals.Published,
        FactoryState.NeedsInfo => signals.NeedsInfo,
        FactoryState.NeedsHuman => signals.NeedsHuman,
        _ => null,
    };
}

public sealed class IllegalTransitionException(FactoryState from, FactoryState to)
    : InvalidOperationException($"Illegal state transition {from} -> {to}.")
{
    public FactoryState From { get; } = from;

    public FactoryState To { get; } = to;
}
