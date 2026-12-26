using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Storage;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Core.Engine;

/// <summary>
/// Merging without a person. A person releases the change, <see cref="AutoMergeRules"/> decide, and
/// the host's branch rules have the last word. One merge at a time per project; when the base branch
/// turns red after one, automatic merging switches itself off.
/// </summary>
public sealed partial class FactoryEngine
{
    private const int MaxBranchUpdates = 5;
    private const int MaxAutoMergeComments = 5;

    /// <summary>After asking the host to merge, or after its refusal, the engine waits this long before it asks again.</summary>
    private static readonly TimeSpan MergeRetryAfter = TimeSpan.FromMinutes(10);

    /// <summary>A base branch without any check after this time has no CI.</summary>
    private static readonly TimeSpan BaseChecksAppearWithin = TimeSpan.FromMinutes(10);

    /// <summary>How long the list of checks to expect is used before the host is asked again.</summary>
    private static readonly TimeSpan ExpectedChecksLast = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan BaseChecksEndWithin = TimeSpan.FromHours(6);

    /// <summary>A pull request that is not merged by then lets the others go first.</summary>
    private static readonly TimeSpan MergeTurnLasts = TimeSpan.FromHours(1);

    /// <summary>The pull request that is brought up to date with the base branch, to be merged next.</summary>
    private sealed record MergeTurn(string RunId, DateTimeOffset Since);

    private sealed record ExpectedChecksRead(ExpectedChecks Checks, DateTimeOffset At);

    /// <summary>The merge whose effect on the base branch is not known yet.</summary>
    private sealed record MergeWatch(string RunId, string Url, string? Commit, DateTimeOffset Since);

    private async Task ConsiderAutoMergeAsync(RunRecord run, ProjectContext context, PullRequestDetails details, CancellationToken cancellationToken)
    {
        var shadow = context.Options.AutoMerge.Mode == AutoMergeModes.Shadow;
        var record = run.AutoMerge ??= new AutoMergeRecord();
        if (record.RequestedCommit == details.HeadCommit && _time.GetUtcNow() - record.RequestedAt < MergeRetryAfter)
        {
            return;
        }

        // Whoever may edit the ticket may name another parent. The release of that spec was not meant for this change.
        var item = await context.Tracker.GetAsync(run.WorkItemId, cancellationToken);
        var parentChanged = item.Parent?.Id == run.ParentId ? null
            : $"The ticket belongs to {item.Parent?.Id ?? "no spec"} now; when the run started it was {run.ParentId ?? "no spec"}.";
        var (releasedBy, releaseProblem) = await FindReleaseAsync(context, parentChanged is null ? item : item with { Parent = null }, cancellationToken);
        if (releasedBy is null && releaseProblem is null && !shadow)
        {
            // Nobody asked for an automatic merge. That is the normal case and needs no comment.
            Decide(run, details, new AutoMergeDecision([AutoMergeRules.NotReleased], []));
            return;
        }

        var worktree = run.WorktreePath;
        if (worktree is null || !Directory.Exists(worktree))
        {
            Decide(run, details, new AutoMergeDecision(["The worktree of the run is gone, so the change cannot be tested again."], []));
            return;
        }

        await FetchAsync(context, cancellationToken);
        var head = await _git.CommitAsync(worktree, "HEAD", cancellationToken);
        if (head != details.HeadCommit)
        {
            // An update that was cut off, or somebody worked in the agent's thread. Test what is there.
            if (shadow || !await _git.ContainsCommitAsync(worktree, details.HeadCommit, cancellationToken))
            {
                await StopHereAsync("The agent's worktree and the pull request have different commits.");
            }
            else if (await LeftoverFilesAsync(worktree, cancellationToken) is { } files)
            {
                await StopHereAsync(files);
            }
            else
            {
                await TestAndPushAsync(run, context, worktree, head, cancellationToken);
            }

            return;
        }

        var changeId = await _git.ChangeIdAsync(worktree, context.BaseRef, cancellationToken);
        if (!shadow && run.GatedCommit == head && run.ReviewedChangeId is not null && run.ReviewedChangeId != changeId)
        {
            run.CurrentReviews = [];
            run.ReviewRound = 0;
            await MoveAsync(run, context, FactoryState.Review, AfterPush(context), "The change looks different from the reviewed one, for example on top of the current base branch; it is reviewed again.", cancellationToken: cancellationToken);
            return;
        }

        var facts = new AutoMergeFacts
        {
            Run = run,
            Project = context.Options,
            PullRequest = details,
            ReleasedBy = shadow ? releasedBy ?? "nobody yet" : releasedBy,
            ReleaseProblem = releaseProblem,
            ParentChanged = parentChanged,
            Now = _time.GetUtcNow(),
            HeldOn = HeldOn(item, details),
            Changes = await _git.DiffAsync(worktree, context.BaseRef, cancellationToken),
            ChangeId = changeId,
            SwitchedOff = context.Health.AutoMergeOff,
            MergeInProgress = ReadWatch(context)?.Url,
            Expected = await ExpectedChecksAsync(context, cancellationToken),
        };
        var decision = AutoMergeRules.Decide(facts);
        if (decision.Person.Count == 0)
        {
            var tip = await _git.CommitAsync(worktree, context.BaseRef, cancellationToken);
            decision = AutoMergeRules.Decide(facts with { BaseChecks = await context.GitHost.GetCommitChecksAsync(context.Options.Repository.BaseBranch, tip, cancellationToken) });
        }

        var behind = await _git.CommitsBehindAsync(worktree, context.BaseRef, cancellationToken);
        if (!shadow && behind > 0 && record.BranchUpdates >= MaxBranchUpdates && decision.Verdict == AutoMergeVerdict.Passed)
        {
            decision = new AutoMergeDecision([$"The base branch moved on {MaxBranchUpdates} times while this pull request was tested."], []);
        }

        if (!shadow && behind > 0 && decision.Verdict == AutoMergeVerdict.Passed && await LeftoverFilesAsync(worktree, cancellationToken) is { } leftover)
        {
            decision = new AutoMergeDecision([leftover], []);
        }

        if (!shadow && behind > 0 && decision.Verdict == AutoMergeVerdict.Passed && NextToMerge(context, run) is { } first)
        {
            // Only one can be merged next, and that makes the others outdated again.
            decision = new AutoMergeDecision([], [$"Pull request #{first.PullRequestNumber} is merged first. After that, this one is brought up to date and tested again."]) { Waits = [MergeWait.Turn] };
        }

        Decide(run, details, decision);
        if (shadow)
        {
            await ReportAsync(run, context, details, decision, ShadowNote(releasedBy, releaseProblem, behind, _config.Signals.AutoMerge), cancellationToken);
            return;
        }

        if (decision.Verdict != AutoMergeVerdict.Passed)
        {
            await ReportAsync(run, context, details, decision, null, cancellationToken);
            return;
        }

        if (behind > 0)
        {
            await UpdateBranchAsync(run, context, details, worktree, behind, cancellationToken);
            return;
        }

        await MergeAsync(run, context, details, releasedBy!, cancellationToken);

        async Task StopHereAsync(string reason)
        {
            var stop = new AutoMergeDecision([reason], []);
            Decide(run, details, stop);
            if (!shadow)
            {
                await ReportAsync(run, context, details, stop, null, cancellationToken);
            }
        }
    }

