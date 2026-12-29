using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using SpecSmelter.Core.Configuration;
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

        // Asking changes nothing, so all are asked at once. What follows from the answers goes one by one.
        var atWork = run.CurrentReviews.Where(r => r.IsAtWork).ToList();
        var answers = await Task.WhenAll(atWork.Select(r => _runner.GetStatusAsync(ReviewHandle(run, r), cancellationToken)));
        foreach (var (review, status) in atWork.Zip(answers))
        {
            await WatchReviewAsync(run, context, review, status, cancellationToken);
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

        var agent = context.Agents.Review;
        var number = Math.Max(run.ReviewsStarted, run.ReviewRound) + 1;
        var round = new List<ReviewRun> { Create(ReviewRun.General, agent) };
        foreach (var review in named)
        {
            try
            {
                round.Add(Create(review.Agent, (await ReadReviewerAsync(context, review.Agent, cancellationToken)).Resolve(agent)));
            }
            catch (ConfigException ex)
            {
                await ToNeedsHumanAsync(run, context, $"The review `{review.Agent}` cannot run: {ex.Message}", RunPhase.Finished, cancellationToken);
                return;
            }
        }

        run.CurrentReviews = round;
        run.ReviewsStarted = number;
        run.ReviewCommit = run.GatedCommit;
        run.ReviewHarness = agent.Harness;
        run.ReviewModel = agent.Model ?? _config.ResolveHarness(agent.Harness).DefaultModel;
        run.Phase = RunPhase.Reviewing;
        _store.Save(run);
        if (context.Options.Reviews.Count > 0)
        {
            var skipped = context.Options.Reviews.Select(r => r.Agent).Except(named.Select(r => r.Agent), StringComparer.Ordinal).ToList();
            Record(run.RunId, "review", $"Round {number}: {Names(run)}." + (skipped.Count == 0 ? "" : $" The change touches no path of {string.Join(", ", skipped)}."));
        }

        ReviewRun Create(string name, AgentRef who) => new()
        {
            Name = name,
            Number = number,
            Harness = who.Harness,
            Model = who.Model ?? _config.ResolveHarness(who.Harness).DefaultModel,
        };
    }

    /// <summary>The version of the base branch counts, never the one of the agent's branch.</summary>
    private Task<AgentFile> ReadReviewerAsync(ProjectContext context, string name, CancellationToken cancellationToken) =>
        AgentFile.ReadAsync(_git, context.Options.Repository.LocalPath, context.BaseRef, name, cancellationToken);

    /// <summary>
    /// Starts reviews up to the limit. While one of them waits for a usage limit, no other with the same
    /// harness starts: it would only run into the same limit.
    /// </summary>
    private async Task StartWaitingReviewsAsync(RunRecord run, ProjectContext context, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var open = run.CurrentReviews.Where(r => r.Result is null).ToList();
        var limits = open.Where(r => r.RetryAt > now).GroupBy(r => HarnessOf(run, r), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Max(r => r.RetryAt), StringComparer.Ordinal);
        var atWork = open.Count(r => r.IsAtWork);
        foreach (var review in open.Where(r => !r.IsAtWork && !limits.ContainsKey(HarnessOf(run, r))))
        {
            if (atWork >= _config.Factory.MaxParallelReviews)
            {
                return;
            }

            if (!await StartInTimeAsync(context, () => StartReviewAsync(run, context, review, cancellationToken), cancellationToken) || run.State != FactoryState.Review)
            {
                return;
            }

            atWork++;
        }

        if (atWork == 0 && limits.Count > 0)
        {
            run.RetryAt = limits.Values.Min();
            run.Phase = RunPhase.WaitingForLimit;
            _store.Save(run);
        }
    }

    private async Task StartReviewAsync(RunRecord run, ProjectContext context, ReviewRun review, CancellationToken cancellationToken)
    {
        // What an interrupted attempt left behind: a review has no state worth keeping.
        await CleanupReviewAsync(run, context, review, cancellationToken);
        await SettleAsync(run, review.ThreadId, cancellationToken);

        // The review judges against the text that passed the intake check, not against a later edit.
        var item = run.Ticket ?? await context.Tracker.GetAsync(run.WorkItemId, cancellationToken);
        var attempt = review.Attempts + 1;

        // Every start gets its own branch and folder. A review name has no dot, so nothing collides.
        var label = string.Create(CultureInfo.InvariantCulture, $"{review.Number}{(review.IsGeneral ? "" : "-" + review.Name)}{(attempt > 1 ? $".{attempt}" : "")}");

        AgentFile? role = null;
        try
        {
            role = review.IsGeneral ? null : await ReadReviewerAsync(context, review.Name, cancellationToken);
        }
        catch (ConfigException ex)
        {
            // Somebody changed the file since the round began.
            var stopped = await StopOtherReviewsAsync(run, context, review, cancellationToken);
            await ToNeedsHumanAsync(run, context, $"The review `{review.Name}` cannot run: {ex.Message}{stopped}", RunPhase.Finished, cancellationToken);
            return;
        }

        var harness = HarnessOf(run, review);
        var model = review.Harness is null ? run.ReviewModel : review.Model;
        var brief = Briefs.Review(run, item, context.Options, _config.Factory, context.BaseRef, review, role?.Instructions);
        var runDirectory = _paths.RunDirectory(run.RunId);
        await File.WriteAllTextAsync(Path.Combine(runDirectory, $"review-brief-{label}.md"), brief, cancellationToken);

        var handle = await StartAgentAsync(
            context,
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
                HarnessName = harness,
                Harness = _config.ResolveHarness(harness),
                Model = model,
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
        run.OpenThreads.Add(handle.Id);
        review.ThreadLink = handle.Link;
        review.WorktreePath = handle.WorktreePath;
        review.Process = handle.Process;
        review.RetryAt = null;
        review.AwaitingTurnSince = now;
        run.Phase = RunPhase.Reviewing;
        _store.Save(run);
        Record(run.RunId, "review", $"{Title(review)} started with {harness}{ModelSuffix(model)}.");
        _bus.Publish("review", $"{run.RunId}: {Title(review).ToLowerInvariant()} started with {harness}.", run.RunId);
    }

    /// <summary>Looks at one review at work. Its result is kept until the others are done too.</summary>
    private async Task WatchReviewAsync(RunRecord run, ProjectContext context, ReviewRun review, RunnerStatus status, CancellationToken cancellationToken)
    {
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
        Record(run.RunId, "review", $"{Title(review)}: {result.Verdict}, {result.Findings.Count} finding(s), {result.BlockingFindings.Count} blocking.");
        await SettleAsync(run, review.ThreadId, cancellationToken, ended: true);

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
        run.VerdictUrl = null;
        run.VerdictOnTicket = false;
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
        Record(run.RunId, "agent", $"{Title(review)}: {status.Error} It starts again ({review.LostTurns} of {MaxLostTurns}).");
        _bus.Publish("agent", $"{run.RunId}: a review agent was lost and starts again.", run.RunId, "warn");
    }

    /// <summary>Like the limit of the implementer, but only this review waits. Returns false when no limit ended the turn.</summary>
    private async Task<bool> WaitForLimitAsync(RunRecord run, ProjectContext context, ReviewRun review, RunnerStatus status, CancellationToken cancellationToken)
    {
        if (!AgentOutput.IsUsageLimit(status.Error) && !AgentOutput.IsUsageLimit(status.LastMessage))
        {
            return false;
        }

        var harness = HarnessOf(run, review);
        if (review.LimitRetries >= _config.Factory.UsageLimitRetries)
        {
            var stopped = await StopOtherReviewsAsync(run, context, review, cancellationToken);
            await ToNeedsHumanAsync(run, context, $"The usage limit of {harness} is still reached after {review.LimitRetries} tries.{stopped}", RunPhase.Finished, cancellationToken, countsAsFailure: false);
            return true;
        }

        var first = run.CurrentReviews.Where(r => HarnessOf(run, r) == harness).All(r => r.LimitRetries == 0);
        review.LimitRetries++;
        review.RetryAt = _time.GetUtcNow().AddMinutes(_config.Factory.UsageLimitWaitMinutes);
        _store.Save(run);
        Record(run.RunId, "limit", $"{Title(review)}: usage limit of {harness} reached. Next try at {review.RetryAt:u} ({review.LimitRetries} of {_config.Factory.UsageLimitRetries}).");
        _bus.Publish("limit", $"{run.RunId}: usage limit of {harness} reached, next try at {review.RetryAt:u}.", run.RunId, "warn");
        if (first)
        {
            await SafeCommentAsync(run, context, LimitComment(harness), cancellationToken);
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
            await RemoveAgentAsync(context, ReviewHandle(run, review), cancellationToken);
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

    private static string HarnessOf(RunRecord run, ReviewRun review) => review.Harness ?? run.ReviewHarness ?? "";

    private static string Title(ReviewRun review) => $"Review {review.Number}" + (review.IsGeneral ? "" : $" {review.Name}");

    private static string Names(RunRecord run) => string.Join(", ", run.CurrentReviews.Select(r => r.Name));

    // ------------------------------------------------------------------ what people read about a round

    /// <summary>The most findings that a comment on the ticket lists for one review. The pull request has all of them.</summary>
    private const int MaxListedFindings = 10;

    /// <summary>The findings of all reviews of the round, for the pull request. A refusal comes first, because it decides.</summary>
    private string ReviewComment(RunRecord run)
    {
        var b = new StringBuilder();
        b.AppendLine($"{TrackerText.CommentPrefix} · independent review {run.ReviewsStarted}");
        b.AppendLine();
        b.AppendLine(RoundLine(run));
        foreach (var review in Answered(run))
        {
            b.AppendLine();
            b.AppendLine($"### {review.Name}: {Outcome(review.Result!)} ({AgentOf(run, review)})");
            AppendResult(b, review.Result!);
        }

        b.AppendLine();
        b.AppendLine("An AI review is decision support, not an approval.");
        return b.ToString();
    }

    /// <summary>
    /// The same round, shorter, for the ticket: who refused, who approved, and every finding. Whoever
    /// reads only the ticket knows why the work went on or back.
    /// </summary>
    private string ReviewOnTicket(RunRecord run)
    {
        var b = new StringBuilder();
        b.AppendLine($"**Review {run.ReviewsStarted}.** {RoundLine(run)}");
        b.AppendLine();
        foreach (var review in Answered(run))
        {
            var result = review.Result!;
            var summary = Shorten(OneLine(result.Summary), 400);
            b.AppendLine($"- **{review.Name}**: {Outcome(result)} ({AgentOf(run, review)}){(string.IsNullOrWhiteSpace(summary) ? "" : $". {summary}")}");
            if (result.Findings.Count > 0)
            {
                b.AppendLine(ListOf([.. result.Findings.OrderByDescending(f => f.Blocks).Select(f => Shorten(OneLine(f.ToString()))!)], "  "));
            }

            if (!string.IsNullOrWhiteSpace(result.NeedsPerson))
            {
                b.AppendLine($"  - A person should look at this before the merge: {OneLine(result.NeedsPerson)}");
            }
        }

        b.AppendLine();
        if (Answered(run).Any(r => !r.Result!.Approves))
        {
            b.Append(run.ReviewRound < _config.Factory.ReviewRounds ? "The findings go back to the agent. " : "No review round is left. ");
        }

        b.Append($"[The whole review]({run.VerdictUrl ?? run.PullRequestUrl})");
        return b.ToString();
    }

    /// <summary>For example "Refused by security. Approved by general, scope. Round 1 of 3, commit `abc`."</summary>
    private string RoundLine(RunRecord run)
    {
        var refused = Answered(run).Where(r => !r.Result!.Approves).Select(r => r.Name).ToList();
        var approved = Answered(run).Where(r => r.Result!.Approves).Select(r => r.Name).ToList();
        return (refused.Count == 0 ? "" : $"**Refused by {string.Join(", ", refused)}.** ")
            + (approved.Count == 0 ? "" : $"Approved by {string.Join(", ", approved)}. ")
            + $"Round {run.ReviewRound} of {_config.Factory.ReviewRounds}"
            + (run.ReviewCommit is null ? "." : $", commit `{run.ReviewCommit}`.");
    }

    private static IEnumerable<ReviewRun> Answered(RunRecord run) => run.CurrentReviews.Where(r => r.Result is not null).OrderBy(r => r.Result!.Approves);

    /// <summary>What the review means for the change. The findings decide that, not the word of the reviewer (see <see cref="ReviewResult.Approves"/>).</summary>
    private static string Outcome(ReviewResult result) =>
        !result.Approves ? "refused" + (result.Findings.Count == 0 ? " without naming a finding" : "")
        : result.Findings.Count == 0 ? "approved"
        : $"approved, with {result.Findings.Count} small {(result.Findings.Count == 1 ? "finding" : "findings")}";

    private static string AgentOf(RunRecord run, ReviewRun review) => $"{HarnessOf(run, review)}{ModelSuffix(review.Harness is null ? run.ReviewModel : review.Model)}";

    private static string ListOf(IReadOnlyList<string> findings, string indent = "")
    {
        var lines = findings.Take(MaxListedFindings).Select(f => $"{indent}- {f}").ToList();
        if (findings.Count > MaxListedFindings)
        {
            lines.Add($"{indent}- and {findings.Count - MaxListedFindings} more, see the pull request");
        }

        return string.Join('\n', lines);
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
