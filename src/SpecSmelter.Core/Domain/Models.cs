using System.Text.Json;
using System.Text.Json.Serialization;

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

    /// <summary>The work item type in Azure Boards; empty for GitHub.</summary>
    public string Type { get; init; } = "";

    /// <summary>Closed in the tracker.</summary>
    public bool IsDone { get; init; }

    public WorkItemParent? Parent { get; init; }

    public IReadOnlyList<PredecessorInfo> Predecessors { get; init; } = [];

    /// <summary>Who set the ready signal most recently, if the tracker history tells.</summary>
    public string? ReadySetBy { get; init; }

    public DateTimeOffset? ReadySetAt { get; init; }

    /// <summary>How the ticket is referenced in commits, for example <c>#12</c> or <c>AB#4711</c>.</summary>
    public string CommitReference { get; init; } = "";

    public bool HasTag(string tag) => Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
}

public sealed record WorkItemParent(string Id, string Title, string Url, string Description, IReadOnlyList<string> Tags)
{
    /// <summary>False when the ticket only names the spec in its text, which anybody can write.</summary>
    public bool IsLinked { get; init; } = true;

    public bool HasTag(string tag) => Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
}

public sealed record PredecessorInfo(string Id, string Title, bool IsDone);

/// <summary>An item linked below a spec: a sub-issue, or a child work item. A reference in a text does not count.</summary>
/// <param name="IsTicket">False when the factory cannot work on it: it is in another repository or has another type.</param>
public sealed record ChildItem(string Id, string Title, bool IsDone, bool IsTicket = true);

public sealed record SignalSetter(string By, DateTimeOffset At);

/// <summary>Somebody wrote the title or the text of an item. Creating the item counts too.</summary>
/// <param name="AuthorHasAccess">False when the host says that the author has no rights on the repository.</param>
public sealed record TextChange(string By, DateTimeOffset At, bool AuthorHasAccess = true);

/// <summary>
/// A person set the ready signal on a spec: the factory works through the tickets the spec had at
/// that time. Setting the signal again replaces the record and takes in what is new.
/// </summary>
public sealed class SpecRelease
{
    public required string Project { get; init; }

    public required string SpecId { get; init; }

    public string Title { get; init; } = "";

    public string? ReleasedBy { get; init; }

    public DateTimeOffset? ReleasedAt { get; init; }

    public List<SpecTicket> Tickets { get; init; } = [];

    /// <summary>The state of the spec as a whole: running, needs-human, done or cancelled.</summary>
    public FactoryState State { get; set; } = FactoryState.Ready;

    /// <summary>The state the tracker shows. It differs from <see cref="State"/> until the signal is written.</summary>
    public FactoryState? WrittenState { get; set; }

    /// <summary>No ticket that is left can start before a person helps with another one.</summary>
    public bool Blocked { get; set; }

    /// <summary>A person closed the spec before all its tickets had started.</summary>
    public bool SpecClosed { get; set; }

    public List<string> UnsentComments { get; init; } = [];

    public DateTimeOffset? FinishedAt { get; set; }

    [JsonIgnore]
    public bool IsOpen => FinishedAt is null;
}

public sealed class SpecTicket
{
    public required string Id { get; init; }

    public string Title { get; init; } = "";

    /// <summary>A run took the ticket. From then on the run record tells how it goes.</summary>
    public bool Started { get; set; }

    /// <summary>Why the ticket never starts, for example because it was closed.</summary>
    public string? Skipped { get; set; }

    [JsonIgnore]
    public bool IsPending => !Started && Skipped is null;
}

/// <param name="AuthorHasAccess">False when the host says that the author has no rights on the repository.</param>
public sealed record TrackerComment(string Id, string Author, string Text, DateTimeOffset CreatedAt, bool IsFromFactory, bool AuthorHasAccess = true);

