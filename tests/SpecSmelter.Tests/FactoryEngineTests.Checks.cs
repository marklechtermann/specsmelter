using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Engine;
using SpecSmelter.Core.Runners;

namespace SpecSmelter.Tests;

/// <summary>CI on the draft pull request, at the same time as the review or before it.</summary>
public sealed partial class FactoryEngineTests
{
    private static CheckInfo Check(CheckState state, string name = "test") => new(name, name, state);

    /// <summary>The agent is done and the draft is pushed; CI has the given checks.</summary>
    private static async Task<Factory> DraftAsync(CheckInfo[] checks, Action<FactoryConfig>? configure = null, bool ciFirst = true)
    {
        var f = new Factory(c =>
        {
            c.Factory.ChecksWaitMinutes = 60;
            configure?.Invoke(c);
        }, p => (p.Gates, p.CiBeforeReview) = ([], ciFirst));
        Show(f, checks);
        f.Host.Expected = new ExpectedChecks([], ["test"], [], 3);
        f.AddTicket("12");
        await f.TickAsync();
        f.Runner.FinishImplementation();
        await f.TickAsync();
        return f;
    }

    private static void Show(Factory f, params CheckInfo[] checks) => f.Host.Details = f.Host.Details with { Checks = checks };

    private static int ReviewsStarted(Factory f) => f.Runner.Starts.Count(s => s.Request.Role == AgentRole.Review);

    [Fact]
    public async Task The_review_waits_until_CI_is_green()
    {
        using var f = await DraftAsync([Check(CheckState.Pending)]);
        await f.WorkAsync(TimeSpan.FromMinutes(20));
        Assert.Equal((FactoryState.Review, RunPhase.WaitingForChecks), (f.SingleRun().State, f.SingleRun().Phase));
        Assert.Equal("CI is still running: test.", f.SingleRun().ChecksNote);
        Assert.Equal(0, ReviewsStarted(f));

        Show(f, Check(CheckState.Passed));
        await f.TickWithPollAsync();
        Assert.Equal((RunPhase.Reviewing, 1), (f.SingleRun().Phase, ReviewsStarted(f)));
    }

    [Fact]
    public async Task Green_checks_count_only_when_the_host_has_summed_them_up()
    {
        using var f = await DraftAsync([Check(CheckState.Pending)]);
        f.Host.Details = f.Host.Details with { Checks = [Check(CheckState.Passed)], SummaryPending = true };
        await f.TickWithPollAsync();
        Assert.Equal("The host has not summed up the checks of the pull request yet.", f.SingleRun().ChecksNote);
        Assert.Equal(0, ReviewsStarted(f));

        f.Host.Details = f.Host.Details with { SummaryPending = false };
        await f.TickWithPollAsync();
        Assert.Equal(1, ReviewsStarted(f));
    }

    [Fact]
    public async Task Red_CI_goes_back_to_the_agent_without_a_review()
    {
        using var f = await DraftAsync([Check(CheckState.Failed)]);
        var run = f.SingleRun();
        Assert.Equal((FactoryState.Running, RunPhase.Repairing, 1), (run.State, run.Phase, run.RepairRound));
        Assert.Contains("log of test: expected 200 but was 500", f.Runner.Sent[^1].Message, StringComparison.Ordinal);
        Assert.Equal("thread-1", f.Runner.Sent[^1].ThreadId);

        f.Git.Head = "c2";
        Show(f, Check(CheckState.Passed));
        f.Runner.FinishImplementation();
        await f.TickAsync();
        Assert.Equal((RunPhase.Reviewing, 1), (f.SingleRun().Phase, ReviewsStarted(f)));
        Assert.Null(f.SingleRun().ChecksNote);
    }

    [Fact]
    public async Task CI_that_stays_red_ends_with_a_person()
    {
        using var f = await DraftAsync([Check(CheckState.Failed)], c => c.Factory.RepairRounds = 1);
        f.Runner.FinishImplementation();
        await f.TickAsync();
        Assert.Equal(FactoryState.NeedsHuman, f.SingleRun().State);
        Assert.Contains("CI is red (test)", f.SingleRun().Question, StringComparison.Ordinal);
        Assert.Equal(0, ReviewsStarted(f));
    }

    [Fact]
    public async Task Waiting_for_CI_has_a_limit_and_is_no_working_time()
    {
        using var f = await DraftAsync([Check(CheckState.Pending)], c => c.Factory.RunTimeoutMinutes = 30);
        await f.WorkAsync(TimeSpan.FromMinutes(59));
        Assert.Equal(RunPhase.WaitingForChecks, f.SingleRun().Phase);

        await f.WorkAsync(TimeSpan.FromMinutes(4));
        Assert.Equal((FactoryState.Review, RunPhase.Reviewing, 1), (f.SingleRun().State, f.SingleRun().Phase, ReviewsStarted(f)));
    }

    [Fact]
    public async Task A_restart_goes_on_waiting()
    {
        using var f = await DraftAsync([Check(CheckState.Pending)]);
        Show(f, Check(CheckState.Passed));
        f.Time.Advance(TimeSpan.FromSeconds(61));
        await f.Restarted().TickAsync(Factory.Ct);
        Assert.Equal(1, ReviewsStarted(f));
    }

    // ------------------------------------------------------------------ at the same time

