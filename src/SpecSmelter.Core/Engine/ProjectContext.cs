using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Infrastructure;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Core.Engine;

/// <summary>One configured project with its tracker and git host adapters and its live health.</summary>
public sealed class ProjectContext(ProjectOptions options, ITracker tracker, IGitHost gitHost, AgentOptions agents, IBoardMirror? board = null)
{
    public ProjectOptions Options { get; } = options;

    public ITracker Tracker { get; } = tracker;

    public IGitHost GitHost { get; } = gitHost;

    public AgentOptions Agents { get; } = agents;

    /// <summary>Optional board that mirrors the factory state (GitHub Projects).</summary>
    public IBoardMirror? Board { get; } = board;

    public string Name => Options.Name;

    public ProjectHealth Health { get; } = new();

    public string BaseRef => $"{Options.Repository.Remote}/{Options.Repository.BaseBranch}";

    public static ProjectContext Create(ProjectOptions project, FactoryConfig config, HttpClient http, ICredentialProvider credentials)
    {
        ITracker tracker = project.Tracker.Kind switch
        {
            TrackerKinds.AzureDevOps => new AzureBoardsTracker(project.Tracker.AzureDevOps, config.Signals, http, credentials),
            _ => new GitHubTracker(project.Tracker.GitHub, config.Signals, http, credentials),
        };

        IGitHost host = project.Repository.Kind switch
        {
            RepositoryKinds.AzureRepos => new AzureReposHost(project.Repository.Name ?? project.Name, project.Tracker.AzureDevOps, http, credentials),
            _ => new GitHubHost(project.Repository.Name ?? $"{project.Tracker.GitHub.Owner}/{project.Tracker.GitHub.Repo}", project.Tracker.GitHub, http, credentials),
        };

        var agents = new AgentOptions
        {
            Implement = (project.Agents?.Implement ?? config.Agents.Implement).Clone(),
            Review = (project.Agents?.Review ?? config.Agents.Review).Clone(),
        };

        IBoardMirror? board = project.Tracker.Kind == TrackerKinds.GitHub && project.Tracker.GitHub.Board is { Project: > 0 }
            ? new GitHubBoardMirror(project.Tracker.GitHub, http, credentials)
            : null;

        return new ProjectContext(project, tracker, host, agents, board);
    }
}

/// <summary>What the dashboard shows per project.</summary>
public sealed class ProjectHealth
{
    public DateTimeOffset? LastPollAt { get; set; }

    public string? LastError { get; set; }

    public int ReadyCount { get; set; }

    public List<string> Waiting { get; set; } = [];

    public int ConsecutiveFailures { get; set; }

    public bool LanePaused { get; set; }
}
