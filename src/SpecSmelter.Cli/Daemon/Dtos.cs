using SpecSmelter.Core.Checks;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Engine;
using SpecSmelter.Core.Storage;

namespace SpecSmelter.Cli.Daemon;

public sealed record HealthDto(string Status, string Version, int Pid, DateTimeOffset StartedAt);

public sealed record AgentDto(string Harness, string? Model);

public sealed record ProjectDto(
    string Name,
    bool Enabled,
    string Tracker,
    string TrackerTarget,
    string TrackerUrl,
    string RepositoryKind,
    string Repository,
    string LocalPath,
    string BaseBranch,
    AgentDto Implement,
    AgentDto Review,
    IReadOnlyList<string> Gates,
    IReadOnlyList<string> Reviews,
    DateTimeOffset? LastPollAt,
    string? LastError,
    int ReadyCount,
    IReadOnlyList<string> Waiting,
    int ConsecutiveFailures,
    bool LanePaused,
    string? Board,
    string AutoMerge,
    string? AutoMergeOff,
    string? SettingsSource,
    string? SettingsWarning,
    string? SettingsProblem);

public sealed record SignalsDto(string Ready, string SpecApproved, string Claimed, string Running, string Review, string Published, string NeedsInfo, string NeedsHuman, string AutoMerge, string Hold, string AcceptFindings);

public sealed record StatusDto(
    string Version,
    int Pid,
    string Host,
    DateTimeOffset StartedAt,
    double UptimeSeconds,
    bool Paused,
    bool ShadowMode,
    string Runner,
    int MaxParallelRuns,
    int MaxParallelReviews,
    int ActiveRuns,
    int PollIntervalSeconds,
    int RepairRounds,
    int ReviewRounds,
    int PullRequestRounds,
    DateTimeOffset? LastTickAt,
    DateTimeOffset? LastPollAt,
    DateTimeOffset NextPollAt,
    long TickCount,
    string ConfigFile,
    string StateDirectory,
    IReadOnlyDictionary<string, int> Counts,
    IReadOnlyList<ProjectDto> Projects,
    SignalsDto Signals,
    IReadOnlyDictionary<string, RunProgress> Progress);

public sealed record RunDetailDto(RunRecord Run, IReadOnlyList<RunEvent> Events, IReadOnlyList<string> Logs);

public sealed record ChecksDto(DateTimeOffset CheckedAt, bool Ok, IReadOnlyList<CheckResult> Results);

public sealed record ActionDto(bool Ok, string Message);

public static class DtoMapper
{
    public static StatusDto Status(FactoryEngine engine, RunStore store, AppPaths paths, TimeProvider time)
    {
        var config = engine.Config;
        var open = store.OpenRuns();
        var counts = Enum.GetValues<FactoryState>().ToDictionary(s => s.ToString(), s => open.Count(r => r.State == s));
        var all = store.CountByState();
        counts[nameof(FactoryState.Done)] = all.GetValueOrDefault(FactoryState.Done);
        counts[nameof(FactoryState.Cancelled)] = all.GetValueOrDefault(FactoryState.Cancelled);

        var now = time.GetUtcNow();
        return new StatusDto(
            AppVersion.Short,
            Environment.ProcessId,
            Environment.MachineName,
            engine.StartedAt,
            (now - engine.StartedAt).TotalSeconds,
            engine.Paused,
            config.Factory.ShadowMode,
            engine.RunnerKind,
            config.Factory.MaxParallelRuns,
            config.Factory.MaxParallelReviews,
            engine.BusySlots,
            config.Factory.PollIntervalSeconds,
            config.Factory.RepairRounds,
            config.Factory.ReviewRounds,
            config.Factory.PullRequestRounds,
            engine.LastTickAt,
            engine.LastPollAt,
            engine.NextPollAt,
            engine.TickCount,
            paths.ConfigFile,
            paths.StateDirectory,
            counts,
            engine.Projects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(Project).ToList(),
            new SignalsDto(config.Signals.Ready, config.Signals.SpecApproved, config.Signals.Claimed, config.Signals.Running,
                config.Signals.Review, config.Signals.Published, config.Signals.NeedsInfo, config.Signals.NeedsHuman, config.Signals.AutoMerge, config.Signals.Hold, config.Signals.AcceptFindings),
            Progress(open, engine));
    }

    private static Dictionary<string, RunProgress> Progress(IReadOnlyList<RunRecord> open, FactoryEngine engine)
    {
        var projects = engine.Projects;
        var progress = new Dictionary<string, RunProgress>(StringComparer.Ordinal);
        foreach (var run in open)
        {
            if (RunProgress.Of(run, projects.FirstOrDefault(p => p.Name == run.Project)?.Options, engine.Config.Signals, engine.Config.Factory.ChecksWaitMinutes > 0) is { } found)
            {
                progress[run.RunId] = found with { LooksOften = engine.LooksOftenAt(run, open) };
            }
        }

        return progress;
    }

    private static ProjectDto Project(ProjectContext context)
    {
        var o = context.Options;
        var (target, url) = o.Tracker.Kind == TrackerKinds.AzureDevOps
            ? ($"{o.Tracker.AzureDevOps.OrganizationUrl}/{o.Tracker.AzureDevOps.Project}", $"{o.Tracker.AzureDevOps.OrganizationUrl}/{Uri.EscapeDataString(o.Tracker.AzureDevOps.Project)}/_boards")
            : ($"{o.Tracker.GitHub.Owner}/{o.Tracker.GitHub.Repo}", $"{o.Tracker.GitHub.WebUrl.TrimEnd('/')}/{o.Tracker.GitHub.Owner}/{o.Tracker.GitHub.Repo}/issues");
        return new ProjectDto(
            o.Name,
            o.Enabled,
            o.Tracker.Kind,
            target,
            url,
            o.Repository.Kind ?? "",
            o.Repository.Name ?? "",
            o.Repository.LocalPath,
            o.Repository.BaseBranch,
            new AgentDto(context.Agents.Implement.Harness, context.Agents.Implement.Model),
            new AgentDto(context.Agents.Review.Harness, context.Agents.Review.Model),
            o.Gates.Select(g => string.IsNullOrWhiteSpace(g.Name) ? g.Run : g.Name).ToList(),
            [ReviewRun.General, .. o.Reviews.Select(r => r.Agent)],
            context.Health.LastPollAt,
            context.Health.LastError,
            context.Health.ReadyCount,
            context.Health.Waiting.ToList(),
            context.Health.ConsecutiveFailures,
            context.Health.LanePaused,
            context.Board?.Name,
            o.AutoMerge.Mode,
            context.Health.AutoMergeOff,
            o.SettingsSource,
            o.SettingsWarning,
            context.Health.SettingsProblem);
    }
}
