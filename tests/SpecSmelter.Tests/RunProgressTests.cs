using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Engine;

namespace SpecSmelter.Tests;

public sealed class RunProgressTests
{
    private static readonly DateTimeOffset Pushed = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    private static ProjectOptions Project(string mode = "on", bool gates = true, bool ciFirst = false) =>
        new() { Name = "demo", Repository = new RepositoryOptions { BaseBranch = "trunk" }, CiBeforeReview = ciFirst, AutoMerge = new AutoMergeOptions { Mode = mode }, Gates = gates ? [new GateOptions { Name = "test", Run = "make test" }] : [] };

    private static RunRecord Run(FactoryState state, RunPhase phase, AutoMergeRecord? merge = null) => new()
    {
        RunId = "r1",
        Project = "demo",
        WorkItemId = "12",
        State = state,
        Phase = phase,
        PullRequestNumber = 7,
        PushedCommit = "c1",
        PushedAt = Pushed,
        AutoMerge = merge,
    };

    private static RunProgress Waiting(MergeWait wait, string reason = "Because.") =>
        RunProgress.Of(Run(FactoryState.Published, RunPhase.WaitingForMerge, new AutoMergeRecord { Commit = "c1", Waits = [wait], Reasons = [reason] }), Project(), new SignalOptions(), waitsForCi: false)!;

    private static string Steps(RunProgress progress) => string.Join(" ", progress.Steps.Select(s => $"{s.Name}:{s.State}"));

    [Theory]
    [InlineData(FactoryState.Running, RunPhase.Implementing, "Implement:Active Gates:Todo Review:Todo CI:Todo Merge:Todo")]
    [InlineData(FactoryState.Running, RunPhase.Gating, "Implement:Done Gates:Active Review:Todo CI:Todo Merge:Todo")]
    [InlineData(FactoryState.Review, RunPhase.Reviewing, "Implement:Done Gates:Done Review:Active CI:Todo Merge:Todo")]
    [InlineData(FactoryState.Review, RunPhase.WaitingForLimit, "Implement:Done Gates:Done Review:Active CI:Todo Merge:Todo")]
    public void Shows_the_step_a_run_is_at(FactoryState state, RunPhase phase, string steps)
    {
        var progress = RunProgress.Of(Run(state, phase), Project(), new SignalOptions(), waitsForCi: false)!;
        Assert.Equal(steps, Steps(progress));
        Assert.False(progress.NeedsPerson);
        Assert.NotNull(progress.Next);
    }

    [Theory]
    [InlineData("on")]
    [InlineData("off")]
    public void Does_not_say_that_the_review_approved_what_a_person_accepted(string mode)
    {
        var run = Run(FactoryState.Published, RunPhase.WaitingForMerge);
        Assert.Contains("review approved", RunProgress.Of(run, Project(mode), new SignalOptions())!.Detail, StringComparison.Ordinal);

        run.Refusal = new ReviewRefusal { Commit = "c1", ChangeId = "change-1", AcceptedBy = "alice" };
        Assert.Equal("alice accepted the findings of the review.", RunProgress.Of(run, Project(mode), new SignalOptions())!.Detail);
    }

    [Theory]
    [InlineData(MergeWait.ChecksStarting, "CI to start its tests", "CI:Active", "Merge into trunk")]
    [InlineData(MergeWait.ChecksRunning, "CI is testing the pull request", "CI:Active", "Merge into trunk")]
    [InlineData(MergeWait.BaseTested, "Waiting for the tests on trunk", "CI:Done Merge:Active", "up to date with trunk")]
    [InlineData(MergeWait.Turn, "its turn", "CI:Done Merge:Active", "up to date with trunk")]
    public void Says_what_the_merge_waits_for_and_what_follows(MergeWait wait, string now, string steps, string next)
    {
        var progress = Waiting(wait);
        Assert.Contains(now, progress.Now, StringComparison.Ordinal);
        Assert.Contains(steps, Steps(progress), StringComparison.Ordinal);
        Assert.Contains(next, progress.Next, StringComparison.Ordinal);
        Assert.Equal(wait != MergeWait.Turn, progress.AtNextPoll);
        Assert.Equal(wait == MergeWait.ChecksStarting ? Pushed.AddMinutes(2) : null, progress.Until);
    }

    [Theory]
    [InlineData(FactoryState.Running, RunPhase.Gating, true, "Implement:Done Gates:Active CI:Todo Review:Todo Merge:Todo")]
    [InlineData(FactoryState.Running, RunPhase.Gating, false, "Implement:Active CI:Todo Review:Todo Merge:Todo")]
    [InlineData(FactoryState.Review, RunPhase.WaitingForChecks, false, "Implement:Done CI:Active Review:Todo Merge:Todo")]
    [InlineData(FactoryState.Review, RunPhase.Reviewing, false, "Implement:Done CI:Done Review:Active Merge:Todo")]
    public void With_CI_first_the_review_comes_after_it(FactoryState state, RunPhase phase, bool gates, string steps) =>
        Assert.Equal(steps, Steps(RunProgress.Of(Run(state, phase), Project(gates: gates, ciFirst: true), new SignalOptions())!));

    [Fact]
    public void CI_and_review_are_one_step_when_they_run_together()
    {
        var run = Run(FactoryState.Review, RunPhase.Reviewing);
        Assert.Equal("Implement:Done CI + review:Active Merge:Todo", Steps(RunProgress.Of(run, Project(gates: false), new SignalOptions())!));

        run.Phase = RunPhase.WaitingForChecks;
        run.Verdict = new ReviewResult { Verdict = "approve" };
        Assert.StartsWith("The review approved the change", RunProgress.Of(run, Project(gates: false), new SignalOptions())!.Now, StringComparison.Ordinal);
    }