    /// <summary>The gates have to test the commit, not files that are only in the worktree.</summary>
    private async Task<string?> LeftoverFilesAsync(string worktree, CancellationToken cancellationToken)
    {
        var files = await _git.UncommittedFilesAsync(worktree, cancellationToken);
        return files.Count == 0
            ? null
            : $"The agent's worktree has files that are not committed ({string.Join(", ", files.Take(5))}), so the change cannot be tested again. If your gates write them, add them to `.gitignore`.";
    }

    /// <summary>The spec releases the tickets linked below it, a ticket only itself. With <c>authorizedUsers</c> only the word of those people counts, else that of everybody who may set the signal.</summary>
    private async Task<(string? By, string? Problem)> FindReleaseAsync(ProjectContext context, WorkItem item, CancellationToken cancellationToken)
    {
        var signal = _config.Signals.AutoMerge;
        var places = new List<string>();
        if (item.HasTag(signal))
        {
            places.Add(item.Id);
        }

        string? problem = null;
        if (item.Parent?.HasTag(signal) == true)
        {
            if (item.Parent.IsLinked)
            {
                places.Add(item.Parent.Id);
            }
            else
            {
                problem = $"`{signal}` on the spec {item.Parent.Id} does not count for this ticket, because the ticket only names the spec in its text. Link it as a sub-issue, or set `{signal}` on the ticket.";
            }
        }

        foreach (var id in places)
        {
            var setter = await context.Tracker.FindSignalSetterAsync(id, signal, cancellationToken);
            if (setter is not null && context.Options.MayRelease(setter.By))
            {
                return (setter.By, null);
            }

            problem = setter is null
                ? $"Cannot tell who set `{signal}` on {id}."
                : $"`{signal}` on {id} was set by {setter.By}, who is not in authorizedUsers.";
        }

        return (null, problem);
    }

