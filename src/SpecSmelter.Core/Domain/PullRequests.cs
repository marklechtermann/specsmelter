namespace SpecSmelter.Core.Domain;

public sealed record PullRequestInfo(string Id, int Number, string Url, string Branch);

public enum PullRequestStatus
{
    Open,
    Draft,
    Merged,
    Closed,
    Unknown,
}

/// <summary>A pull request as the host sees it now: checks, feedback from people, conflicts and rules.</summary>
public sealed record PullRequestDetails
{
    public required PullRequestStatus Status { get; init; }

    /// <summary>The newest commit of the source branch.</summary>
    public string HeadCommit { get; init; } = "";

    /// <summary>The commit on the base branch, once merged.</summary>
    public string? MergeCommit { get; init; }

    /// <summary>Null while the host still computes it.</summary>
    public bool? HasConflicts { get; init; }

    public IReadOnlyList<CheckInfo> Checks { get; init; } = [];

    /// <summary>Set when the checks could not be read completely, for example because the token lacks a permission.</summary>
    public string? ChecksProblem { get; init; }

    /// <summary>
    /// The host has not summed up the pull request yet, for example right after a merge into the base
    /// branch. Until then a check that the token cannot read may be running or red.
    /// </summary>
    public bool SummaryPending { get; init; }

    public IReadOnlyList<string> Labels { get; init; } = [];

    /// <summary>What people wrote on the pull request, oldest first. Comments of SpecSmelter are not in it.</summary>
    public IReadOnlyList<PullRequestFeedback> Feedback { get; init; } = [];

    /// <summary>Review threads that nobody resolved yet.</summary>
    public int OpenThreads { get; init; }

    /// <summary>People whose latest review asks for changes.</summary>
    public IReadOnlyList<string> ChangesRequestedBy { get; init; } = [];

    /// <summary>The rules of the base branch ask for an approval that is still missing.</summary>
    public bool ApprovalMissing { get; init; }

    public bool HasLabel(string label) => Labels.Any(l => string.Equals(l, label, StringComparison.OrdinalIgnoreCase));
}

public enum FeedbackKind
{
    /// <summary>A comment in the conversation.</summary>
    Comment,

    /// <summary>A comment on a line or file of the change.</summary>
    ReviewComment,

    /// <summary>A review that asks for changes.</summary>
    ChangeRequest,
}

public sealed record PullRequestFeedback(
    string Author,
    string Text,
    DateTimeOffset CreatedAt,
    FeedbackKind Kind,
    string? File = null,
    int? Line = null,
    bool AuthorHasAccess = true);

public enum CheckState
{
    Pending,
    Passed,

    /// <summary>Ended without testing anything. It blocks nothing, but it is no proof either.</summary>
    Skipped,
    Failed,

    /// <summary>Cancelled or waiting for a person: neither green nor the fault of the change.</summary>
    Stopped,
}

/// <summary>One CI check of a commit.</summary>
/// <param name="Id">How the host finds the log of the check again.</param>
public sealed record CheckInfo(string Id, string Name, CheckState State, string? Url = null, string? Summary = null);

/// <summary>
/// Which checks a new commit should get. Only names: a name is in a list as often as checks with it run.
/// Hosts show a check when it starts, not before, so this is how SpecSmelter knows that one is still to come.
/// </summary>
/// <param name="Required">Checks that the rules of the branch require.</param>
/// <param name="PullRequest">Checks that ran on the pull requests merged last.</param>
/// <param name="Base">Checks that ran on the base branch after those merges.</param>
/// <param name="Merged">How many merged pull requests were looked at.</param>
public sealed record ExpectedChecks(IReadOnlyList<string> Required, IReadOnlyList<string> PullRequest, IReadOnlyList<string> Base, int Merged)
{
    public static ExpectedChecks None { get; } = new([], [], [], 0);

    /// <summary>All names of both lists, each as often as in the list that has it more often.</summary>
    public static List<string> Union(IEnumerable<string> first, IEnumerable<string> second)
    {
        var all = first.ToList();
        foreach (var group in second.GroupBy(n => n, StringComparer.Ordinal))
        {
            all.AddRange(Enumerable.Repeat(group.Key, Math.Max(0, group.Count() - all.Count(n => n == group.Key))));
        }

        return all;
    }
}

/// <summary>What the host did with a merge request of SpecSmelter.</summary>
/// <param name="Refusal">The host's reason when it did not merge.</param>
/// <param name="Kind">What a refusal means for the next step.</param>
public sealed record MergeOutcome(bool Merged, bool Accepted, string? Refusal = null, MergeRefusal Kind = MergeRefusal.Final)
{
    /// <summary>The new commit on the base branch, if the host names it.</summary>
    public string? MergeCommit { get; init; }

    /// <summary>Reads a refusal of GitHub or Azure Repos. With several merges at the same time some of them only come at the wrong moment.</summary>
    public static MergeOutcome Refused(int status, string? message) =>
        new(Merged: false, Accepted: false, $"{status} {message ?? "no reason given"}", status switch
        {
            >= 500 => MergeRefusal.Unknown,
            408 or 409 or 429 => MergeRefusal.NotNow,
            _ when Says(message, "try the merge again") || Says(message, "not mergeable") || Says(message, "rate limit") => MergeRefusal.NotNow,
            _ => MergeRefusal.Final,
        });

    private static bool Says(string? message, string part) => message?.Contains(part, StringComparison.OrdinalIgnoreCase) == true;
}

public enum MergeRefusal
{
    /// <summary>The rules of the host say no. A person decides.</summary>
    Final,

    /// <summary>Nothing was merged, and the next try may work: the base branch just moved, or there were too many requests.</summary>
    NotNow,

    /// <summary>The answer got lost, so the pull request may be merged. The next look at it tells.</summary>
    Unknown,
}
