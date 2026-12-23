using SpecSmelter.Core.Domain;

namespace SpecSmelter.Core.Engine;

/// <summary>How well the factory works for one project, from its run records.</summary>
public sealed record ProjectMetrics
{
    public required string Project { get; init; }

    /// <summary>Runs in which an agent started.</summary>
    public int Runs { get; init; }

    public int Merged { get; init; }

    public int MergedAutomatically { get; init; }

    /// <summary>Runs that ended without a merge or wait for a person after giving up.</summary>
    public int NotMerged { get; init; }

    public int Open { get; init; }

    /// <summary>Merged runs among those that came to an end.</summary>
    public double? MergeRate { get; init; }

    /// <summary>Published pull requests that needed exactly one review.</summary>
    public double? FirstReviewRate { get; init; }

    public double? ReviewsToPublish { get; init; }

    public double? FollowUpRounds { get; init; }

    public double? HoursToPublish { get; init; }

    public double? HoursToMerge { get; init; }

    public AgentUsage? Usage { get; init; }

    /// <summary>Known cost of all runs divided by the merged ones, so failed runs count.</summary>
    public decimal? CostPerMerge { get; init; }

    /// <summary>Pull requests for which every rule of the automatic merge passed.</summary>
    public int AutoMergePassed { get; init; }

    /// <summary>Of those, the ones that people sent back or closed.</summary>
    public int AutoMergeWrong { get; init; }
}

public static class FactoryMetrics
{
    public static IReadOnlyList<ProjectMetrics> Compute(IEnumerable<RunRecord> runs) =>
        runs.Where(r => r.StartedAt is not null)
            .GroupBy(r => r.Project, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => Project(g.Key, g.ToList()))
            .ToList();

    private static ProjectMetrics Project(string name, IReadOnlyList<RunRecord> runs)
    {
        var merged = runs.Where(r => r.State == FactoryState.Done).ToList();
        var failed = runs.Count(r => r.State == FactoryState.Cancelled || r is { State: FactoryState.NeedsHuman, Phase: RunPhase.Finished });
        var published = runs.Where(r => r.PublishedAt is not null).ToList();
        var usage = runs.Select(r => r.Usage).OfType<AgentUsage>().ToList();
        var total = usage.Count == 0 ? null : usage.Aggregate((a, b) => a.Add(b));
        return new ProjectMetrics
        {
            Project = name,
            Runs = runs.Count,
            Merged = merged.Count,
            MergedAutomatically = merged.Count(r => r.AutoMerge?.Merged == true),
            NotMerged = failed,
            Open = runs.Count - merged.Count - failed,
            MergeRate = merged.Count + failed == 0 ? null : (double)merged.Count / (merged.Count + failed),
            FirstReviewRate = published.Count == 0 ? null : (double)published.Count(r => r.ReviewsToPublish == 1) / published.Count,
            ReviewsToPublish = published.Average(r => (double?)r.ReviewsToPublish),
            FollowUpRounds = published.Average(r => (double?)r.PullRequestRound),
            HoursToPublish = Median(published.Select(r => (r.PublishedAt!.Value - r.CreatedAt).TotalHours)),
            HoursToMerge = Median(merged.Where(r => r.FinishedAt is not null).Select(r => (r.FinishedAt!.Value - r.CreatedAt).TotalHours)),
            Usage = total,
            CostPerMerge = total?.CostUsd is { } cost && merged.Count > 0 ? cost / merged.Count : null,
            AutoMergePassed = runs.Count(r => r.AutoMerge?.PassedAt is not null),
            AutoMergeWrong = runs.Count(r => r.AutoMerge?.Contradicted == true),
        };
    }

    private static double? Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count == 0 ? null
            : sorted.Count % 2 == 1 ? sorted[sorted.Count / 2]
            : (sorted[(sorted.Count / 2) - 1] + sorted[sorted.Count / 2]) / 2;
    }
}