/// <summary>The durable record of one run: one ticket on its way through the state machine.</summary>
public sealed class RunRecord : IJsonOnDeserialized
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

    /// <summary>The reviews of the current round, or of the last one. Empty until the round selects them.</summary>
    public List<ReviewRun> CurrentReviews { get; set; } = [];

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

    /// <summary>What CI does with the draft, or what was red when it went back to the agent.</summary>
    public string? ChecksNote { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    /// <summary>When the agents last got to work: the run timeout counts from here, so waiting for people is free.</summary>
    public DateTimeOffset? WorkingSince { get; set; }

    public DateTimeOffset? PublishedAt { get; set; }

    /// <summary>When the run last went to a needs-* state; tracker comments after this are answers.</summary>
    public DateTimeOffset? WaitingSince { get; set; }

    /// <summary>Set when SpecSmelter starts or messages an agent, until the agent is seen working.</summary>
    public DateTimeOffset? AwaitingTurnSince { get; set; }

    /// <summary>The worktree path that received the brief file.</summary>
    public string? BriefWrittenTo { get; set; }

    /// <summary>The agent process of the headless runner, to find or stop it after a restart.</summary>
    public string? AgentProcess { get; set; }

    /// <summary>How often an agent process was lost in a row (restart, crash) and started again.</summary>
    public int LostTurns { get; set; }

    /// <summary>Threads of this run, of the implementer and of reviews, that the runner still lists as active work.</summary>
    public List<string> OpenThreads { get; set; } = [];

    /// <summary>Threads that could not be stopped. The run keeps its slot until the last one ends.</summary>
    public List<string> LeftoverThreads { get; set; } = [];

    public DateTimeOffset? LeftoverSince { get; set; }

    /// <summary>The agent's provider refused work because of a usage limit; try again at this time.</summary>
    public DateTimeOffset? RetryAt { get; set; }

    public int LimitRetries { get; set; }

    /// <summary>The last message to the implementer, to send it again when a turn was cut off.</summary>
    public string? LastInstruction { get; set; }

    /// <summary>Tokens and cost, as far as the agents report them.</summary>
    public AgentUsage? Usage { get; set; }

    /// <summary>The turn of the implementer whose usage was added last, so no turn counts twice.</summary>
    public string? LastCountedTurn { get; set; }

    /// <summary>The commit the script gate last passed on.</summary>
    public string? GatedCommit { get; set; }

    /// <summary>The commit SpecSmelter pushed last. Agents must build on it, not rewrite it.</summary>
    public string? PushedCommit { get; set; }

    public DateTimeOffset? PushedAt { get; set; }

    /// <summary>Checks that ran on a commit of this pull request. A new commit is not green before they ran on it too.</summary>
    public List<string> KnownChecks { get; set; } = [];

    /// <summary>
    /// The checks of the last commit that had time to register all of them. When they are back on a
    /// newer commit, nobody has to wait for more. A name is in it as often as checks with it ran.
    /// </summary>
    public List<string> SettledChecks { get; set; } = [];

    /// <summary>The ticket and its spec as the intake check saw them. The review judges the change against this text.</summary>
    public WorkItem? Ticket { get; set; }

    /// <summary>All review rounds of this run; <see cref="ReviewRound"/> starts again for each follow-up.</summary>
    public int ReviewsStarted { get; set; }

    /// <summary>The commit the current reviews look at.</summary>
    public string? ReviewCommit { get; set; }

    /// <summary>The change the last round of reviews approved, or whose findings a person accepted, by content (see <c>IGit.ChangeIdAsync</c>).</summary>
    public string? ReviewedChangeId { get; set; }

    /// <summary>What the reviews refused when no round was left, and who accepted it. Null again after an approval.</summary>
    public ReviewRefusal? Refusal { get; set; }

    public List<ReviewNote> Reviews { get; set; } = [];

    /// <summary>The combined verdict of a round whose consequences (comment, publishing, fix round) are not all done yet.</summary>
    public ReviewResult? Verdict { get; set; }

    /// <summary>The verdict is written on the pull request.</summary>
    public bool VerdictPosted { get; set; }

    /// <summary>Where the comment with the verdict is, if the host names it.</summary>
    public string? VerdictUrl { get; set; }

    /// <summary>The ticket says too what the reviews of this round found.</summary>
    public bool VerdictOnTicket { get; set; }

    /// <summary>How many rounds of reviews it took until the pull request was published.</summary>
    public int? ReviewsToPublish { get; set; }

    /// <summary>Rounds in which the implementer had to correct its work after a review, red CI or feedback from people.</summary>
    public int FixRounds { get; set; }

    public List<CriterionProof> Proofs { get; set; } = [];

    /// <summary>Side findings outside the ticket, already posted as a comment.</summary>
    public List<string> Discoveries { get; set; } = [];

    /// <summary>Follow-up rounds after the pull request was published, without those that only resolved a conflict.</summary>
    public int PullRequestRound { get; set; }

    /// <summary>Follow-up rounds that only resolved a conflict with the base branch. Every merge of another pull request can cause one.</summary>
    public int ConflictRound { get; set; }

    /// <summary>The published pull request needs the agent, and no run slot is free. Nobody has to do anything.</summary>
    public bool WaitsForSlot { get; set; }

    /// <summary>Feedback on the pull request up to this time was handed to the agent.</summary>
    public DateTimeOffset? FeedbackSince { get; set; }

    /// <summary>The last reason a published pull request waits for, so people are told once.</summary>
    public string? PullRequestNote { get; set; }

    public AutoMergeRecord? AutoMerge { get; set; }

    /// <summary>The ticket does not show the state of the run yet, because the tracker could not be reached.</summary>
    public bool SignalUnsent { get; set; }

    /// <summary>Comments for the ticket that could not be written yet.</summary>
    public List<string> UnsentComments { get; set; } = [];

    public string Key => $"{Project}:{WorkItemId}";

    /// <summary>Fields of older versions, which knew one review and one leftover thread. Only read, never written.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? OlderFields { get; set; }

    void IJsonOnDeserialized.OnDeserialized()
    {
        if (Older("reviewThreadId") is { } thread && CurrentReviews.Count == 0)
        {
            var note = Reviews.LastOrDefault(r => r.Number == ReviewsStarted);
            CurrentReviews.Add(new ReviewRun
            {
                Name = ReviewRun.General,
                Number = ReviewsStarted,
                ThreadId = thread,
                ThreadLink = Older("reviewThreadLink"),
                WorktreePath = Older("reviewWorktreePath"),
                Process = Older("reviewProcess"),
                AwaitingTurnSince = State == FactoryState.Review ? AwaitingTurnSince : null,
                LimitRetries = State == FactoryState.Review ? LimitRetries : 0,
                RetryAt = State == FactoryState.Review ? RetryAt : null,
                LastCountedTurn = LastCountedTurn,
                Result = Verdict ?? (note is null ? null : new ReviewResult { Verdict = note.Verdict, Summary = note.Summary, NeedsPerson = note.NeedsPerson }),
            });
        }

        if (Older("leftoverThreadId") is { } leftover && LeftoverThreads.Count == 0)
        {
            LeftoverThreads.Add(leftover);
        }

        OlderFields = null;
    }

    private string? Older(string name) =>
        OlderFields is not null && OlderFields.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>One review of a round: an agent with fresh context that looks at the change from one angle.</summary>
public sealed class ReviewRun
{
    /// <summary>The review against the ticket and the spec. It runs in every round.</summary>
    public const string General = "general";

    public required string Name { get; init; }

    /// <summary>Who does this review. Null in records of older versions: then it is the run's review agent.</summary>
    public string? Harness { get; init; }

    public string? Model { get; init; }

    /// <summary>The round, counted over the whole run.</summary>
    public int Number { get; init; }

    /// <summary>How often the agent was started. A lost or limited review starts afresh.</summary>
    public int Attempts { get; set; }

    /// <summary>Null until the review starts, and again when it has to start afresh.</summary>
    public string? ThreadId { get; set; }

    public string? ThreadLink { get; set; }

    public string? WorktreePath { get; set; }

    public string? Process { get; set; }

    /// <summary>Set when the agent is started, until it is seen working.</summary>
    public DateTimeOffset? AwaitingTurnSince { get; set; }

    public int LostTurns { get; set; }

    /// <summary>The provider refused work because of a usage limit; start again at this time.</summary>
    public DateTimeOffset? RetryAt { get; set; }

    public int LimitRetries { get; set; }

    public string? LastCountedTurn { get; set; }

    /// <summary>What the review said. Once it is there, the review is over and is not repeated in this round.</summary>
    public ReviewResult? Result { get; set; }

    [JsonIgnore]
    public bool IsAtWork => ThreadId is not null && Result is null && RetryAt is null;

    [JsonIgnore]
    public bool IsGeneral => Name == General;
}

/// <summary>A change that the reviews refused in the last round. A person may accept the findings, for this change only.</summary>
public sealed class ReviewRefusal
{
    public required string Commit { get; init; }

    /// <summary>The refused change by content.</summary>
    public required string ChangeId { get; init; }

    /// <summary>The round that refused it, counted over the whole run.</summary>
    public int Review { get; init; }

    /// <summary>How often the agent had corrected its work by then.</summary>
    public int FixRounds { get; init; }

    public IReadOnlyList<string> Findings { get; init; } = [];

    /// <summary>Why the signal of a person did not count, so they are told once.</summary>
    public string? Told { get; set; }

    /// <summary>Since when CI is seen running while a person has accepted the findings.</summary>
    public DateTimeOffset? ChecksRunSince { get; set; }

    /// <summary>The decision is written on the pull request.</summary>
    public bool Posted { get; set; }

    /// <summary>Where that comment is, if the host names it.</summary>
    public string? PostedUrl { get; set; }

    public string? AcceptedBy { get; set; }

    public DateTimeOffset? AcceptedAt { get; set; }
}

/// <summary>What one review said, kept so that the next review can check it.</summary>
/// <param name="Number">The round. Reviews of the same round have the same number.</param>
public sealed record ReviewNote(int Number, string? Commit, string Verdict, string Summary, IReadOnlyList<string> Findings, string? NeedsPerson = null, string Name = ReviewRun.General);

/// <summary>Tokens and cost of the agent turns of a run.</summary>
public sealed record AgentUsage(long InputTokens, long CachedInputTokens, long OutputTokens, decimal? CostUsd)
{
    public AgentUsage Add(AgentUsage other) => new(
        InputTokens + other.InputTokens,
        CachedInputTokens + other.CachedInputTokens,
        OutputTokens + other.OutputTokens,
        CostUsd is null && other.CostUsd is null ? null : (CostUsd ?? 0) + (other.CostUsd ?? 0));
}

/// <summary>What the automatic merge decided about a pull request, and what it did.</summary>
public sealed class AutoMergeRecord
{
    public AutoMergeVerdict Verdict { get; set; }

    /// <summary>Why the pull request waits for a person or for a check.</summary>
    public List<string> Reasons { get; set; } = [];

    /// <summary>What a waiting pull request waits for.</summary>
    public List<MergeWait> Waits { get; set; } = [];

    /// <summary>The commit the verdict is about.</summary>
    public string? Commit { get; set; }

    /// <summary>When the verdict or its reasons changed last.</summary>
    public DateTimeOffset? ChangedAt { get; set; }

    /// <summary>Since when no person is needed for the merge. Who waits longest is merged next.</summary>
    public DateTimeOffset? WaitingSince { get; set; }

    /// <summary>When every rule passed for the first time.</summary>
    public DateTimeOffset? PassedAt { get; set; }

    /// <summary>Set when people sent back or closed a pull request that had passed every rule: the rules were wrong.</summary>
    public bool Contradicted { get; set; }

    /// <summary>The reasons people were told last, so the same comment is not written twice.</summary>
    public string? Reported { get; set; }

    public int Comments { get; set; }

    /// <summary>How often SpecSmelter merged the base branch into this pull request.</summary>
    public int BranchUpdates { get; set; }

    /// <summary>
    /// The commit of the base branch that was taken in before its own tests had ended. As long as it is
    /// set, red tests of this pull request may be the fault of the base branch.
    /// </summary>
    public string? UntestedBase { get; set; }

    /// <summary>A commit in the worktree whose gates are red. It goes to the agent as soon as a run slot is free.</summary>
    public string? RedCommit { get; set; }

    public List<RedGate> RedGates { get; set; } = [];

    public string? RequestedCommit { get; set; }

    public DateTimeOffset? RequestedAt { get; set; }

    /// <summary>How often in a row the host did not merge the requested commit, although it may do so at the next try.</summary>
    public int MergeTries { get; set; }

    /// <summary>The host is not asked again before this time. Null: at the next look.</summary>
    public DateTimeOffset? NextTryAt { get; set; }

    /// <summary>The host refused the last request. If the pull request is merged later, a person did it.</summary>
    public bool Refused { get; set; }

    /// <summary>SpecSmelter merged the pull request.</summary>
    public bool Merged { get; set; }
}

/// <summary>What a pull request that is to be merged automatically waits for.</summary>
public enum MergeWait
{
    /// <summary>CI may not have registered all checks of a new commit yet.</summary>
    ChecksStarting,
    ChecksRunning,

    /// <summary>A check that ran on an earlier commit has not come back.</summary>
    ChecksMissing,
    BaseRed,

    /// <summary>CI still tests the base branch after the merge of another pull request.</summary>
    BaseTested,

    /// <summary>Another pull request is brought up to date and merged first.</summary>
    Turn,

    /// <summary>The host has not worked out whether the pull request can be merged.</summary>
    Host,

    /// <summary>The host did not merge at the last try, but may do so at the next one.</summary>
    Retry,
}

public sealed record RedGate(string Name, string Log);

public enum AutoMergeVerdict
{
    /// <summary>Something is still running, for example CI.</summary>
    Waiting,

    /// <summary>A rule says no; a person merges.</summary>
    Person,

    /// <summary>Every rule passed.</summary>
    Passed,
}

public sealed record RunEvent(long Id, string RunId, DateTimeOffset At, string Kind, string Message, FactoryState? From, FactoryState? To);

public sealed record GateResult(string Name, string Command, int ExitCode, bool TimedOut, TimeSpan Duration, string OutputTail, string LogFile)
{
    public bool Passed => ExitCode == 0 && !TimedOut;
}
