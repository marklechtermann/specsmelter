namespace SpecSmelter.Core.Domain;

/// <summary>A ticket as SpecSmelter sees it, read from GitHub Issues or Azure Boards.</summary>
public sealed record WorkItem
{
    public required string Id { get; init; }

    public required string Title { get; init; }

    public required string Url { get; init; }

    public string Description { get; init; } = "";

    public IReadOnlyList<string> Tags { get; init; } = [];

    public string State { get; init; } = "";

    public WorkItemParent? Parent { get; init; }

    public IReadOnlyList<PredecessorInfo> Predecessors { get; init; } = [];

    /// <summary>Who set the ready signal most recently, if the tracker history tells.</summary>
    public string? ReadySetBy { get; init; }

    /// <summary>How the ticket is referenced in commits, for example <c>#12</c> or <c>AB#4711</c>.</summary>
    public string CommitReference { get; init; } = "";

    public bool HasTag(string tag) => Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
}

public sealed record WorkItemParent(string Id, string Title, string Url, string Description, IReadOnlyList<string> Tags)
{
    public bool HasTag(string tag) => Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
}

public sealed record PredecessorInfo(string Id, string Title, bool IsDone);

public sealed record TrackerComment(string Id, string Author, string Text, DateTimeOffset CreatedAt, bool IsFromFactory);

public sealed record PullRequestInfo(string Id, int Number, string Url, string Branch);

public enum PullRequestStatus
{
    Open,
    Draft,
    Merged,
    Closed,
    Unknown,
}

/// <summary>The durable record of one run: one ticket on its way through the state machine.</summary>
public sealed class RunRecord
{
    public required string RunId { get; init; }

    public required string Project { get; init; }

    public required string WorkItemId { get; init; }

    public string WorkItemTitle { get; set; } = "";

    public string WorkItemUrl { get; set; } = "";

    public string? ParentId { get; set; }

    public FactoryState State { get; set; } = FactoryState.Ready;

    public RunPhase Phase { get; set; } = RunPhase.None;

    public int RepairRound { get; set; }

    public int ReviewRound { get; set; }

    public string? Branch { get; set; }

    public string? WorktreePath { get; set; }

    public string? Runner { get; set; }

    public string? ThreadId { get; set; }

    public string? ThreadLink { get; set; }

    public string? ReviewThreadId { get; set; }

    public string? ReviewThreadLink { get; set; }

    public string? ReviewWorktreePath { get; set; }

    public string? Harness { get; set; }

    public string? Model { get; set; }

    public string? ReviewHarness { get; set; }

    public string? ReviewModel { get; set; }

    public string? PullRequestUrl { get; set; }

    public int? PullRequestNumber { get; set; }

    public string? PullRequestId { get; set; }

    /// <summary>The open question or the reason a human is needed.</summary>
    public string? Question { get; set; }

    public string? Summary { get; set; }

    public string? LastError { get; set; }

    public string? GateSummary { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    /// <summary>When the run last went to a needs-* state; tracker comments after this are answers.</summary>
    public DateTimeOffset? WaitingSince { get; set; }

    /// <summary>Set when SpecSmelter starts or messages an agent, until the agent is seen working.</summary>
    public DateTimeOffset? AwaitingTurnSince { get; set; }

    /// <summary>The worktree path that received the brief file.</summary>
    public string? BriefWrittenTo { get; set; }

    public string Key => $"{Project}:{WorkItemId}";
}

public sealed record RunEvent(long Id, string RunId, DateTimeOffset At, string Kind, string Message, FactoryState? From, FactoryState? To);

public sealed record GateResult(string Name, string Command, int ExitCode, bool TimedOut, TimeSpan Duration, string OutputTail, string LogFile)
{
    public bool Passed => ExitCode == 0 && !TimedOut;
}
