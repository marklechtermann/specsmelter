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
/// turns red after one, automatic merging switches itself off. While the base branch is tested after a
/// merge, the next pull request already takes it in, so that both test runs happen at the same time.
/// </summary>
public sealed partial class FactoryEngine
{
    private const int MaxBranchUpdates = 5;
    private const int MaxAutoMergeComments = 5;

    /// <summary>How often the host is asked again in a row when it says "not now". After that a person is told.</summary>
    private const int MaxMergeTries = 5;

    /// <summary>After the host took the request, or refused it for good, the engine waits this long before it asks again.</summary>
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

    /// <summary>Whether red tests of a pull request may come from the base branch it took in.</summary>
    private enum BaseBlame
    {
        /// <summary>The base branch is not the reason; the change is.</summary>
        No,

        /// <summary>The base branch is red, or its tests have not ended.</summary>
        Possible,

        /// <summary>The base branch is repaired and was taken in again; the tests start over.</summary>
        Handled,
    }

    /// <summary>The merge whose effect on the base branch is not known yet.</summary>
    /// <param name="Merged">The host said that it is done, so the base branch has it.</param>
    private sealed record MergeWatch(string RunId, string Url, string? Commit, DateTimeOffset Since, bool Merged = false);

    private async Task ConsiderAutoMergeAsync(RunRecord run, ProjectContext context, PullRequestDetails details, CancellationToken cancellationToken)
    {
        var shadow = context.Options.AutoMerge.Mode == AutoMergeModes.Shadow;
        var record = run.AutoMerge ??= new AutoMergeRecord();
        if (record.RequestedCommit == details.HeadCommit && _time.GetUtcNow() < record.NextTryAt)
        {
            return;
        }

        // One that waited for its merge before needs the base branch now too. Another one may turn out to be none of SpecSmelter's business.
        var began = _time.GetUtcNow();
        var reading = context.Tracker.GetAsync(run.WorkItemId, cancellationToken);
        var fetched = record.WaitingSince is not null;
        await Task.WhenAll(reading, fetched ? FetchAsync(context, cancellationToken) : Task.CompletedTask);

        // Whoever may edit the ticket may name another parent. The release of that spec was not meant for this change.
        var item = await reading;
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

        if (!fetched)
        {
            await FetchAsync(context, cancellationToken);
        }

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
            Expected = await ExpectedChecksAsync(context, cancellationToken),
        };

        MergeChoice choice;
        using (await _merging.EnterAsync(context.Name, cancellationToken))
        {
            // The other pull requests of the project decide at the same time. From here on only one does.
            choice = await ChooseAsync(run, context, facts, worktree, shadow, cancellationToken);
            Decide(run, details, choice.Decision);
            if (choice.Updates)
            {
                TakeTurn(run, context);
            }
            else if (!shadow && choice.Decision.Verdict == AutoMergeVerdict.Passed)
            {
                choice = choice with { Outcome = await AskToMergeAsync(run, context, details, releasedBy!, cancellationToken) };
            }
        }

        if (shadow)
        {
            await ReportAsync(run, context, details, choice.Decision, ShadowNote(releasedBy, releaseProblem, choice.Behind, _config.Signals.AutoMerge), cancellationToken);
        }
        else if (choice.Updates)
        {
            if (ReadWatch(context)?.Since >= began)
            {
                // The merge happened while this run was looked at. Without it the update would be for nothing.
                await FetchAsync(context, cancellationToken);
            }

            await UpdateBranchAsync(run, context, details, worktree, choice.Behind, choice.Early, cancellationToken);
        }
        else if (choice.Outcome is { } outcome)
        {
            await AfterRequestAsync(run, context, details, outcome, cancellationToken);
        }
        else
        {
            await ReportAsync(run, context, details, choice.Decision, null, cancellationToken);
        }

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