    private string? HeldOn(WorkItem item, PullRequestDetails details)
    {
        var signal = _config.Signals.Hold;
        return details.HasLabel(signal) ? "the pull request"
            : item.HasTag(signal) ? $"ticket {item.Id}"
            : item.Parent?.HasTag(signal) == true ? $"spec {item.Parent.Id}"
            : null;
    }

    private void Decide(RunRecord run, PullRequestDetails details, AutoMergeDecision decision)
    {
        var record = run.AutoMerge!;
        List<string> reasons = [.. decision.Person, .. decision.Waiting];
        if (record.Verdict == decision.Verdict && record.Commit == details.HeadCommit && record.Reasons.SequenceEqual(reasons))
        {
            _store.Save(run);
            return;
        }

        record.Verdict = decision.Verdict;
        record.Reasons = reasons;
        record.Waits = [.. decision.Waits];
        record.Commit = details.HeadCommit;
        if (decision.Verdict == AutoMergeVerdict.Passed)
        {
            record.PassedAt ??= _time.GetUtcNow();
        }

        _store.Save(run);
        Record(run.RunId, "auto-merge", decision.Verdict == AutoMergeVerdict.Passed ? "Every rule for automatic merging passed." : $"Not now: {string.Join(" ", reasons)}");
    }

    /// <summary>Tells people on the pull request, once per result and not before CI has ended.</summary>
    private async Task ReportAsync(RunRecord run, ProjectContext context, PullRequestDetails details, AutoMergeDecision decision, string? note, CancellationToken cancellationToken)
    {
        var record = run.AutoMerge!;
        if (decision.Verdict == AutoMergeVerdict.Waiting || details.Checks.Any(c => c.State == CheckState.Pending) || record.Comments >= MaxAutoMergeComments)
        {
            return;
        }

        var shadow = note is not null;
        var text = decision.Verdict == AutoMergeVerdict.Passed
            ? "**Shadow mode:** SpecSmelter would merge this pull request. Every rule passed."
            : (shadow ? "**Shadow mode:** SpecSmelter would not merge this pull request:" : "SpecSmelter does not merge this pull request. A person has to do it, because:")
                + "\n\n" + string.Join('\n', decision.Person.Select(r => $"- {OneLine(r)}"));
        text += string.IsNullOrEmpty(note) ? "" : "\n\n" + note;
        if (record.Reported == text)
        {
            return;
        }

        record.Reported = text;
        record.Comments++;
        _store.Save(run);
        await context.GitHost.CommentOnPullRequestAsync(PullRequestOf(run), $"{TrackerText.CommentPrefix} · automatic merge · commit `{details.HeadCommit}`\n\n{text}", cancellationToken);
        Announce("auto-merge", $"{run.RunId}: {(decision.Verdict == AutoMergeVerdict.Passed ? "would merge" : "a person merges: " + string.Join(" ", decision.Person))}", run.RunId);
    }

    private static string ShadowNote(string? releasedBy, string? releaseProblem, int behind, string signal)
    {
        var notes = new List<string>();
        if (releasedBy is null)
        {
            notes.Add(releaseProblem ?? $"With `autoMerge.mode: on`, a person would also have to set `{signal}` on the ticket or its spec.");
        }

        if (behind > 0)
        {
            notes.Add("The base branch has moved on; SpecSmelter would take it in and test again before the merge.");
        }

        return string.Join(" ", notes);
    }

    // ------------------------------------------------------------------ taking in the base branch

    /// <summary>The other pull request that is on its way to the next merge, or null when this one may go.</summary>
    private RunRecord? NextToMerge(ProjectContext context, RunRecord run) =>
        ReadTurn(context) is { } turn && turn.RunId != run.RunId && _time.GetUtcNow() - turn.Since < MergeTurnLasts
        && _store.Get(turn.RunId) is { State: FactoryState.Published, PullRequestNote: null, AutoMerge: { Verdict: not AutoMergeVerdict.Person, RedCommit: null } } first
            ? first
            : null;

    private MergeTurn? ReadTurn(ProjectContext context) =>
        _store.GetSetting(MergeTurnKey(context.Name)) is { } json ? JsonSerializer.Deserialize<MergeTurn>(json, RunStore.Json) : null;

