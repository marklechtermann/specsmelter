using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Core.Engine;

/// <summary>
/// The last word about a review. When the reviews refused a change in every round, a person may
/// accept the findings with a signal on the ticket. That replaces the approval of the reviews for
/// exactly this change, and nothing else: CI and the rules for merging apply as always.
/// </summary>
public sealed partial class FactoryEngine
{
    /// <summary>What the last round refused, so that a person can accept exactly that.</summary>
    private async Task<ReviewRefusal> RefusalOfAsync(RunRecord run, ProjectContext context, ReviewResult review, string commit, CancellationToken cancellationToken) => new()
    {
        Commit = commit,
        ChangeId = await _git.ChangeIdAsync(run.WorktreePath!, context.BaseRef, cancellationToken),
        Review = run.ReviewsStarted,
        FixRounds = run.FixRounds,
        Findings = [.. review.BlockingFindings.Select(f => Shorten(OneLine(f.ToString()))!)],
    };

    private static string RefusedReason(RunRecord run) => $"The review still has blocking findings after {run.ReviewRound} round(s). See {run.PullRequestUrl}.";

    private string RefusedQuestion(RunRecord run) => $"{RefusedReason(run)} To go on with the change as it is, set `{_config.Signals.AcceptFindings}` on the ticket.";

    /// <summary>What was refused, and the three ways a person has. For the comment on the ticket.</summary>
    private string RefusalHint(ReviewRefusal refusal, ProjectContext context)
    {
        return $"""
            **Findings that block commit `{refusal.Commit}`:**

            {ListOf(refusal.Findings)}

            **What you can do:**

            - The change is good as it is: set `{_config.Signals.AcceptFindings}` on this ticket. You accept these findings, and SpecSmelter publishes the pull request when CI is not red. {WhoMerges(context)}
            - You want to merge it yourself: mark the pull request as ready and merge it. SpecSmelter then finishes the ticket.
            - Something has to change: sharpen the ticket or the spec and set `{_config.Signals.Ready}` again to start a fresh run.
            """.ReplaceLineEndings("\n");
    }

    /// <summary>Asked at every poll while a refused change waits for a person.</summary>
    private async Task CheckForAcceptanceAsync(RunRecord run, ProjectContext context, ReviewRefusal refusal, CancellationToken cancellationToken)
    {
        var signal = _config.Signals.AcceptFindings;
        var item = await context.Tracker.GetAsync(run.WorkItemId, cancellationToken);
        if (!item.HasTag(signal))
        {
            if (refusal.Told is not null)
            {
                // Taken back. The next try gets an answer again.
                refusal.Told = null;
                run.Question = RefusedQuestion(run);
                _store.Save(run);
            }

            return;
        }

        var setter = await context.Tracker.FindSignalSetterAsync(run.WorkItemId, signal, cancellationToken);
        var problem = setter is null ? $"Cannot tell who set `{signal}`."
            : !context.Options.MayRelease(setter.By) ? $"`{signal}` was set by {setter.By}, who is not in authorizedUsers."
            : setter.At < run.WaitingSince ? $"`{signal}` was set before the reviews refused this change. It counts only for findings that were known. Remove it and set it again to accept the ones above."
            : null;
        if (problem is not null)
        {
            await TellAsync(run, context, refusal, problem, cancellationToken);
            return;
        }

        var details = await context.GitHost.GetPullRequestAsync(PullRequestOf(run), cancellationToken);
        if (details.Status is PullRequestStatus.Unknown or PullRequestStatus.Merged)
        {
            // Nothing to decide on now; the next poll sees a merge.
            return;
        }

        if (details.Status == PullRequestStatus.Closed)
        {
            await TellAsync(run, context, refusal, "The pull request is closed. SpecSmelter goes on when somebody opens it again.", cancellationToken);
            return;
        }

        if (!string.Equals(details.HeadCommit, refusal.Commit, StringComparison.OrdinalIgnoreCase))
        {
            await TellAsync(run, context, refusal,
                $"The newest commit of the pull request is `{details.HeadCommit}`, but the reviews looked at `{refusal.Commit}`. `{signal}` counts only for the reviewed one. Merge the pull request yourself, or set `{_config.Signals.Ready}` again to start a fresh run.", cancellationToken);
            return;
        }

        var ciNote = "";
        if (WaitsForCi)
        {
            // People come back long after the push, and may start CI again. So the wait counts from the time CI is seen running.
            var now = _time.GetUtcNow();
            var limit = TimeSpan.FromMinutes(_config.Factory.ChecksWaitMinutes);
            var since = details.Checks.Any(c => c.State == CheckState.Pending) ? refusal.ChecksRunSince ?? now : (DateTimeOffset?)null;
            if (since != refusal.ChecksRunSince)
            {
                refusal.ChecksRunSince = since;
                _store.Save(run);
            }

            var ci = DraftChecks.Decide(run, details, await ExpectedChecksAsync(context, cancellationToken), now, limit);
            if (ci.Answer == ChecksAnswer.Wait || now - since < limit)
            {
                return;
            }

            if (ci.Answer == ChecksAnswer.Red)
            {
                await TellAsync(run, context, refusal,
                    $"CI is red ({ci.Text}). `{signal}` accepts what the reviews found, not a red CI. When CI is green for this commit, for example after another try, SpecSmelter goes on by itself. If the code has to change, set `{_config.Signals.Ready}` again to start a fresh run.", cancellationToken);
                return;
            }

            ciNote = ci.Answer == ChecksAnswer.Green ? " CI is green." : $" CI gave no result: {ci.Text}";
        }

        await AcceptAsync(run, context, refusal, setter!, ciNote, cancellationToken);
    }