    [Fact]
    public void Names_every_review_of_the_round_and_what_it_does()
    {
        var run = Run(FactoryState.Review, RunPhase.Reviewing);
        Assert.Null(RunProgress.Of(run, Project(), new SignalOptions())!.Reviews);

        run.ReviewHarness = "claude";
        run.ReviewModel = "opus";
        var small = new ReviewFinding { Severity = "minor", Message = "A typo." };
        var big = new ReviewFinding { Severity = "major", Message = "No permission check." };
        run.CurrentReviews =
        [
            new() { Name = ReviewRun.General, ThreadId = "t1", ThreadLink = "link-1" },

            // Small remarks do not refuse a change, whatever the reviewer calls it.
            new() { Name = "docs", Harness = "codex", ThreadId = "t2", ThreadLink = "link-2", Result = new ReviewResult { Verdict = "changes", Findings = [small] } },
            new() { Name = "security", Harness = "codex", Model = "gpt", ThreadId = "t3", Result = new ReviewResult { Verdict = "changes", Findings = [small, big] } },
            new() { Name = "styles", Harness = "codex", ThreadId = "t4", RetryAt = Pushed },

            // Its agent was lost, so the old thread is not the one that will do the review.
            new() { Name = "web-api", Harness = "codex", ThreadLink = "link-5" },
        ];
        ReviewProgress[] expected =
        [
            new("general", "claude opus", ReviewState.Running, ThreadLink: "link-1"),
            new("docs", "codex", ReviewState.Approved, 1, ThreadLink: "link-2"),
            new("security", "codex gpt", ReviewState.Refused, 2),
            new("styles", "codex", ReviewState.UsageLimit, Until: Pushed),
            new("web-api", "codex", ReviewState.Waiting),
        ];
        Assert.Equal(expected, RunProgress.Of(run, Project(), new SignalOptions())!.Reviews);

        // The reviews of the last round stay in the record; after publishing they are history.
        run.State = FactoryState.Published;
        run.Phase = RunPhase.WaitingForMerge;
        Assert.Null(RunProgress.Of(run, Project(), new SignalOptions())!.Reviews);
    }

    [Fact]
    public void Shows_what_CI_found_and_that_the_merge_waits_for_CI_too()
    {
        var run = Run(FactoryState.Running, RunPhase.Repairing);
        run.ChecksNote = "Red: test.";
        var repair = RunProgress.Of(run, Project(), new SignalOptions())!;
        Assert.Equal(("The agent repairs what CI found", "Red: test."), (repair.Now, repair.Detail));

        var merge = new AutoMergeRecord { Commit = "c1", Waits = [MergeWait.ChecksRunning], Reasons = ["CI is still running: test."] };
        var waiting = RunProgress.Of(Run(FactoryState.Published, RunPhase.WaitingForMerge, merge), Project(), new SignalOptions())!;
        Assert.Contains("CI + review:Done Merge:Active", Steps(waiting), StringComparison.Ordinal);
    }

    [Fact]
    public void Says_when_a_person_is_needed_and_why()
    {
        Assert.True(Waiting(MergeWait.BaseRed, "The base branch is red: ci.").NeedsPerson);

        var merge = new AutoMergeRecord { Commit = "c1", Verdict = AutoMergeVerdict.Person, Reasons = [AutoMergeRules.NotReleased] };
        var released = RunProgress.Of(Run(FactoryState.Published, RunPhase.WaitingForMerge, merge), Project(), new SignalOptions(), waitsForCi: false)!;
        Assert.Equal((true, "A person has to merge pull request #7"), (released.NeedsPerson, released.Now));
        Assert.Contains("set `auto-merge` on the ticket", released.Detail, StringComparison.Ordinal);

        var people = RunProgress.Of(Run(FactoryState.Published, RunPhase.WaitingForMerge), Project("off"), new SignalOptions(), waitsForCi: false)!;
        Assert.Equal("Implement:Done Gates:Done Review:Done Merge:Person", Steps(people));
    }

    [Fact]
    public void A_pull_request_that_has_the_base_branch_already_only_waits_for_its_tests()
    {
        var merge = new AutoMergeRecord { Commit = "c1", Waits = [MergeWait.BaseTested], Reasons = ["Because."], UntestedBase = "b1" };
        var progress = RunProgress.Of(Run(FactoryState.Published, RunPhase.WaitingForMerge, merge), Project(), new SignalOptions(), waitsForCi: false)!;
        Assert.Equal(("Waiting for the tests on trunk", "Because.", "Merge into trunk."), (progress.Now, progress.Detail, progress.Next));

        merge.RedCommit = "c2";
        progress = RunProgress.Of(Run(FactoryState.Published, RunPhase.WaitingForMerge, merge), Project(), new SignalOptions(), waitsForCi: false)!;
        Assert.Contains("If trunk is green, the agent repairs the change", progress.Next, StringComparison.Ordinal);
    }

    [Fact]
    public void A_verdict_about_an_older_commit_is_not_shown()
    {
        var merge = new AutoMergeRecord { Commit = "c0", Verdict = AutoMergeVerdict.Passed, BranchUpdates = 1 };
        Assert.Equal("Waiting for CI", RunProgress.Of(Run(FactoryState.Published, RunPhase.WaitingForMerge, merge), Project(), new SignalOptions(), waitsForCi: false)!.Now);
    }

    [Theory]
    [InlineData(FactoryState.Done)]
    [InlineData(FactoryState.NeedsHuman)]
    public void Runs_that_are_over_or_with_a_person_have_none(FactoryState state) =>
        Assert.Null(RunProgress.Of(Run(state, RunPhase.Finished), null, new SignalOptions(), waitsForCi: false));
}
