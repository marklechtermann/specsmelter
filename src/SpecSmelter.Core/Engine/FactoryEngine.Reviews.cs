using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Runners;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Core.Engine;

/// <summary>
/// The second key: a round of independent reviews. Which reviews belong to a round and what their
/// verdicts add up to is decided here, in plain code. The round ends when every review has a result.
/// </summary>
public sealed partial class FactoryEngine
{
    /// <summary>One step of the current round: look at the reviews at work, start the ones that wait, act when all are done.</summary>
    private async Task AdvanceReviewsAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        if (run.CurrentReviews.Count == 0)
        {
            await SelectReviewsAsync(run, context, cancellationToken);
            if (run.State != FactoryState.Review)
            {
                return;
            }
        }

        foreach (var review in run.CurrentReviews.Where(r => r.IsAtWork).ToList())
        {
            await WatchReviewAsync(run, context, review, cancellationToken);
            if (run.State != FactoryState.Review)
            {
                return;
            }
        }

        if (run.CurrentReviews.All(r => r.Result is not null))
        {
            await CompleteRoundAsync(run, context, cancellationToken);
            return;
        }

        await StartWaitingReviewsAsync(run, context, cancellationToken);
    }

    /// <summary>The general review, and every review of the project whose paths match the complete change.</summary>
    private async Task SelectReviewsAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        var named = context.Options.Reviews;
        if (named.Count > 0)
        {
            var changed = await _git.ChangedFilesAsync(run.WorktreePath!, context.BaseRef, cancellationToken);
            named = [.. named.Where(r => r.Paths.Count == 0 || DiffScope.Violations(changed, r.Paths).Count > 0)];
        }

        foreach (var review in named)
        {
            if (!await _git.HasFileAsync(context.Options.Repository.LocalPath, context.BaseRef, review.Skill, cancellationToken))
            {
                await ToNeedsHumanAsync(run, context,
                    $"The review `{review.Name}` cannot run: `{review.Skill}` is no file on the base branch. Add the skill there, or correct `reviews` in the settings of the project.",
                    RunPhase.Finished, cancellationToken);
                return;
            }
        }

        var agent = context.Agents.Review;
        var number = Math.Max(run.ReviewsStarted, run.ReviewRound) + 1;
        run.CurrentReviews =
        [
            new ReviewRun { Name = ReviewRun.General, Number = number },
            .. named.Select(r => new ReviewRun { Name = r.Name, Skill = r.Skill, Number = number }),
        ];
        run.ReviewsStarted = number;
        run.ReviewCommit = run.GatedCommit;
        run.ReviewHarness = agent.Harness;
        run.ReviewModel = agent.Model ?? _config.ResolveHarness(agent.Harness).DefaultModel;
        run.Phase = RunPhase.Reviewing;
        _store.Save(run);
        if (context.Options.Reviews.Count > 0)
        {
            var skipped = context.Options.Reviews.Select(r => r.Name).Except(named.Select(r => r.Name), StringComparer.Ordinal).ToList();
            _store.AddEvent(run.RunId, "review", $"Round {number}: {Names(run)}." + (skipped.Count == 0 ? "" : $" The change touches no path of {string.Join(", ", skipped)}."));
        }
    }

    /// <summary>
    /// Starts reviews up to the limit. While one of them waits for a usage limit, no other starts: all
    /// use the same agent and would only run into the same limit.
    /// </summary>
    private async Task StartWaitingReviewsAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var atWork = run.CurrentReviews.Count(r => r.IsAtWork);
        if (run.CurrentReviews.Where(r => r.Result is null).Max(r => r.RetryAt) is { } retryAt && retryAt > now)
        {
            if (atWork == 0)
            {
                run.RetryAt = retryAt;
                run.Phase = RunPhase.WaitingForLimit;
                _store.Save(run);
            }

            return;
        }

        foreach (var review in run.CurrentReviews.Where(r => r.Result is null && !r.IsAtWork).ToList())
        {
            if (atWork >= _config.Factory.MaxParallelReviews)
            {
                return;
            }

            await StartReviewAsync(run, context, review, cancellationToken);
            atWork++;
        }
    }

    private async Task StartReviewAsync(RunRecord run, ProjectContext context, ReviewRun review, CancellationToken cancellationToken)
    {
        // What an interrupted attempt left behind: a review has no state worth keeping.
        await CleanupReviewAsync(run, context, review, cancellationToken);
        var item = await context.Tracker.GetAsync(run.WorkItemId, cancellationToken);
        var attempt = review.Attempts + 1;

        // Every start gets its own branch and folder. A review name has no dot, so nothing collides.
        var label = string.Create(CultureInfo.InvariantCulture, $"{review.Number}{(review.IsGeneral ? "" : "-" + review.Name)}{(attempt > 1 ? $".{attempt}" : "")}");

        // The review judges against the text that passed the intake check, not against a later edit.
        var brief = Briefs.Review(run, run.Ticket ?? item, context.Options, _config.Factory, context.BaseRef, review);
        var runDirectory = _paths.RunDirectory(run.RunId);
        await File.WriteAllTextAsync(Path.Combine(runDirectory, $"review-brief-{label}.md"), brief, cancellationToken);

        var handle = await _runner.StartAsync(
            new RunnerStartRequest
            {
                RunId = run.RunId,
                Role = AgentRole.Review,
                ReviewName = review.IsGeneral ? null : review.Name,
                Title = $"Review {context.Name} {item.CommitReference} round {review.Number}" + (review.IsGeneral ? "" : $": {review.Name}"),
                Prompt = brief,
                RepositoryPath = context.Options.Repository.LocalPath,
                StartPoint = run.Branch!,
                Branch = $"{run.Branch}-review-{label}",
                WorktreePath = Path.Combine(_paths.WorktreeDirectory, run.RunId, $"review-{label}"),
                HarnessName = run.ReviewHarness!,
                Harness = _config.ResolveHarness(run.ReviewHarness!),
                Model = run.ReviewModel,
                LogDirectory = runDirectory,
            },
            cancellationToken);

        var now = _time.GetUtcNow();
        if (review.RetryAt is not null)
        {
            // Waiting for the provider does not count against the run timeout.
            run.WorkingSince = now;
        }

        review.Attempts = attempt;
        review.ThreadId = handle.Id;
        review.ThreadLink = handle.Link;
        review.WorktreePath = handle.WorktreePath;
        review.Process = handle.Process;
        review.RetryAt = null;
        review.AwaitingTurnSince = now;
        run.Phase = RunPhase.Reviewing;
        _store.Save(run);
        _store.AddEvent(run.RunId, "review", $"{Title(review)} started with {run.ReviewHarness}{ModelSuffix(run.ReviewModel)}.");
        _bus.Publish("review", $"{run.RunId}: {Title(review).ToLowerInvariant()} started with {run.ReviewHarness}.", run.RunId);
    }

    /// <summary>Looks at one review at work. Its result is kept until the others are done too.</summary>
    private async Task WatchReviewAsync(RunRecord run, ProjectContext context, ReviewRun review, CancellationToken cancellationToken)
    {
        var status = await _runner.GetStatusAsync(ReviewHandle(run, review), cancellationToken);
        review.WorktreePath = status.WorktreePath ?? review.WorktreePath;
        review.ThreadLink = status.Link ?? review.ThreadLink;
        CountUsage(run, review, status);
        var name = review.IsGeneral ? "The review" : $"The review `{review.Name}`";
        switch (status.Activity)
        {
            case RunnerActivity.Running:
                review.AwaitingTurnSince = null;
                _store.Save(run);
                return;
            case RunnerActivity.Unknown:
                return;
            case RunnerActivity.WaitingForInput:
                await GiveUpAsync($"{name} asks: " + (status.LastMessage ?? "(see the thread)"));
                return;
            case RunnerActivity.Lost:
                await RestartLostReviewAsync(run, context, review, status, cancellationToken);
                return;
            case RunnerActivity.Failed:
                if (!WithinTurnGrace(review.AwaitingTurnSince) && !await WaitForLimitAsync(run, context, review, status, cancellationToken))
                {
                    await GiveUpAsync($"{name} failed: " + (status.Error ?? "unknown error"));
                }

                return;
            default:
                break;
        }

        var result = review.WorktreePath is null ? null : ResultFiles.ReadReviewResult(review.WorktreePath);
        if (result is null)
        {
            if (!WithinTurnGrace(review.AwaitingTurnSince) && !await WaitForLimitAsync(run, context, review, status, cancellationToken))
            {
                await GiveUpAsync($"{name} ended without `{ReviewResult.RelativePath}`.");
            }

            return;
        }

        review.Result = result;
        review.AwaitingTurnSince = null;
        _store.Save(run);
        _store.AddEvent(run.RunId, "review", $"{Title(review)}: {result.Verdict}, {result.Findings.Count} finding(s), {result.BlockingFindings.Count} blocking.");

        async Task GiveUpAsync(string reason) =>
            await ToNeedsHumanAsync(run, context, reason + await StopOtherReviewsAsync(run, context, review, cancellationToken), RunPhase.Finished, cancellationToken);
    }

    private async Task CompleteRoundAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        run.ReviewRound++;
        run.Reviews.AddRange(run.CurrentReviews.Select(r => new ReviewNote(
            r.Number, run.ReviewCommit, r.Result!.Verdict, Shorten(r.Result.Summary) ?? "", r.Result.Findings.Select(f => f.ToString()).ToList(), r.Result.NeedsPerson, r.Name)));
        run.Verdict = ReviewResult.Combine([.. run.CurrentReviews.Select(r => (r.Name, r.Result!))]);
        run.VerdictPosted = false;
        _store.Save(run);
        await ApplyVerdictAsync(run, context, run.Verdict, cancellationToken);
    }

    // ------------------------------------------------------------------ interruptions of one review

    private async Task RestartLostReviewAsync(RunRecord run, ProjectContext context, ReviewRun review, RunnerStatus status, CancellationToken cancellationToken)
    {
        if (++review.LostTurns > MaxLostTurns)
        {
            var stopped = await StopOtherReviewsAsync(run, context, review, cancellationToken);
            await ToNeedsHumanAsync(run, context, $"{Title(review)}: the agent was lost {MaxLostTurns} times in a row. {status.Error}{stopped}", RunPhase.AwaitingAnswer, cancellationToken);
            return;
        }

        // It starts afresh with the next free place; the other reviews go on.
        run.WorkingSince = _time.GetUtcNow();
        await CleanupReviewAsync(run, context, review, cancellationToken);
        review.ThreadId = null;
        _store.Save(run);
        _store.AddEvent(run.RunId, "agent", $"{Title(review)}: {status.Error} It starts again ({review.LostTurns} of {MaxLostTurns}).");
        _bus.Publish("agent", $"{run.RunId}: a review agent was lost and starts again.", run.RunId, "warn");
    }

    /// <summary>Like the limit of the implementer, but only this review waits. Returns false when no limit ended the turn.</summary>
    private async Task<bool> WaitForLimitAsync(RunRecord run, ProjectContext context, ReviewRun review, RunnerStatus status, CancellationToken cancellationToken)
    {
        if (!AgentOutput.IsUsageLimit(status.Error) && !AgentOutput.IsUsageLimit(status.LastMessage))
        {
            return false;
        }

        if (review.LimitRetries >= _config.Factory.UsageLimitRetries)
        {
            var stopped = await StopOtherReviewsAsync(run, context, review, cancellationToken);
            await ToNeedsHumanAsync(run, context, $"The usage limit of {run.ReviewHarness} is still reached after {review.LimitRetries} tries.{stopped}", RunPhase.Finished, cancellationToken, countsAsFailure: false);
            return true;
        }

        var first = run.CurrentReviews.All(r => r.LimitRetries == 0);
        review.LimitRetries++;
        review.RetryAt = _time.GetUtcNow().AddMinutes(_config.Factory.UsageLimitWaitMinutes);
        _store.Save(run);
        _store.AddEvent(run.RunId, "limit", $"{Title(review)}: usage limit of {run.ReviewHarness} reached. Next try at {review.RetryAt:u} ({review.LimitRetries} of {_config.Factory.UsageLimitRetries}).");
        _bus.Publish("limit", $"{run.RunId}: usage limit of {run.ReviewHarness} reached, next try at {review.RetryAt:u}.", run.RunId, "warn");
        if (first)
        {
            await SafeCommentAsync(run, context, LimitComment(run.ReviewHarness), cancellationToken);
        }

        return true;
    }

    /// <summary>
    /// The round is over because of one review: the others stop working. The worktree of the one that
    /// failed stays, so a person can look at it. Returns a sentence for the ticket if something keeps running.
    /// </summary>
    private async Task<string> StopOtherReviewsAsync(RunRecord run, ProjectContext context, ReviewRun failed, CancellationToken cancellationToken)
    {
        var left = 0;
        foreach (var review in run.CurrentReviews.Where(r => r != failed))
        {
            if (review.IsAtWork && await StopAgentAsync(run, ReviewHandle(run, review), cancellationToken) == StopOutcome.StillRuns)
            {
                left++;
                continue;
            }

            await CleanupReviewAsync(run, context, review, cancellationToken);
        }

        return left == 0 ? "" : " " + CannotStop(left);
    }

    /// <summary>A review worktree is of no use after the verdict; the findings are in the run record.</summary>
    private async Task CleanupReviewsAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        foreach (var review in run.CurrentReviews)
        {
            await CleanupReviewAsync(run, context, review, cancellationToken);
        }
    }

    private async Task CleanupReviewAsync(RunRecord run, ProjectContext context, ReviewRun review, CancellationToken cancellationToken)
    {
        if (!_config.Factory.CleanupWorktrees || review.ThreadId is null || review.WorktreePath is null || run.LeftoverThreads.Contains(review.ThreadId))
        {
            return;
        }

        try
        {
            await _runner.CleanupAsync(ReviewHandle(run, review), context.Options.Repository.LocalPath, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Removing the worktree of the review {Review} of run {RunId} failed", review.Name, run.RunId);
        }

        review.WorktreePath = null;
        _store.Save(run);
    }

    // ------------------------------------------------------------------ helpers

    private RunnerHandle ReviewHandle(RunRecord run, ReviewRun review) =>
        new(run.Runner ?? _runner.Kind, review.ThreadId!, review.WorktreePath, review.ThreadLink, review.Process);

    private static string Title(ReviewRun review) => $"Review {review.Number}" + (review.IsGeneral ? "" : $" {review.Name}");

    private static string Names(RunRecord run) => string.Join(", ", run.CurrentReviews.Select(r => r.Name));

    /// <summary>One comment for the round. With several reviews each has its own section.</summary>
    private static string ReviewComment(RunRecord run, ReviewResult verdict)
    {
        var b = new StringBuilder();
        var several = run.CurrentReviews.Count > 1;
        b.AppendLine($"{TrackerText.CommentPrefix} · independent review {run.ReviewsStarted}{(several ? $": {Names(run)}" : "")} ({run.ReviewHarness}{ModelSuffix(run.ReviewModel)})");
        b.AppendLine();
        b.AppendLine($"**Verdict:** {verdict.Verdict}" + (run.ReviewCommit is null ? "" : $" for commit `{run.ReviewCommit}`"));
        if (several)
        {
            foreach (var review in run.CurrentReviews.Where(r => r.Result is not null))
            {
                b.AppendLine();
                b.AppendLine($"### {review.Name}: {OneLine(review.Result!.Verdict)}");
                AppendResult(b, review.Result);
            }
        }
        else
        {
            AppendResult(b, verdict);
        }

        b.AppendLine();
        b.AppendLine("An AI review is decision support, not an approval.");
        return b.ToString();
    }

    private static void AppendResult(StringBuilder b, ReviewResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.Summary))
        {
            b.AppendLine();
            b.AppendLine(TrackerText.Sanitize(result.Summary));
        }

        if (result.Findings.Count > 0)
        {
            b.AppendLine();
            b.AppendLine("**Findings:**");
            foreach (var finding in result.Findings)
            {
                b.AppendLine($"- {TrackerText.Sanitize(finding.ToString())}");
            }
        }

        if (!string.IsNullOrWhiteSpace(result.NeedsPerson))
        {
            b.AppendLine();
            b.AppendLine($"**A person should look at this before the merge:** {OneLine(result.NeedsPerson)}");
        }
    }
}
