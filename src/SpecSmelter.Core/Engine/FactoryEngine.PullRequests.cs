using System.Globalization;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Infrastructure;
using SpecSmelter.Core.Runners;

namespace SpecSmelter.Core.Engine;

/// <summary>The time after publishing: follow the pull request, hand red CI and feedback back to the agent, finish the run.</summary>
public sealed partial class FactoryEngine
{
    /// <summary>A person who writes several comments gets this much time after the last one.</summary>
    private static readonly TimeSpan FeedbackQuiet = TimeSpan.FromMinutes(3);

    /// <summary>Starts a plain comment in the conversation that is meant for the agent.</summary>
    public const string AgentCommand = "/agent";

    /// <summary>Fetches with SpecSmelter's token if there is one; SSH clones work without.</summary>
    private async Task FetchAsync(ProjectContext context, CancellationToken cancellationToken)
    {
        AccessToken? token = null;
        try
        {
            token = await context.GitHost.GetPushTokenAsync(cancellationToken);
        }
        catch (CredentialException)
        {
        }

        var repo = context.Options.Repository;
        await _git.FetchAsync(repo.LocalPath, repo.Remote, context.GitHost.PushUrl, token, cancellationToken);
    }

    private async Task PushAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        var token = await context.GitHost.GetPushTokenAsync(cancellationToken);
        await _git.PushAsync(context.Options.Repository.LocalPath, context.GitHost.PushUrl, run.Branch!, token, cancellationToken);
        run.PushedCommit = run.GatedCommit;
        run.PushedAt = _time.GetUtcNow();
        _store.Save(run);
        Record(run.RunId, "push", $"Pushed {run.Branch} to {context.GitHost.PushUrl}.");
    }

    private async Task CheckPullRequestAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        var details = await context.GitHost.GetPullRequestAsync(PullRequestOf(run), cancellationToken);
        switch (details.Status)
        {
            case PullRequestStatus.Merged:
                await FinishMergedAsync(run, context, details.MergeCommit, cancellationToken);
                return;
            case PullRequestStatus.Closed:
                Contradict(run);
                await ToNeedsHumanAsync(run, context, $"The pull request was closed without a merge: {run.PullRequestUrl}", RunPhase.Finished, cancellationToken);
                return;
            case PullRequestStatus.Unknown:
                return;
            default:
                break;
        }

        if (details.HeadCommit.Length > 0 && details.HeadCommit != run.PushedCommit && details.HeadCommit == run.GatedCommit)
        {
            // A push of SpecSmelter that was cut off after the host already had it.
            run.PushedCommit = details.HeadCommit;
            run.PushedAt = _time.GetUtcNow();
            _store.Save(run);
        }

        if (run.PushedCommit is not null && details.HeadCommit.Length > 0 && details.HeadCommit != run.PushedCommit)
        {
            // Either the host does not show the last push yet, or a person works on the branch now.
            // The agent stays out of a person's work.
            if (run.WorktreePath is null || !await _git.ContainsCommitAsync(run.WorktreePath, details.HeadCommit, cancellationToken))
            {
                Note(run, "A person pushed to the branch; SpecSmelter leaves the pull request to people.");
            }

            return;
        }

        var ran = details.Checks.Where(c => c.State is CheckState.Passed or CheckState.Failed).Select(c => c.Name).Except(run.KnownChecks, StringComparer.Ordinal).ToList();
        if (ran.Count > 0)
        {
            run.KnownChecks.AddRange(ran);
            _store.Save(run);
        }

        if (details.ChecksProblem is null && details.Checks.Count > 0 && details.Checks.All(c => c.State != CheckState.Pending)
            && run.PushedAt is { } pushed && _time.GetUtcNow() - pushed >= AutoMergeRules.ChecksAppearWithin)
        {
            var settled = details.Checks.Where(c => c.State is CheckState.Passed or CheckState.Failed).Select(c => c.Name).Distinct(StringComparer.Ordinal).ToList();
            if (!settled.SequenceEqual(run.SettledChecks, StringComparer.Ordinal))
            {
                run.SettledChecks = settled;
                _store.Save(run);
            }
        }

        if (_config.Factory.PullRequestRounds > 0)
        {
            var (reasons, latest) = FindFollowUp(run, context, details);
            if (reasons is not null)
            {
                await StartFollowUpAsync(run, context, reasons, details, latest, cancellationToken);
                return;
            }
        }

        if (context.Options.AutoMerge.Enabled && details.Status == PullRequestStatus.Open)
        {
            await ConsiderAutoMergeAsync(run, context, details, cancellationToken);
        }
    }

    /// <summary>What the agent has to do about the pull request, or null. Pure over the details, so it is cheap at every poll.</summary>
    private (FollowUpReasons? Reasons, DateTimeOffset? Latest) FindFollowUp(RunRecord run, ProjectContext context, PullRequestDetails details)
    {
        // Wait for all checks, so the agent sees every failure at once.
        var failures = details.Checks.Any(c => c.State == CheckState.Pending)
            ? []
            : details.Checks.Where(c => c.State == CheckState.Failed).Select(c => (c.Name, Log: "")).ToList();

        var fresh = details.Feedback
            .Where(f => f.CreatedAt > (run.FeedbackSince ?? DateTimeOffset.MinValue) && context.Trusts(f.Author, f.AuthorHasAccess))
            .ToList();
        var asked = fresh.Any(f => f.Kind != FeedbackKind.Comment || f.Text.TrimStart().StartsWith(AgentCommand, StringComparison.OrdinalIgnoreCase));
        if (asked && _time.GetUtcNow() - fresh.Max(f => f.CreatedAt) < FeedbackQuiet)
        {
            return (null, null);
        }

        var reasons = new FollowUpReasons(details.HasConflicts == true, failures, asked ? fresh : []);
        return reasons.Any ? (reasons, asked ? fresh.Max(f => f.CreatedAt) : null) : (null, null);
    }

    private async Task StartFollowUpAsync(RunRecord run, ProjectContext context, FollowUpReasons reasons, PullRequestDetails details, DateTimeOffset? latestFeedback, CancellationToken cancellationToken)
    {
        if (reasons.Feedback.Count > 0)
        {
            Contradict(run);
        }

        var limit = _config.Factory.PullRequestRounds;
        if (run.PullRequestRound >= limit)
        {
            await ToNeedsHumanAsync(run, context, $"The pull request needs work: {reasons}. No follow-up round is left ({limit} used). Finish and merge it by hand: {run.PullRequestUrl}", RunPhase.Finished, cancellationToken);
            return;
        }

        if (FreeSlots() <= 0)
        {
            Note(run, $"Waits for a free run slot to work on {reasons}.");
            return;
        }

        var failures = new List<(string Name, string Log)>();
        foreach (var (name, known) in reasons.Failures.Take(5))
        {
            var check = details.Checks.FirstOrDefault(c => c.Name == name && c.State == CheckState.Failed);
            failures.Add((name, known.Length > 0 || check is null ? known : await ReadLogAsync(context, check, cancellationToken)));
        }

        var round = run.PullRequestRound + 1;
        await FetchAsync(context, cancellationToken);
        try
        {
            await SendToImplementerAsync(run, context, Briefs.FollowUp(reasons with { Failures = failures }, context.BaseRef, round, limit), cancellationToken);
        }
        catch (RunnerException ex)
        {
            await ToNeedsHumanAsync(run, context, $"The pull request needs work ({reasons}), but the agent cannot continue: {ex.Message}", RunPhase.Finished, cancellationToken);
            return;
        }

        run.PullRequestRound = round;
        run.RepairRound = 0;
        run.ReviewRound = 0;
        run.CurrentReviews = [];
        run.FeedbackSince = latestFeedback ?? run.FeedbackSince;
        run.PullRequestNote = null;

        // Taking in the base branch is no correction of the agent's own work.
        run.FixRounds += reasons.Failures.Count > 0 || reasons.Feedback.Count > 0 ? 1 : 0;
        await MoveAsync(run, context, FactoryState.Running, RunPhase.FollowingUp, $"Follow-up round {round} of {limit}: {reasons}.",
            comment: $"The pull request goes back to the agent (follow-up round {round} of {limit}) because of {reasons}. Gates and review run again afterwards.",
            cancellationToken: cancellationToken);
    }

    private static async Task<string> ReadLogAsync(ProjectContext context, CheckInfo check, CancellationToken cancellationToken)
    {
        string? log = null;
        try
        {
            log = await context.GitHost.GetCheckLogAsync(check, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            log = $"(SpecSmelter could not read the log: {ex.Message})";
        }

        return ScriptGate.Tail(string.IsNullOrWhiteSpace(log) ? $"(no log; see {check.Url ?? "the pull request"})" : log, 80);
    }

    /// <summary>
    /// People may merge or close the pull request while the run is elsewhere: during a follow-up, or
    /// after it went to needs-human. Returns true when that ended the run.
    /// </summary>
    private async Task<bool> FinishedByPeopleAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        var status = await context.GitHost.GetPullRequestStatusAsync(PullRequestOf(run), cancellationToken);
        if (status == PullRequestStatus.Merged)
        {
            await StopAgentsAsync(run, cancellationToken);
            await FinishMergedAsync(run, context, null, cancellationToken);
            return true;
        }

        if (status == PullRequestStatus.Closed && run.State != FactoryState.NeedsHuman)
        {
            await StopAgentsAsync(run, cancellationToken);
            await ToNeedsHumanAsync(run, context, $"The pull request was closed without a merge: {run.PullRequestUrl}", RunPhase.Finished, cancellationToken);
            return true;
        }

        return false;
    }

    private async Task FinishMergedAsync(RunRecord run, ProjectContext context, string? mergeCommit, CancellationToken cancellationToken)
    {
        var automatic = run.AutoMerge is { RequestedCommit: not null, Refused: false };
        if (automatic)
        {
            run.AutoMerge!.Merged = true;
            StartWatchingBase(run, context, mergeCommit);
        }

        await MoveAsync(run, context, FactoryState.Done, RunPhase.Finished, automatic ? "Pull request merged by SpecSmelter." : "Pull request merged.",
            comment: automatic
                ? $"SpecSmelter merged the pull request: {run.PullRequestUrl}. Gates, independent review and CI were green for commit `{run.AutoMerge!.RequestedCommit}`, and every rule for automatic merging passed. The factory is done with this ticket."
                : $"Pull request merged: {run.PullRequestUrl}. The factory is done with this ticket.",
            cancellationToken: cancellationToken);
        context.Health.ConsecutiveFailures = 0;
        _store.SetSetting(FailureKey(context.Name), null);
        await CleanupAsync(run, context, cancellationToken);
    }

    /// <summary>Remembers for the statistics that people disagreed with a "would merge".</summary>
    private static void Contradict(RunRecord run)
    {
        if (run.AutoMerge is { PassedAt: not null })
        {
            run.AutoMerge.Contradicted = true;
        }
    }

    private void Note(RunRecord run, string note)
    {
        if (run.PullRequestNote == note)
        {
            return;
        }

        run.PullRequestNote = note;
        _store.Save(run);
        Record(run.RunId, "pull-request", note);
        _bus.Publish("pull-request", string.Create(CultureInfo.InvariantCulture, $"{run.RunId}: {note}"), run.RunId);
    }
}