    /// <summary>The change has to be tested together with the current base branch before it is merged.</summary>
    private async Task UpdateBranchAsync(RunRecord run, ProjectContext context, PullRequestDetails details, string worktree, int behind, CancellationToken cancellationToken)
    {
        if (ReadTurn(context)?.RunId != run.RunId)
        {
            _store.SetSetting(MergeTurnKey(context.Name), JsonSerializer.Serialize(new MergeTurn(run.RunId, _time.GetUtcNow()), RunStore.Json));
        }

        Record(run.RunId, "auto-merge", string.Create(CultureInfo.InvariantCulture, $"The branch is {behind} commit(s) behind {context.BaseRef}; taking them in."));
        if (!await _git.MergeBaseAsync(worktree, context.BaseRef, cancellationToken))
        {
            await StartFollowUpAsync(run, context, new FollowUpReasons(Conflict: true, [], []), details, null, cancellationToken);
            return;
        }

        run.AutoMerge!.BranchUpdates++;
        await TestAndPushAsync(run, context, worktree, await _git.CommitAsync(worktree, "HEAD", cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Tests a commit that the pull request does not have yet, and pushes it when it is green. Each
    /// commit is tested once: a red one waits for a run slot, a green one for the push. CI and, if the
    /// change looks different now, a review follow at the next polls.
    /// </summary>
    private async Task TestAndPushAsync(RunRecord run, ProjectContext context, string worktree, string commit, CancellationToken cancellationToken)
    {
        var record = run.AutoMerge!;
        if (record.RedCommit != commit && run.GatedCommit != commit)
        {
            run.Phase = RunPhase.Gating;
            _store.Save(run);
            var failed = await RunScriptGateAsync(run, context, worktree, cancellationToken);
            run.Phase = RunPhase.WaitingForMerge;
            record.RedCommit = failed.Count > 0 ? commit : null;
            record.RedGates = failed.Select(f => new RedGate($"{f.Name} (together with the current {context.BaseRef})", f.OutputTail)).ToList();
            _store.Save(run);
        }

        if (record.RedCommit == commit)
        {
            var failures = record.RedGates.Select(g => (g.Name, g.Log)).ToList();
            await StartFollowUpAsync(run, context, new FollowUpReasons(Conflict: false, failures, []), new PullRequestDetails { Status = PullRequestStatus.Open }, null, cancellationToken);
            return;
        }

        await PushAsync(run, context, cancellationToken);
    }

    // ------------------------------------------------------------------ the merge and what follows

    private async Task MergeAsync(RunRecord run, ProjectContext context, PullRequestDetails details, string releasedBy, CancellationToken cancellationToken)
    {
        var record = run.AutoMerge!;
        record.RequestedCommit = details.HeadCommit;
        record.RequestedAt = _time.GetUtcNow();
        record.Refused = false;
        _store.Save(run);
        Record(run.RunId, "auto-merge", $"Merging commit {details.HeadCommit}, released by {releasedBy}.");

        var outcome = await context.GitHost.MergePullRequestAsync(PullRequestOf(run), details.HeadCommit, context.Options.AutoMerge.Method, cancellationToken);
        if (outcome.Merged)
        {
            await FinishMergedAsync(run, context, null, cancellationToken);
            return;
        }

        if (outcome.Accepted)
        {
            // The host merges in the background; no other merge of the project starts meanwhile.
            StartWatchingBase(run, context, null);
            return;
        }

        // Not a merge of SpecSmelter, if a person merges it later.
        var decision = new AutoMergeDecision([$"The host refused the merge: {outcome.Refusal}"], []);
        Decide(run, details, decision);
        await ReportAsync(run, context, details, decision, null, cancellationToken);
        record.Refused = true;
        _store.Save(run);
    }

    private void StartWatchingBase(RunRecord run, ProjectContext context, string? commit) =>
        _store.SetSetting(MergeWatchKey(context.Name), JsonSerializer.Serialize(new MergeWatch(run.RunId, run.PullRequestUrl ?? "", commit, _time.GetUtcNow()), RunStore.Json));

    private MergeWatch? ReadWatch(ProjectContext context) =>
        _store.GetSetting(MergeWatchKey(context.Name)) is { } json ? JsonSerializer.Deserialize<MergeWatch>(json, RunStore.Json) : null;

    /// <summary>
    /// The checks a new commit should get. It only shortens a wait, so an answer that is missing is no
    /// error: SpecSmelter then waits as long as for a repository it does not know.
    /// </summary>
    private async Task<ExpectedChecks> ExpectedChecksAsync(ProjectContext context, CancellationToken cancellationToken)
    {
        var key = ExpectedChecksKey(context.Name);
        var last = _store.GetSetting(key) is { } json ? JsonSerializer.Deserialize<ExpectedChecksRead>(json, RunStore.Json) : null;
        var now = _time.GetUtcNow();
        if (last is not null && now - last.At < ExpectedChecksLast)
        {
            return last.Checks;
        }

        try
        {
            // The checks of a merge that just happened may not be complete.
            var checks = await context.GitHost.GetExpectedChecksAsync(context.Options.Repository.BaseBranch, now - AutoMergeRules.ChecksAppearWithin, cancellationToken);
            _store.SetSetting(key, JsonSerializer.Serialize(new ExpectedChecksRead(checks, now), RunStore.Json));
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("{Project}: checks to expect, from {Merged} merged pull request(s): {PullRequest}; on {Base}: {OnBase}; required: {Required}",
                    context.Name, checks.Merged, List(checks.PullRequest), context.BaseRef, List(checks.Base), List(checks.Required));
            }

            return checks;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "{Project}: cannot read which checks to expect", context.Name);
            return last?.Checks ?? ExpectedChecks.None;
        }

        static string List(IReadOnlyList<string> names) => names.Count == 0 ? "none" : string.Join(", ", names);
    }

    /// <summary>After an automatic merge: is the base branch still green?</summary>
    private async Task WatchBaseAfterMergeAsync(ProjectContext context, CancellationToken cancellationToken)
    {
        if (ReadWatch(context) is not { } watch)
        {
            return;
        }

        var age = _time.GetUtcNow() - watch.Since;
        var run = _store.Get(watch.RunId);
        if (run?.State == FactoryState.Published)
        {
            // The host has not finished the merge. If it never does, others may go on.
            if (age > MergeRetryAfter)
            {
                _store.SetSetting(MergeWatchKey(context.Name), null);
            }

            return;
        }

        try
        {
            await FetchAsync(context, cancellationToken);
            var commit = watch.Commit ?? await _git.CommitAsync(context.Options.Repository.LocalPath, context.BaseRef, cancellationToken);
            var checks = await context.GitHost.GetCommitChecksAsync(context.Options.Repository.BaseBranch, commit, cancellationToken);
            var failed = checks.Where(c => c.State == CheckState.Failed).Select(c => c.Name).ToList();
            if (failed.Count > 0)
            {
                await SwitchAutoMergeOffAsync(context, watch, run, $"{context.BaseRef} is red after the automatic merge of {watch.Url} ({string.Join(", ", failed)}).", cancellationToken);
                return;
            }

            var known = _store.GetSetting(BaseChecksKey(context.Name)) is { } json ? JsonSerializer.Deserialize<List<string>>(json, RunStore.Json) ?? [] : [];
            var expected = await ExpectedChecksAsync(context, cancellationToken);
            var names = ExpectedChecks.Union(known, expected.Base);
            var neverAny = names.Count == 0 && expected.Merged > 0;
            var ended = checks.Count == 0
                ? age > (neverAny ? AutoMergeRules.ChecksAppearWithin : BaseChecksAppearWithin)
                : checks.All(c => c.State != CheckState.Pending) && (AutoMergeRules.AllStarted(names, checks) || age > AutoMergeRules.ChecksAppearWithin);
            if (ended)
            {
                // Keeps every name ever seen: a workflow that runs only for some changes is waited for once more, not missed.
                var all = ExpectedChecks.Union(known, checks.Select(c => c.Name));
                if (all.Count > known.Count)
                {
                    _store.SetSetting(BaseChecksKey(context.Name), JsonSerializer.Serialize(all, RunStore.Json));
                }

                _store.SetSetting(MergeWatchKey(context.Name), null);
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Announce("auto-merge", $"{context.Name}: cannot check {context.BaseRef} after the merge: {ex.Message}", level: "warn");
        }

        if (age > BaseChecksEndWithin)
        {
            await SwitchAutoMergeOffAsync(context, watch, run, $"The result of CI on {context.BaseRef} after the automatic merge of {watch.Url} is still unknown after {BaseChecksEndWithin.TotalHours:0} hours.", cancellationToken);
        }
    }

    private async Task SwitchAutoMergeOffAsync(ProjectContext context, MergeWatch watch, RunRecord? run, string reason, CancellationToken cancellationToken)
    {
        context.Health.AutoMergeOff = reason;
        _store.SetSetting(AutoMergeOffKey(context.Name), reason);
        _store.SetSetting(MergeWatchKey(context.Name), null);
        Announce("auto-merge", $"{context.Name}: automatic merging is off. {reason}", watch.RunId, "error");
        if (run is not null)
        {
            Record(run.RunId, "auto-merge", $"Automatic merging switched off: {reason}");
            await SafeCommentAsync(run, context,
                NeedsText("Automatic merging is switched off for this project.", [reason], context)
                + $"\n\nRepair or revert the change, then switch it on again with `specsmelter resume --project {context.Name}`. Until then people merge.",
                cancellationToken);
        }
    }
}