    /// <summary>Publishes a change that the reviews did not approve, and writes down whose decision that was.</summary>
    private async Task AcceptAsync(RunRecord run, ProjectContext context, ReviewRefusal refusal, SignalSetter person, string ciNote, CancellationToken cancellationToken)
    {
        var pr = PullRequestOf(run);
        await context.GitHost.PublishPullRequestAsync(pr, cancellationToken);
        var accepted = $"{person.By} accepted the findings of the review with `{_config.Signals.AcceptFindings}`. The reviews did not approve commit `{refusal.Commit}`.";
        if (!refusal.Posted)
        {
            // Whoever merges looks here, not at the ticket.
            refusal.PostedUrl = await context.GitHost.CommentOnPullRequestAsync(pr, $"{TrackerText.CommentPrefix} · accepted findings\n\n{accepted}\n\n**Accepted findings:**\n{string.Join('\n', refusal.Findings.Select(f => $"- {f}"))}", cancellationToken);
            refusal.Posted = true;
            _store.Save(run);
        }

        refusal.AcceptedBy = person.By;
        refusal.AcceptedAt = person.At;
        run.ReviewedChangeId = refusal.ChangeId;
        run.PublishedAt ??= _time.GetUtcNow();
        await MoveAsync(run, context, FactoryState.Published, RunPhase.WaitingForMerge, $"{person.By} accepted {refusal.Findings.Count} blocking finding(s); pull request published.",
            comment: $"{accepted}{ciNote} The pull request is ready for people: {run.PullRequestUrl}\n\n**Accepted findings:**\n{ListOf(refusal.Findings)}\n\n{(refusal.PostedUrl is { } url ? $"The same is [on record in the pull request]({url}). " : "")}{WhoMerges(context)}",
            cancellationToken: cancellationToken);
    }

    /// <summary>Says once why the signal does not help. The dashboard shows it as long as the run waits.</summary>
    private async Task TellAsync(RunRecord run, ProjectContext context, ReviewRefusal refusal, string problem, CancellationToken cancellationToken)
    {
        if (refusal.Told == problem)
        {
            return;
        }

        refusal.Told = problem;
        run.Question = problem;
        _store.Save(run);
        Record(run.RunId, "acceptance", problem);
        await SafeCommentAsync(run, context, "SpecSmelter does not go on with this change yet.\n\n- " + problem, cancellationToken);
    }
}