    [Fact]
    public async Task CI_and_the_review_run_at_the_same_time_and_both_must_be_green()
    {
        using var f = await DraftAsync([Check(CheckState.Pending)], ciFirst: false);
        Assert.Equal((RunPhase.Reviewing, 1), (f.SingleRun().Phase, ReviewsStarted(f)));

        f.Runner.FinishReview("approve");
        await f.TickAsync();
        await f.WorkAsync(TimeSpan.FromMinutes(5));
        Assert.Equal((FactoryState.Review, RunPhase.WaitingForChecks), (f.SingleRun().State, f.SingleRun().Phase));
        Assert.False(f.Host.Published);
        Assert.Single(f.Host.PullRequestComments);

        Show(f, Check(CheckState.Passed));
        await f.TickWithPollAsync();
        Assert.Equal((FactoryState.Published, 1), (f.SingleRun().State, ReviewsStarted(f)));
        Assert.Contains(f.Tracker.Comments, c => c.Text.Contains("CI is green.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Findings_go_to_the_agent_together_with_red_checks()
    {
        using var f = await DraftAsync([Check(CheckState.Failed), Check(CheckState.Pending, "slow")], ciFirst: false);
        f.Runner.FinishReview("changes", ("major", "Null input crashes the handler."));
        await f.TickAsync();

        // The slow check does not matter any more: the code changes anyway.
        var message = f.Runner.Sent[^1].Message;
        Assert.Contains("Null input crashes the handler.", message, StringComparison.Ordinal);
        Assert.Contains("log of test: expected 200 but was 500", message, StringComparison.Ordinal);
        Assert.Equal((FactoryState.Running, RunPhase.Fixing), (f.SingleRun().State, f.SingleRun().Phase));
        Assert.Equal("CI is red too: test.", f.SingleRun().ChecksNote);
    }

    [Fact]
    public async Task Red_CI_after_an_approval_is_repaired_and_reviewed_again_but_not_forever()
    {
        using var f = await DraftAsync([Check(CheckState.Failed)], ciFirst: false);
        for (var round = 1; round <= 2; round++)
        {
            f.Runner.FinishReview("approve");
            await f.TickAsync();
            Assert.Equal((FactoryState.Running, RunPhase.Repairing, round), (f.SingleRun().State, f.SingleRun().Phase, f.SingleRun().RepairRound));
            f.Runner.FinishImplementation();
            await f.TickAsync();
            Assert.Equal(round + 1, ReviewsStarted(f));
        }

        f.Runner.FinishReview("approve");
        await f.TickAsync();
        Assert.Equal(FactoryState.NeedsHuman, f.SingleRun().State);
        Assert.False(f.Host.Published);
    }

    [Fact]
    public async Task CI_without_a_result_is_named_when_the_pull_request_is_published()
    {
        using var f = await DraftAsync([Check(CheckState.Pending)], c => c.Factory.ChecksWaitMinutes = 5, ciFirst: false);
        f.Runner.FinishReview("approve");
        await f.WorkAsync(TimeSpan.FromMinutes(7));
        Assert.Equal(FactoryState.Published, f.SingleRun().State);
        Assert.Contains(f.Tracker.Comments, c => c.Text.Contains("CI gave no result: CI did not end within 5 minutes (test).", StringComparison.Ordinal));
    }

    private static DraftChecks Decide(int minutes, ExpectedChecks expected, string head = "c1", string? problem = null, params CheckInfo[] checks) =>
        DraftChecks.Decide(
            new RunRecord { RunId = "r1", Project = "demo", WorkItemId = "12", PushedCommit = "c1", PushedAt = DateTimeOffset.UnixEpoch },
            new PullRequestDetails { Status = PullRequestStatus.Draft, HeadCommit = head, Checks = checks, ChecksProblem = problem },
            expected, DateTimeOffset.UnixEpoch.AddMinutes(minutes), TimeSpan.FromMinutes(60));

    [Fact]
    public void Decides_what_CI_says_before_the_review()
    {
        var known = new ExpectedChecks([], ["test", "lint"], [], 3);
        var test = Check(CheckState.Passed);
        var lint = Check(CheckState.Passed, "lint");

        // Checks appear one after the other: a failure waits for the rest, so the agent sees all at once.
        Assert.Equal(ChecksAnswer.Wait, Decide(0, known, checks: [Check(CheckState.Failed)]).Answer);
        Assert.Equal(ChecksAnswer.Red, Decide(0, known, checks: [Check(CheckState.Failed), lint]).Answer);
        Assert.Equal(ChecksAnswer.Green, Decide(0, known, checks: [test, lint]).Answer);

        // The host still shows the commit before the push.
        Assert.Equal(ChecksAnswer.Wait, Decide(0, known, head: "c0", checks: [Check(CheckState.Failed), lint]).Answer);

        // A new repository gets the time to show its checks; one that never had any does not need it.
        Assert.Equal(ChecksAnswer.Wait, Decide(1, ExpectedChecks.None, checks: [test]).Answer);
        Assert.Equal(ChecksAnswer.Green, Decide(2, ExpectedChecks.None, checks: [test]).Answer);
        Assert.Equal(ChecksAnswer.Unknown, Decide(2, ExpectedChecks.None).Answer);
        Assert.Equal(ChecksAnswer.Unknown, Decide(0, new ExpectedChecks([], [], [], 3)).Answer);

        Assert.Contains("draft", Decide(3, known, checks: [Check(CheckState.Skipped)]).Text, StringComparison.Ordinal);
        Assert.Equal(ChecksAnswer.Unknown, Decide(3, known, checks: [test, Check(CheckState.Stopped, "lint")]).Answer);
        Assert.Equal("no permission", Decide(3, known, problem: "no permission", checks: [test]).Text);
        Assert.Equal(ChecksAnswer.Unknown, Decide(60, known, checks: [Check(CheckState.Pending)]).Answer);
    }
}
