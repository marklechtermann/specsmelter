using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;

namespace SpecSmelter.Core.Runners;

/// <summary>
/// The runner interface: where and how an agent run happens. T3 Code threads by default, a headless
/// agent CLI as the fallback. Isolation backends (containers, pods) fit behind the same interface.
/// </summary>
public interface IRunner
{
    string Kind { get; }

    /// <summary>Checks that the runner can work in this repository (for T3: the project is registered).</summary>
    Task PrepareAsync(string repositoryPath, CancellationToken cancellationToken);

    Task<RunnerHandle> StartAsync(RunnerStartRequest request, CancellationToken cancellationToken);

    Task<RunnerStatus> GetStatusAsync(RunnerHandle handle, CancellationToken cancellationToken);

    /// <summary>
    /// Sends a follow-up: an answer to a question, a gate log to repair, review findings to fix.
    /// Works after a restart too, so the request carries everything a new process needs.
    /// </summary>
    Task<RunnerHandle> SendAsync(RunnerHandle handle, RunnerFollowUp followUp, CancellationToken cancellationToken);

    /// <summary>Stops the agent. Returns false when the runner cannot stop it and it may keep working.</summary>
    Task<bool> StopAsync(RunnerHandle handle, CancellationToken cancellationToken);

    /// <summary>Nobody has to look at this agent any more: takes it out of the runner's list of active work. Its history stays, and a new message brings it back.</summary>
    Task SettleAsync(RunnerHandle handle, CancellationToken cancellationToken);

    /// <summary>Frees what the runner created for the run. Never touches the branch.</summary>
    Task CleanupAsync(RunnerHandle handle, string repositoryPath, CancellationToken cancellationToken);
}

public enum AgentRole
{
    Implement,
    Review,
}

public sealed record RunnerStartRequest
{
    public required string RunId { get; init; }

    public required AgentRole Role { get; init; }

    /// <summary>Tells the reviews of one run apart; null for the implementer and the general review.</summary>
    public string? ReviewName { get; init; }

    public required string Title { get; init; }

    public required string Prompt { get; init; }

    public required string RepositoryPath { get; init; }

    /// <summary>Branch, tag or commit the new worktree starts from.</summary>
    public required string StartPoint { get; init; }

    /// <summary>Branch the new worktree works on.</summary>
    public required string Branch { get; init; }

    /// <summary>Where a runner that creates its own worktree puts it.</summary>
    public required string WorktreePath { get; init; }

    public required string HarnessName { get; init; }

    public required HarnessDefinition Harness { get; init; }

    public string? Model { get; init; }

    /// <summary>Directory for runner logs of this run.</summary>
    public required string LogDirectory { get; init; }
}

/// <summary>What SpecSmelter stores to find a run again, also after a restart.</summary>
/// <param name="Process">The agent process, if the runner starts one itself.</param>
public sealed record RunnerHandle(string Kind, string Id, string? WorktreePath, string? Link, string? Process = null);

public sealed record RunnerFollowUp
{
    public required string Message { get; init; }

    public required HarnessDefinition Harness { get; init; }

    public string? Model { get; init; }

    public required string LogDirectory { get; init; }
}

public enum RunnerActivity
{
    Running,
    WaitingForInput,
    Finished,
    Failed,

    /// <summary>The agent process is gone without a result, for example after a restart of the machine.</summary>
    Lost,
    Unknown,
}

public sealed record RunnerStatus(RunnerActivity Activity, string? WorktreePath = null, string? LastMessage = null, string? Error = null, string? Link = null)
{
    /// <summary>What the last turn used, if the agent reports it.</summary>
    public AgentUsage? Usage { get; init; }

    /// <summary>Names the turn that <see cref="Usage"/> belongs to.</summary>
    public string? Turn { get; init; }
}

public sealed class RunnerException(string message) : Exception(message);
