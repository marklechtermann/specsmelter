using SpecSmelter.Core.Domain;

namespace SpecSmelter.Core.Trackers;

/// <summary>
/// The tracker adapter: GitHub Issues or Azure Boards. SpecSmelter is the only writer of factory
/// signals; agents never get tracker access.
/// </summary>
public interface ITracker
{
    string Kind { get; }

    /// <summary>Open specs and tickets that carry the ready signal. Light records: id, title, url, tags.</summary>
    Task<IReadOnlyList<WorkItem>> FindReadyAsync(CancellationToken cancellationToken);

    /// <summary>One ticket with everything the intake check needs: description, parent spec, predecessors, who set the ready signal.</summary>
    Task<WorkItem> GetAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// The items linked below this one, in the order of the tracker. Only links count, because setting
    /// one needs rights on the project; anybody may write "Part of #12" into a new issue.
    /// </summary>
    Task<IReadOnlyList<ChildItem>> GetChildrenAsync(string id, CancellationToken cancellationToken);

    /// <summary>Who wrote the title and the text of an item, and when.</summary>
    Task<IReadOnlyList<TextChange>> GetTextChangesAsync(string id, CancellationToken cancellationToken);

    /// <summary>Replaces the factory signals on the ticket with the one for <paramref name="state"/> (read, merge, write).</summary>
    Task SetStateAsync(string id, FactoryState state, CancellationToken cancellationToken);

    Task CommentAsync(string id, string markdown, CancellationToken cancellationToken);

    /// <summary>Comments created after <paramref name="since"/>, oldest first.</summary>
    Task<IReadOnlyList<TrackerComment>> GetCommentsAsync(string id, DateTimeOffset since, CancellationToken cancellationToken);

    /// <summary>Who put a signal on the item most recently, and when, or null when the history does not tell.</summary>
    Task<SignalSetter?> FindSignalSetterAsync(string id, string signal, CancellationToken cancellationToken);

    /// <summary>
    /// The signals that do not exist in the tracker yet. With <paramref name="create"/> they are
    /// created, so people can pick them. Trackers with free tags have none missing.
    /// </summary>
    Task<IReadOnlyList<string>> MissingSignalsAsync(bool create, CancellationToken cancellationToken);
}

/// <summary>The git host adapter: push target and pull requests on GitHub or Azure Repos.</summary>
public interface IGitHost
{
    string Kind { get; }

    /// <summary>HTTPS URL that SpecSmelter pushes to.</summary>
    string PushUrl { get; }

    /// <summary>The host will soon refuse more requests, so SpecSmelter asks at the polls only.</summary>
    bool IsNearLimit(DateTimeOffset now) => false;

    Task<Infrastructure.AccessToken> GetPushTokenAsync(CancellationToken cancellationToken);

    Task<PullRequestInfo> CreatePullRequestAsync(PullRequestDraft draft, CancellationToken cancellationToken);

    Task PublishPullRequestAsync(PullRequestInfo pullRequest, CancellationToken cancellationToken);

    Task<PullRequestStatus> GetPullRequestStatusAsync(PullRequestInfo pullRequest, CancellationToken cancellationToken);

    /// <summary>Returns the address of the comment, or null when the host does not name one.</summary>
    Task<string?> CommentOnPullRequestAsync(PullRequestInfo pullRequest, string markdown, CancellationToken cancellationToken);

    /// <summary>Checks, feedback, conflicts and rules of the pull request, as they are now.</summary>
    Task<PullRequestDetails> GetPullRequestAsync(PullRequestInfo pullRequest, CancellationToken cancellationToken);

    /// <summary>The CI checks of one commit on a branch, for example the tip of the base branch.</summary>
    Task<IReadOnlyList<CheckInfo>> GetCommitChecksAsync(string branch, string commit, CancellationToken cancellationToken);

    /// <summary>
    /// The checks that a new commit should get, from the rules of the branch and from pull requests that
    /// were merged before <paramref name="mergedBefore"/>. <see cref="ExpectedChecks.None"/> if the host cannot tell.
    /// </summary>
    Task<ExpectedChecks> GetExpectedChecksAsync(string branch, DateTimeOffset mergedBefore, CancellationToken cancellationToken);

    /// <summary>The end of a failed check's log, or null when the host does not give one.</summary>
    Task<string?> GetCheckLogAsync(CheckInfo check, CancellationToken cancellationToken);

    /// <summary>
    /// Merges the pull request if its newest commit is still <paramref name="commit"/>. The rules of
    /// the host apply; this never approves and never bypasses a policy.
    /// </summary>
    Task<MergeOutcome> MergePullRequestAsync(PullRequestInfo pullRequest, string commit, string method, CancellationToken cancellationToken);

    /// <summary>Checks that the token reaches the repository. Returns a description or throws.</summary>
    Task<string> VerifyAsync(CancellationToken cancellationToken);

    /// <summary>The login the token belongs to, in the form that <c>authorizedUsers</c> takes.</summary>
    Task<string?> CurrentUserAsync(CancellationToken cancellationToken);
}

/// <summary>
/// An optional board that mirrors the factory state (GitHub Projects). Write-only: the labels stay
/// the source of truth, and a failure here never stops a run.
/// </summary>
public interface IBoardMirror
{
    /// <summary>Short name for logs and the dashboard, for example "octo project #3".</summary>
    string Name { get; }

    /// <summary>Puts the ticket on the board and moves it to the column of <paramref name="state"/>.</summary>
    Task SyncAsync(string workItemId, FactoryState state, CancellationToken cancellationToken);

    /// <summary>Checks that board, field and columns exist and the token reaches them. Returns a description.</summary>
    Task<string> VerifyAsync(CancellationToken cancellationToken);
}

public sealed record PullRequestDraft(string Title, string Body, string SourceBranch, string TargetBranch, string WorkItemId, bool Draft = true);

public sealed class TrackerException(string message) : Exception(message);
