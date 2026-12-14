using SpecSmelter.Core.Domain;

namespace SpecSmelter.Core.Trackers;

/// <summary>
/// The tracker adapter: GitHub Issues or Azure Boards. SpecSmelter is the only writer of factory
/// signals; agents never get tracker access.
/// </summary>
public interface ITracker
{
    string Kind { get; }

    /// <summary>Open tickets that carry the ready signal. Light records: id, title, url, tags.</summary>
    Task<IReadOnlyList<WorkItem>> FindReadyAsync(CancellationToken cancellationToken);

    /// <summary>One ticket with everything the intake check needs: description, parent spec, predecessors, who set the ready signal.</summary>
    Task<WorkItem> GetAsync(string id, CancellationToken cancellationToken);

    /// <summary>Replaces the factory signals on the ticket with the one for <paramref name="state"/> (read, merge, write).</summary>
    Task SetStateAsync(string id, FactoryState state, CancellationToken cancellationToken);

    Task CommentAsync(string id, string markdown, CancellationToken cancellationToken);

    /// <summary>Comments created after <paramref name="since"/>, oldest first.</summary>
    Task<IReadOnlyList<TrackerComment>> GetCommentsAsync(string id, DateTimeOffset since, CancellationToken cancellationToken);
}

/// <summary>The git host adapter: push target and pull requests on GitHub or Azure Repos.</summary>
public interface IGitHost
{
    string Kind { get; }

    /// <summary>HTTPS URL that SpecSmelter pushes to.</summary>
    string PushUrl { get; }

    Task<Infrastructure.AccessToken> GetPushTokenAsync(CancellationToken cancellationToken);

    Task<PullRequestInfo> CreatePullRequestAsync(PullRequestDraft draft, CancellationToken cancellationToken);

    Task PublishPullRequestAsync(PullRequestInfo pullRequest, CancellationToken cancellationToken);

    Task<PullRequestStatus> GetPullRequestStatusAsync(PullRequestInfo pullRequest, CancellationToken cancellationToken);

    Task CommentOnPullRequestAsync(PullRequestInfo pullRequest, string markdown, CancellationToken cancellationToken);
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
