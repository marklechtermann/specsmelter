using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Core.Engine;

/// <summary>
/// CI on the draft pull request: the project's own checks are the first key. They run at the same time
/// as the reviews, or before them if the project asks for it. Nothing is published before CI answered.
/// </summary>
public sealed partial class FactoryEngine
{
    private bool WaitsForCi => _config.Factory.ChecksWaitMinutes > 0;

    /// <summary>The phase in which a pushed commit goes on.</summary>
    private RunPhase AfterPush(ProjectContext context) => WaitsForCi && context.Options.CiBeforeReview ? RunPhase.WaitingForChecks : RunPhase.Reviewing;

    /// <summary>For projects that want CI to be green before a review costs anything.</summary>
    private async Task CheckBeforeReviewAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        if (await AskCiAsync(run, context, cancellationToken) is not { } ci)
        {
            return;
        }

        if (ci.Checks.Answer == ChecksAnswer.Red)
        {
            await RepairChecksAsync(run, context, ci.Details, ci.Checks, cancellationToken);
            return;
        }

        run.Phase = RunPhase.Reviewing;
        _store.Save(run);
        Record(run.RunId, "ci", ci.Checks.Answer == ChecksAnswer.Green ? ci.Checks.Text : $"{ci.Checks.Text} The review starts without a result of CI.");
        await AdvanceReviewsAsync(run, context, cancellationToken);
    }

    /// <summary>
    /// The cheap question between two polls: does a check of the pushed commit still run? As long as it
    /// does, nothing else about the pull request has to be read. If the answer is no, or unknown, the
    /// complete look follows.
    /// </summary>
    private static async Task<bool> CiStillRunsAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        if (run.PushedCommit is null)
        {
            return false;
        }

        try
        {
            var checks = await context.GitHost.GetCommitChecksAsync(context.Options.Repository.BaseBranch, run.PushedCommit, cancellationToken);
            return checks.Any(c => c.State == CheckState.Pending);
        }
        catch (TrackerException)
        {
            return false;
        }
    }

    /// <summary>What CI says about the pushed commit. Null while the run has to wait, or when people ended it.</summary>
    private async Task<(DraftChecks Checks, PullRequestDetails Details)?> AskCiAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        var details = await context.GitHost.GetPullRequestAsync(PullRequestOf(run), cancellationToken);
        if (details.Status is PullRequestStatus.Merged or PullRequestStatus.Closed)
        {
            await FinishedByPeopleAsync(run, context, cancellationToken);
            return null;
        }

        var checks = details.Status == PullRequestStatus.Unknown
            ? new DraftChecks(ChecksAnswer.Wait, "The host does not show the pull request right now.")
            : DraftChecks.Decide(run, details, await ExpectedChecksAsync(context, cancellationToken), _time.GetUtcNow(), TimeSpan.FromMinutes(_config.Factory.ChecksWaitMinutes));
        if (details.Status != PullRequestStatus.Unknown && details.HeadCommit == run.PushedCommit)
        {
            NoteChecks(run, details);
        }

        if (checks.Answer == ChecksAnswer.Wait)
        {
            if (run.Phase != RunPhase.WaitingForChecks || run.ChecksNote != checks.Text)
            {
                run.Phase = RunPhase.WaitingForChecks;
                run.ChecksNote = checks.Text;
                _store.Save(run);
                Record(run.RunId, "ci", checks.Text);
            }

            return null;
        }

        if (run.Phase == RunPhase.WaitingForChecks)
        {
            // Nobody worked in the meantime, so it does not count against the run timeout.
            run.WorkingSince = _time.GetUtcNow();
        }

        run.ChecksNote = null;
        return (checks, details);
    }

    /// <summary>Red checks go back to the agent. The count of repair rounds goes on, so this ends.</summary>
    private async Task RepairChecksAsync(RunRecord run, ProjectContext context, PullRequestDetails details, DraftChecks checks, CancellationToken cancellationToken)
    {
        var failures = await ReadFailuresAsync(context, details, cancellationToken);
        run.ChecksNote = $"Red: {checks.Text}.";
        await RepairOrEscalateAsync(run, context, Briefs.RedChecks(failures, run.RepairRound + 1, _config.Factory.RepairRounds),
            $"CI is red ({checks.Text}): {run.PullRequestUrl}", cancellationToken);
    }

    /// <summary>What is red on the reviewed commit already, so that the agent gets it together with the findings.</summary>
    private async Task<IReadOnlyList<(string Name, string Log)>> FailuresSoFarAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        if (!WaitsForCi)
        {
            return [];
        }

        var details = await context.GitHost.GetPullRequestAsync(PullRequestOf(run), cancellationToken);
        return details.HeadCommit == run.PushedCommit ? await ReadFailuresAsync(context, details, cancellationToken) : [];
    }

    private static async Task<IReadOnlyList<(string Name, string Log)>> ReadFailuresAsync(ProjectContext context, PullRequestDetails details, CancellationToken cancellationToken)
    {
        var failures = new List<(string Name, string Log)>();
        foreach (var check in details.Checks.Where(c => c.State == CheckState.Failed).Take(5))
        {
            failures.Add((check.Name, await ReadLogAsync(context, check, cancellationToken)));
        }

        return failures;
    }

    /// <summary>Remembers which checks this pull request has, to know after the next push what to wait for.</summary>
    private void NoteChecks(RunRecord run, PullRequestDetails details)
    {
        var ran = details.Checks.Where(c => c.State is CheckState.Passed or CheckState.Failed).Select(c => c.Name).Except(run.KnownChecks, StringComparer.Ordinal).ToList();
        if (ran.Count > 0)
        {
            run.KnownChecks.AddRange(ran);
            _store.Save(run);
        }

        if (details.ChecksProblem is null && details.Checks.Count > 0 && details.Checks.All(c => c.State != CheckState.Pending)
            && run.PushedAt is { } pushed && _time.GetUtcNow() - pushed >= AutoMergeRules.ChecksAppearWithin)
        {
            var settled = details.Checks.Where(c => c.State is CheckState.Passed or CheckState.Failed).Select(c => c.Name).Order(StringComparer.Ordinal).ToList();
            if (!settled.SequenceEqual(run.SettledChecks, StringComparer.Ordinal))
            {
                run.SettledChecks = settled;
                _store.Save(run);
            }
        }
    }
}