    /// <summary>What happens with a pull request now.</summary>
    /// <param name="Behind">Commits of the base branch that it does not have.</param>
    /// <param name="Updates">It takes in the base branch.</param>
    /// <param name="Early">The tests on the base branch have not ended yet.</param>
    /// <param name="Outcome">What the host said, if it was asked to merge.</param>
    private sealed record MergeChoice(AutoMergeDecision Decision, int Behind, bool Updates, bool Early, MergeOutcome? Outcome = null);

    /// <summary>Compares the pull request with the base branch and with the others that want to be merged. Called by one run of the project at a time.</summary>
    private async Task<MergeChoice> ChooseAsync(RunRecord run, ProjectContext context, AutoMergeFacts facts, string worktree, bool shadow, CancellationToken cancellationToken)
    {
        // A merge that this pull request asked for itself does not hold it up: the host said that it did not happen.
        var watch = ReadWatch(context) is { } read && read.RunId != run.RunId ? read : null;
        var merged = watch is null ? null : _store.Get(watch.RunId);
        facts = facts with { MergeInProgress = watch is null ? null : NameOf(watch, merged) };
        var decision = AutoMergeRules.Decide(facts);
        if (decision.Person.Count == 0)
        {
            var tip = await _git.CommitAsync(worktree, context.BaseRef, cancellationToken);
            decision = AutoMergeRules.Decide(facts with { BaseChecks = await context.GitHost.GetCommitChecksAsync(context.Options.Repository.BaseBranch, tip, cancellationToken) });
        }

        var behind = await _git.CommitsBehindAsync(worktree, context.BaseRef, cancellationToken);

        // The base branch has the last merge, and only its tests are missing: they and those of this pull request can run at the same time.
        var early = decision.Waits.Contains(MergeWait.BaseTested) && (watch!.Merged || merged?.State != FactoryState.Published);

        // What the host says about a merge counts for the commit after the update; that is asked for later.
        var ready = decision.Person.Count == 0 && decision.Waits.All(w => w == MergeWait.Host || (w == MergeWait.BaseTested && early));
        if (shadow || behind == 0 || !ready)
        {
            return new MergeChoice(decision, behind, Updates: false, early);
        }

        AutoMergeDecision? instead = null;
        if (run.AutoMerge!.BranchUpdates >= MaxBranchUpdates)
        {
            instead = new AutoMergeDecision([$"The base branch moved on {MaxBranchUpdates} times while this pull request was tested."], []);
        }
        else if (await LeftoverFilesAsync(worktree, cancellationToken) is { } leftover)
        {
            instead = new AutoMergeDecision([leftover], []);
        }
        else if (BeforeInQueue(context, run, _store.OpenRuns()) is [var first, .. var others])
        {
            // Only one can be merged next, and that makes the others outdated again.
            var more = others.Count == 0 ? "" : string.Create(CultureInfo.InvariantCulture, $", and {others.Count} more before this one");
            instead = new AutoMergeDecision([], [$"Pull request #{first.PullRequestNumber} is merged first{more}. After that, this one is brought up to date and tested again."]) { Waits = [MergeWait.Turn] };
        }

        return new MergeChoice(instead ?? decision, behind, Updates: instead is null, early);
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
        record.WaitingSince = decision.Verdict == AutoMergeVerdict.Person ? null : record.WaitingSince ?? _time.GetUtcNow();
        if (record.Verdict == decision.Verdict && record.Commit == details.HeadCommit && record.Reasons.SequenceEqual(reasons))
        {
            _store.Save(run);
            return;
        }

        record.Verdict = decision.Verdict;
        record.Reasons = reasons;
        record.Waits = [.. decision.Waits];
        record.Commit = details.HeadCommit;
        record.ChangedAt = _time.GetUtcNow();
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
        if (decision.Verdict == AutoMergeVerdict.Waiting || details.SummaryPending || details.Checks.Any(c => c.State == CheckState.Pending) || record.Comments >= MaxAutoMergeComments)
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
        && !(ReadWatch(context) is { Merged: true } watch && watch.RunId == turn.RunId)
        && _store.Get(turn.RunId) is { State: FactoryState.Published, PullRequestNote: null, AutoMerge: { Verdict: not AutoMergeVerdict.Person } merge } first
        && (merge.RedCommit is null || merge.UntestedBase is not null)
            ? first
            : null;

    /// <summary>
    /// The pull requests that go before this one: first the one that is on its way, then those that are
    /// ready and wait longer. Empty when it is this one's turn.
    /// </summary>
    private List<RunRecord> BeforeInQueue(ProjectContext context, RunRecord run, IReadOnlyList<RunRecord> open)
    {
        if (ReadTurn(context) is { } turn && turn.RunId == run.RunId && _time.GetUtcNow() - turn.Since < MergeTurnLasts)
        {
            return [];
        }

        var first = NextToMerge(context, run);
        var place = PlaceInQueue(run);
        var longer = open.Where(r => r.RunId != run.RunId && r.RunId != first?.RunId && r.Project == run.Project && OnlyWaitsForItsTurn(r) && PlaceInQueue(r).CompareTo(place) < 0).OrderBy(PlaceInQueue);
        return first is null ? [.. longer] : [first, .. longer];
    }

    private static (DateTimeOffset Since, int Number) PlaceInQueue(RunRecord run) => (run.AutoMerge?.WaitingSince ?? DateTimeOffset.MaxValue, run.PullRequestNumber ?? int.MaxValue);

    /// <summary>The one that follows when the given run is merged, if there is one.</summary>
    private static RunRecord? FirstAfter(ProjectContext context, string runId, IReadOnlyList<RunRecord> open) =>
        open.Where(r => r.RunId != runId && string.Equals(r.Project, context.Name, StringComparison.OrdinalIgnoreCase) && OnlyWaitsForItsTurn(r)).OrderBy(PlaceInQueue).FirstOrDefault();

    /// <summary>Its last look found nothing else in the way. One whose look failed holds up nobody.</summary>
    private static bool OnlyWaitsForItsTurn(RunRecord run) =>
        run is { State: FactoryState.Published, PullRequestNote: null, LastError: null, RetryAt: null, AutoMerge: { Verdict: AutoMergeVerdict.Waiting, RedCommit: null } merge }
        && merge.Commit == run.PushedCommit
        && merge.Waits.All(w => w is MergeWait.Turn or MergeWait.BaseTested or MergeWait.Host);

    private MergeTurn? ReadTurn(ProjectContext context) =>
        _store.GetSetting(MergeTurnKey(context.Name)) is { } json ? JsonSerializer.Deserialize<MergeTurn>(json, RunStore.Json) : null;

    private void TakeTurn(RunRecord run, ProjectContext context)
    {
        if (ReadTurn(context)?.RunId != run.RunId)
        {
            _store.SetSetting(MergeTurnKey(context.Name), JsonSerializer.Serialize(new MergeTurn(run.RunId, _time.GetUtcNow()), RunStore.Json));
        }
    }

    /// <summary>The change has to be tested together with the current base branch before it is merged.</summary>
    /// <param name="untested">The tests on the base branch have not ended yet.</param>
    private async Task UpdateBranchAsync(RunRecord run, ProjectContext context, PullRequestDetails details, string worktree, int behind, bool untested, CancellationToken cancellationToken)
    {
        Record(run.RunId, "auto-merge", string.Create(CultureInfo.InvariantCulture, $"The branch is {behind} commit(s) behind {context.BaseRef}; taking them in{(untested ? " while the tests there are still running" : "")}."));
        run.AutoMerge!.UntestedBase = untested ? await _git.CommitAsync(worktree, context.BaseRef, cancellationToken) : null;
        if (!await _git.MergeBaseAsync(worktree, context.BaseRef, cancellationToken))
        {
            await StartFollowUpAsync(run, context, new FollowUpReasons(Conflict: true, [], []), details, null, cancellationToken);
            return;
        }

        run.AutoMerge.BranchUpdates++;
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

        if (record.RedCommit == commit && await JudgeUntestedBaseAsync(run, context, new PullRequestDetails { Status = PullRequestStatus.Open }, cancellationToken) != BaseBlame.No)
        {
            return;
        }

        if (record.RedCommit == commit)
        {
            var failures = record.RedGates.Select(g => (g.Name, g.Log)).ToList();
            await StartFollowUpAsync(run, context, new FollowUpReasons(Conflict: false, failures, []), new PullRequestDetails { Status = PullRequestStatus.Open }, null, cancellationToken);
            return;
        }

        await PushAsync(run, context, cancellationToken);
    }

    /// <summary>
    /// A pull request that took in the base branch before the tests there had ended can be red without
    /// being the reason. The agent has nothing to repair then: SpecSmelter waits for the result, and when
    /// the base branch was red, it takes in the repaired one.
    /// </summary>
    private async Task<BaseBlame> JudgeUntestedBaseAsync(RunRecord run, ProjectContext context, PullRequestDetails details, CancellationToken cancellationToken)
    {
        if (run.AutoMerge is not { UntestedBase: { } taken } record)
        {
            return BaseBlame.No;
        }

        if (ReadWatch(context) is not null)
        {
            // Ends at the latest after BaseChecksEndWithin.
            return BaseBlame.Possible;
        }

        var branch = context.Options.Repository.BaseBranch;
        if (!(await context.GitHost.GetCommitChecksAsync(branch, taken, cancellationToken)).Any(c => c.State == CheckState.Failed))
        {
            record.UntestedBase = null;
            _store.Save(run);
            return BaseBlame.No;
        }

        if (run.WorktreePath is not { } worktree || !Directory.Exists(worktree))
        {
            return BaseBlame.Possible;
        }

        await FetchAsync(context, cancellationToken);
        var tip = await _git.CommitAsync(worktree, context.BaseRef, cancellationToken);
        if (tip == taken || record.BranchUpdates >= MaxBranchUpdates)
        {
            return BaseBlame.Possible;
        }

        var checks = await context.GitHost.GetCommitChecksAsync(branch, tip, cancellationToken);
        if (checks.Count == 0 || checks.Any(c => c.State is CheckState.Failed or CheckState.Pending) || await LeftoverFilesAsync(worktree, cancellationToken) is not null)
        {
            return BaseBlame.Possible;
        }

        using (await _merging.EnterAsync(context.Name, cancellationToken))
        {
            TakeTurn(run, context);
        }

        await UpdateBranchAsync(run, context, details, worktree, await _git.CommitsBehindAsync(worktree, context.BaseRef, cancellationToken), untested: false, cancellationToken);
        return BaseBlame.Handled;
    }

    private void WaitForBase(RunRecord run, ProjectContext context, PullRequestDetails details, MergeWatch watch) =>
        Decide(run, details, new AutoMergeDecision([],
            [$"CI is red, but this pull request already contains {context.Options.Repository.BaseBranch} with {NameOf(watch, _store.Get(watch.RunId))}, and the tests there have not ended yet. SpecSmelter waits for them to see where the failure comes from."])
        { Waits = [MergeWait.BaseTested] });

    private static string NameOf(MergeWatch watch, RunRecord? run) => run?.PullRequestNumber is > 0 and var number ? $"pull request #{number}" : watch.Url;

    // ------------------------------------------------------------------ the merge and what follows

    /// <summary>
    /// Asks the host to merge exactly this commit. The merge is noted before the host is asked: if the
    /// answer gets lost, nothing else is merged on top of a base branch that nobody knows.
    /// </summary>
    private async Task<MergeOutcome> AskToMergeAsync(RunRecord run, ProjectContext context, PullRequestDetails details, string releasedBy, CancellationToken cancellationToken)
    {
        var record = run.AutoMerge!;
        record.MergeTries = record.RequestedCommit == details.HeadCommit ? record.MergeTries : 0;
        record.RequestedCommit = details.HeadCommit;
        record.RequestedAt = _time.GetUtcNow();
        record.NextTryAt = null;
        record.Refused = false;
        _store.Save(run);
        StartWatchingBase(run, context, null);
        Record(run.RunId, "auto-merge", $"Merging commit {details.HeadCommit}, released by {releasedBy}.");

        MergeOutcome outcome;
        try
        {
            outcome = await context.GitHost.MergePullRequestAsync(PullRequestOf(run), details.HeadCommit, context.Options.AutoMerge.Method, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            outcome = new MergeOutcome(Merged: false, Accepted: false, ex.Message, MergeRefusal.Unknown);
        }

        if (outcome is { Merged: false, Accepted: false } && outcome.Kind != MergeRefusal.Unknown)
        {
            // Nothing was merged, so the others may go on.
            _store.SetSetting(MergeWatchKey(context.Name), null);
        }

        if (outcome.Merged)
        {
            // Whoever decides next, still in this round, can go on with the new base branch.
            StartWatchingBase(run, context, outcome.MergeCommit, merged: true);
            _handOvers.GetValueOrDefault(context.Name)?.TrySetResult(true);
        }

        return outcome;
    }

    private async Task AfterRequestAsync(RunRecord run, ProjectContext context, PullRequestDetails details, MergeOutcome outcome, CancellationToken cancellationToken)
    {
        var record = run.AutoMerge!;
        if (outcome.Merged)
        {
            await FinishMergedAsync(run, context, outcome.MergeCommit, cancellationToken);
            return;
        }

        if (outcome.Accepted)
        {
            // The host merges in the background; no other merge of the project starts meanwhile.
            record.NextTryAt = _time.GetUtcNow() + MergeRetryAfter;
            _store.Save(run);
            return;
        }

        if (outcome.Kind != MergeRefusal.Final && record.MergeTries < MaxMergeTries)
        {
            record.MergeTries++;
            record.Refused = outcome.Kind == MergeRefusal.NotNow;
            Decide(run, details, new AutoMergeDecision([], [$"The host did not merge yet: {outcome.Refusal} SpecSmelter looks again and tries once more ({record.MergeTries} of {MaxMergeTries})."]) { Waits = [MergeWait.Retry] });
            return;
        }

        // Not a merge of SpecSmelter, if a person merges it later.
        var decision = new AutoMergeDecision([$"The host refused the merge: {outcome.Refusal}"], []);
        record.NextTryAt = _time.GetUtcNow() + MergeRetryAfter;
        Decide(run, details, decision);
        await ReportAsync(run, context, details, decision, null, cancellationToken);
        record.Refused = outcome.Kind != MergeRefusal.Unknown;
        _store.Save(run);
    }

    private void StartWatchingBase(RunRecord run, ProjectContext context, string? commit, bool merged = false) =>
        _store.SetSetting(MergeWatchKey(context.Name), JsonSerializer.Serialize(new MergeWatch(run.RunId, run.PullRequestUrl ?? "", commit, _time.GetUtcNow(), merged), RunStore.Json));

    private MergeWatch? ReadWatch(ProjectContext context) =>
        _store.GetSetting(MergeWatchKey(context.Name)) is { } json ? JsonSerializer.Deserialize<MergeWatch>(json, RunStore.Json) : null;

    /// <summary>
    /// The checks a new commit should get. It only shortens a wait, so an answer that is missing is no
    /// error: SpecSmelter then waits as long as for a repository it does not know.
    /// </summary>
    private async Task<ExpectedChecks> ExpectedChecksAsync(ProjectContext context, CancellationToken cancellationToken)
    {
        // Runs ask at the same time. The first one reads, the others use its answer.
        using var alone = await _askingForChecks.EnterAsync(context.Name, cancellationToken);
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
        if (run?.State == FactoryState.Published && !watch.Merged)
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
            var commit = watch.Commit;
            if (commit is null)
            {
                await FetchAsync(context, cancellationToken);
                commit = await _git.CommitAsync(context.Options.Repository.LocalPath, context.BaseRef, cancellationToken);
            }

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
