namespace SpecSmelter.Core.Domain;

/// <summary>
/// The state of one ticket in the factory. Each state except <see cref="Done"/> and
/// <see cref="Cancelled"/> maps to one tag or label in the tracker. Only SpecSmelter
/// writes these states; people set the ready signal and receive needs-info or needs-human.
/// </summary>
public enum FactoryState
{
    Ready,
    Claimed,
    Running,
    Review,
    Published,
    Done,
    NeedsInfo,
    NeedsHuman,
    Cancelled,
}

/// <summary>The finer step inside a state. Shown on the dashboard, never written to the tracker.</summary>
public enum RunPhase
{
    None,
    Intake,
    Preparing,
    Implementing,
    AwaitingAnswer,
    Gating,
    Repairing,
    OpeningPullRequest,

    /// <summary>CI tests the draft pull request; the review starts when it is green.</summary>
    WaitingForChecks,
    Reviewing,
    Fixing,
    Publishing,
    WaitingForMerge,

    /// <summary>The agent's usage limit is reached; the run goes on by itself.</summary>
    WaitingForLimit,

    /// <summary>The implementer works on red CI, feedback or a conflict after publishing.</summary>
    FollowingUp,
    Finished,
}

public static class FactoryStateExtensions
{
    public static bool IsTerminal(this FactoryState state) => state is FactoryState.Done or FactoryState.Cancelled;

    /// <summary>States in which SpecSmelter actively works on the run.</summary>
    public static bool IsActive(this FactoryState state) =>
        state is FactoryState.Claimed or FactoryState.Running or FactoryState.Review;

    /// <summary>States that count against the concurrency limit.</summary>
    public static bool UsesSlot(this FactoryState state) => state.IsActive();

    public static bool WaitsForHuman(this FactoryState state) => state is FactoryState.NeedsHuman or FactoryState.NeedsInfo;
}
