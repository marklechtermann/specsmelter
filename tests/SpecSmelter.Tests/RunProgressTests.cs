using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Engine;

namespace SpecSmelter.Tests;

public sealed class RunProgressTests
{
    private static readonly DateTimeOffset Pushed = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    private static ProjectOptions Project(string mode = "on") =>
        new() { Name = "demo", Repository = new RepositoryOptions { BaseBranch = "trunk" }, AutoMerge = new AutoMergeOptions { Mode = mode } };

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
        RunProgress.Of(Run(FactoryState.Published, RunPhase.WaitingForMerge, new AutoMergeRecord { Commit = "c1", Waits = [wait], Reasons = [reason] }), Project(), new SignalOptions())!;

    private static string Steps(RunProgress progress) => string.Join(" ", progress.Steps.Select(s => $"{s.Name}:{s.State}"));

    [Theory]
    [InlineData(FactoryState.Running, RunPhase.Implementing, "Implement:Active Gates:Todo Review:Todo CI:Todo Merge:Todo")]
    [InlineData(FactoryState.Running, RunPhase.Gating, "Implement:Done Gates:Active Review:Todo CI:Todo Merge:Todo")]
    [InlineData(FactoryState.Review, RunPhase.Reviewing, "Implement:Done Gates:Done Review:Active CI:Todo Merge:Todo")]
    [InlineData(FactoryState.Review, RunPhase.WaitingForLimit, "Implement:Done Gates:Done Review:Active CI:Todo Merge:Todo")]
    public void Shows_the_step_a_run_is_at(FactoryState state, RunPhase phase, string steps)
    {
        var progress = RunProgress.Of(Run(state, phase), Project(), new SignalOptions())!;
        Assert.Equal(steps, Steps(progress));
        Assert.False(progress.NeedsPerson);
        Assert.NotNull(progress.Next);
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
        Assert.True(progress.AtNextPoll);
        Assert.Equal(wait == MergeWait.ChecksStarting ? Pushed.AddMinutes(2) : null, progress.Until);
    }

    [Fact]
    public void Says_when_a_person_is_needed_and_why()
    {
        Assert.True(Waiting(MergeWait.BaseRed, "The base branch is red: ci.").NeedsPerson);

        var merge = new AutoMergeRecord { Commit = "c1", Verdict = AutoMergeVerdict.Person, Reasons = [AutoMergeRules.NotReleased] };
        var released = RunProgress.Of(Run(FactoryState.Published, RunPhase.WaitingForMerge, merge), Project(), new SignalOptions())!;
        Assert.Equal((true, "A person has to merge pull request #7"), (released.NeedsPerson, released.Now));
        Assert.Contains("set `auto-merge` on the ticket", released.Detail, StringComparison.Ordinal);

        var people = RunProgress.Of(Run(FactoryState.Published, RunPhase.WaitingForMerge), Project("off"), new SignalOptions())!;
        Assert.Equal("Implement:Done Gates:Done Review:Done Merge:Person", Steps(people));
    }

    [Fact]
    public void A_verdict_about_an_older_commit_is_not_shown()
    {
        var merge = new AutoMergeRecord { Commit = "c0", Verdict = AutoMergeVerdict.Passed, BranchUpdates = 1 };
        Assert.Equal("Waiting for CI", RunProgress.Of(Run(FactoryState.Published, RunPhase.WaitingForMerge, merge), Project(), new SignalOptions())!.Now);
    }

    [Theory]
    [InlineData(FactoryState.Done)]
    [InlineData(FactoryState.NeedsHuman)]
    public void Runs_that_are_over_or_with_a_person_have_none(FactoryState state) =>
        Assert.Null(RunProgress.Of(Run(state, RunPhase.Finished), null, new SignalOptions()));
}
