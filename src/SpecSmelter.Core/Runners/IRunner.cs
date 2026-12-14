using SpecSmelter.Core.Configuration;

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

    /// <summary>Sends a follow-up: an answer to a question, a gate log to repair, review findings to fix.</summary>
    Task SendAsync(RunnerHandle handle, string message, CancellationToken cancellationToken);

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
public sealed record RunnerHandle(string Kind, string Id, string? WorktreePath, string? Link);

public enum RunnerActivity
{
    Running,
    WaitingForInput,
    Finished,
    Failed,
    Unknown,
}

public sealed record RunnerStatus(RunnerActivity Activity, string? WorktreePath = null, string? LastMessage = null, string? Error = null, string? Link = null);

public sealed class RunnerException(string message) : Exception(message);
