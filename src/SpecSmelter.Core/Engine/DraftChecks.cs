using System.Globalization;
using SpecSmelter.Core.Domain;

namespace SpecSmelter.Core.Engine;

public enum ChecksAnswer
{
    Wait,
    Green,

    /// <summary>The change goes back to the agent.</summary>
    Red,

    /// <summary>CI says nothing about this commit. The run goes on anyway; a merge without a person still needs green checks.</summary>
    Unknown,
}

/// <summary>What CI says about the commit of a draft pull request. Plain rules, no model takes part.</summary>
/// <param name="Text">What is waited for, what is red, or why there is no result. For people.</param>
public sealed record DraftChecks(ChecksAnswer Answer, string Text)
{
    /// <param name="expected">What ran on earlier pull requests, and what the branch rules require.</param>
    /// <param name="limit">After this time the run does not wait any longer.</param>
    public static DraftChecks Decide(RunRecord run, PullRequestDetails pr, ExpectedChecks expected, DateTimeOffset now, TimeSpan limit)
    {
        var age = run.PushedAt is { } pushed ? now - pushed : TimeSpan.MaxValue;

        // The host may still show the commit before the push. Its checks say nothing about this one.
        var current = string.Equals(pr.HeadCommit, run.PushedCommit, StringComparison.OrdinalIgnoreCase);
        var checks = current ? pr.Checks : [];

        // All failures go to the agent at once, so nothing is decided before every check has ended.
        var names = ExpectedChecks.Union(run.SettledChecks.Count > 0 ? run.SettledChecks : expected.PullRequest, expected.Required);
        var hasNoCi = names.Count == 0 && expected.Merged > 0 && checks.Count == 0;
        if (!hasNoCi && age < limit && age < AutoMergeRules.ChecksAppearWithin && !AutoMergeRules.AllStarted(names, checks))
        {
            return new(ChecksAnswer.Wait, "CI gets up to two minutes to start its tests.");
        }

        if (checks.Any(c => c.State == CheckState.Pending))
        {
            return age < limit
                ? new(ChecksAnswer.Wait, $"CI is still running: {Names(CheckState.Pending)}.")
                : new(ChecksAnswer.Unknown, string.Create(CultureInfo.InvariantCulture, $"CI did not end within {limit.TotalMinutes:0} minutes ({Names(CheckState.Pending)})."));
        }

        if (current && pr.SummaryPending && checks.All(c => c.State is CheckState.Passed or CheckState.Skipped))
        {
            return new(age < limit ? ChecksAnswer.Wait : ChecksAnswer.Unknown, "The host has not summed up the checks of the pull request yet.");
        }

        return checks.Any(c => c.State == CheckState.Failed) ? new(ChecksAnswer.Red, Names(CheckState.Failed))
            : pr.ChecksProblem is not null ? new(ChecksAnswer.Unknown, pr.ChecksProblem)
            : hasNoCi ? new(ChecksAnswer.Unknown, "Earlier pull requests of this repository had no CI checks.")
            : checks.Count == 0 ? new(ChecksAnswer.Unknown, "No CI check started. If your workflows skip draft pull requests, let them run on drafts too.")
            : checks.All(c => c.State == CheckState.Skipped) ? new(ChecksAnswer.Unknown, "CI skipped every check. If your workflows skip draft pull requests, let them run on drafts too.")
            : checks.Any(c => c.State == CheckState.Stopped) ? new(ChecksAnswer.Unknown, $"CI was cancelled or waits for a person: {Names(CheckState.Stopped)}.")
            : new(ChecksAnswer.Green, $"CI is green: {Names(CheckState.Passed)}.");

        string Names(CheckState state) => string.Join(", ", checks.Where(c => c.State == state).Select(c => c.Name).Distinct(StringComparer.Ordinal));
    }
}
