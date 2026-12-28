using Microsoft.Extensions.Logging.Abstractions;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Engine;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Tests;

// What happens at the same time in one round, and what is kept apart. ChaosTests mixes all of it.
public sealed partial class FactoryEngineTests
{
    /// <summary>Everybody who comes waits until the given number is there. So the steps really run at the same time.</summary>
    private static Func<CancellationToken, Task> MeetingOf(int count)
    {
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var here = 0;
        return async ct =>
        {
            if (Interlocked.Increment(ref here) >= count)
            {
                all.TrySetResult();
            }

            await all.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
        };
    }

    private static async Task<Factory> PublishedAsync(Factory f, params string[] tickets)
    {
        f.Host.HeadOf = pr => f.Store.Recent().Single(r => r.PullRequestNumber == pr.Number).PushedCommit;
        foreach (var id in tickets)
        {
            await f.PublishAsync(id, inSpec: false);
        }

        return f;
    }

    [Fact]
    public async Task Asking_for_a_poll_during_a_round_is_not_lost()
    {
        using var f = new Factory();
        f.AddTicket("12", inSpec: false);
        await f.TickAsync();
        f.Runner.FinishImplementation();
        var started = new TaskCompletionSource();
        var ends = new TaskCompletionSource();
        f.Gate.BeforeEnd = async _ =>
        {
            started.SetResult();
            await ends.Task;
        };
        var round = f.TickAsync();
        await started.Task;

        Assert.True(f.Engine.IsWorking);
        f.AddTicket("13", inSpec: false);
        f.Engine.Wake(forcePoll: true);
        ends.SetResult();
        await round;
        Assert.False(f.Engine.IsWorking);
        Assert.Null(f.Store.OpenRunFor("demo", "13"));

        // No time has passed, so only the wish makes this round poll.
        await f.TickAsync();
        Assert.Equal(FactoryState.Running, f.Store.OpenRunFor("demo", "13")!.State);
    }

    [Fact]
    public async Task A_poll_that_was_cut_off_is_made_up_for()
    {
        using var f = new Factory();
        await f.TickAsync();
        f.AddTicket("12", inSpec: false);
        using var stop = new CancellationTokenSource();
        f.Tracker.Searching = () =>
        {
            stop.Cancel();
            stop.Token.ThrowIfCancellationRequested();
        };
        f.Engine.Wake(forcePoll: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Engine.TickAsync(stop.Token));
        Assert.Null(f.Store.OpenRunFor("demo", "12"));

        f.Tracker.Searching = () => { };
        await f.TickAsync();
        Assert.Equal(FactoryState.Running, f.Store.OpenRunFor("demo", "12")!.State);
        Assert.Equal(1, f.Engine.BusySlots);
    }

    [Fact]
    public async Task Tickets_take_their_steps_at_the_same_time()
    {
        using var f = new Factory(c => c.Factory.MaxParallelRuns = 3);
        string[] tickets = ["12", "13", "14"];
        foreach (var id in tickets)
        {
            f.AddTicket(id, inSpec: false);
        }

        await f.TickAsync();
        foreach (var id in tickets)
        {
            f.Runner.FinishImplementationOf(id);
        }

        // One after the other they would wait for each other until the test gives up.
        f.Gate.BeforeEnd = MeetingOf(3);
        await f.TickAsync();
        Assert.All(tickets, id => Assert.Equal(FactoryState.Review, f.Store.OpenRunFor("demo", id)!.State));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_step_that_hangs_or_fails_holds_up_nobody_else(bool hangs)
    {
        using var f = await PublishedAsync(new Factory(project: p => p.Gates = []), "12");
        f.AddTicket("13", inSpec: false);
        await f.TickWithPollAsync();
        f.Runner.FinishImplementationOf("13");
        var engine = new FactoryEngine(f.Config, f.Paths, f.Store, f.Runner, f.Gate, f.Git, f.Bus, NullLogger.Instance, f.Time, [f.Context]) { StepLimit = TimeSpan.FromSeconds(1) };
        f.Host.BeforeAnswer = (_, ct) => hangs ? Task.Delay(Timeout.Infinite, ct) : throw new TrackerException("502 Bad Gateway");
        await engine.TickAsync(Factory.Ct).WaitAsync(TimeSpan.FromSeconds(20), Factory.Ct);

        var stuck = f.Store.OpenRunFor("demo", "12")!;
        Assert.Equal(FactoryState.Published, stuck.State);
        Assert.Contains(hangs ? "took longer than" : "502 Bad Gateway", stuck.LastError, StringComparison.Ordinal);
        Assert.Equal(FactoryState.Review, f.Store.OpenRunFor("demo", "13")!.State);

        // It goes on by itself as soon as the host answers again.
        f.Host.BeforeAnswer = (_, _) => Task.CompletedTask;
        f.Time.Advance(TimeSpan.FromMinutes(2));
        await engine.TickAsync(Factory.Ct);
        Assert.Null(f.Store.OpenRunFor("demo", "12")!.LastError);
    }

    [Fact]
    public async Task A_project_whose_tracker_breaks_holds_up_no_other_project()
    {
        using var broken = new Factory();
        using var f = new Factory();
        broken.Project.Name = "broken";
        broken.Tracker.Searching = () => throw new InvalidOperationException("Something nobody thought of.");
        f.AddTicket("12", inSpec: false);
        var engine = new FactoryEngine(f.Config, f.Paths, f.Store, f.Runner, f.Gate, f.Git, f.Bus, NullLogger.Instance, f.Time, [broken.Context, f.Context]);
        await engine.TickAsync(Factory.Ct);

        Assert.Equal(FactoryState.Running, f.Store.OpenRunFor("demo", "12")!.State);
        Assert.Contains("nobody thought of", broken.Context.Health.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pull_requests_that_need_the_agent_at_the_same_time_share_the_slots()
    {
        using var f = await PublishedAsync(new Factory(c => c.Factory.MaxParallelRuns = 1), "12", "13", "14");
        f.Host.Details = f.Host.Details with { HasConflicts = true };
        var meeting = MeetingOf(3);
        f.Host.BeforeAnswer = (_, ct) => meeting(ct);
        await f.TickWithPollAsync();

        var working = Assert.Single(f.Store.OpenRuns(), r => r.State == FactoryState.Running);
        Assert.Equal(1, f.Engine.BusySlots);
        var waiting = f.Store.OpenRuns().Where(r => r.RunId != working.RunId).ToList();
        Assert.All(waiting, r =>
        {
            Assert.True(r.WaitsForSlot);
            var progress = RunProgress.Of(r, f.Project, f.Config.Signals)!;
            Assert.Equal(("Waiting for a free agent", false), (progress.Now, progress.NeedsPerson));
        });

        // Somebody else resolved the conflicts meanwhile, so nobody waits for an agent any more.
        f.Host.Details = f.Host.Details with { HasConflicts = false };
        f.Host.BeforeAnswer = (_, _) => Task.CompletedTask;
        await f.TickWithPollAsync();
        Assert.All(waiting, r => Assert.Equal((false, null), (f.Store.Get(r.RunId)!.WaitsForSlot, f.Store.Get(r.RunId)!.PullRequestNote)));
    }

    [Fact]
    public async Task A_slot_is_free_again_after_an_error()
    {
        using var f = await PublishedAsync(new Factory(c => c.Factory.MaxParallelRuns = 1), "12");
        f.Host.Details = f.Host.Details with { HasConflicts = true };
        f.Git.FetchFails = true;
        await f.TickWithPollAsync();
        Assert.Equal((FactoryState.Published, 0), (f.SingleRun().State, f.Engine.BusySlots));

        f.Git.FetchFails = false;
        await f.TickWithPollAsync();
        Assert.Equal((FactoryState.Running, 1), (f.SingleRun().State, f.Engine.BusySlots));
    }

    [Fact]
    public async Task Rounds_for_conflicts_have_their_own_limit()
    {
        using var f = await PublishedAsync(new Factory(c => (c.Factory.PullRequestRounds, c.Factory.ConflictRounds) = (1, 2)), "12");
        for (var round = 1; round <= 2; round++)
        {
            f.Host.Details = f.Host.Details with { HasConflicts = true };
            await f.TickWithPollAsync();
            Assert.Equal((FactoryState.Running, round, 0), (f.SingleRun().State, f.SingleRun().ConflictRound, f.SingleRun().PullRequestRound));

            f.Host.Details = f.Host.Details with { HasConflicts = false };
            f.Git.Commit($"c{round + 1}");
            f.Runner.FinishImplementation();
            await f.TickAsync();
            f.Runner.FinishReview("approve");
            await f.TickAsync();
            Assert.Equal(FactoryState.Published, f.SingleRun().State);
        }

        // Red tests are the agent's own mistake, and it still has its round for them.
        f.Host.Details = f.Host.Details with { Checks = [Check("unit", CheckState.Failed)] };
        await f.TickWithPollAsync();
        Assert.Equal((FactoryState.Running, 1), (f.SingleRun().State, f.SingleRun().PullRequestRound));
        f.Host.Details = f.Host.Details with { Checks = [], HasConflicts = true };
        f.Git.Commit("c4");
        f.Runner.FinishImplementation();
        await f.TickAsync();
        f.Runner.FinishReview("approve");
        await f.TickAsync();
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.NeedsHuman, f.SingleRun().State);
        Assert.Contains("No round for conflicts is left (2 used)", f.SingleRun().Question, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gates_that_were_cut_off_leave_no_wrong_phase_behind()
    {
        using var f = await PublishedAsync(new Factory(), "12");
        var run = f.SingleRun();
        run.Phase = RunPhase.Gating;
        f.Store.Save(run);
        await f.TickWithPollAsync();
        Assert.Equal((FactoryState.Published, RunPhase.WaitingForMerge), (f.SingleRun().State, f.SingleRun().Phase));
    }

    [Fact]
    public async Task A_green_ci_is_seen_between_two_polls_but_not_asked_for_forever()
    {
        using var f = AutoMerging();
        f.Host.Expected = new ExpectedChecks([], ["ci"], [], 3);
        await f.PublishAsync();
        Release(f);
        Ci(f, CheckState.Pending);
        var asked = 0;
        f.Host.BeforeAnswer = (_, _) =>
        {
            asked++;
            return Task.CompletedTask;
        };
        await f.TickWithPollAsync();
        Assert.Equal([MergeWait.ChecksRunning], f.SingleRun().AutoMerge!.Waits);

        Assert.Equal(3, await AskedInThreeRoundsAsync());
        await f.WorkAsync(TimeSpan.FromMinutes(12));
        await f.TickWithPollAsync();
        Assert.Equal(0, await AskedInThreeRoundsAsync());
        Assert.Empty(f.Host.Merges);

        // A new commit starts the clock again.
        f.Time.Advance(TimeSpan.FromMinutes(1));
        await f.TickWithPollAsync();
        var run = f.SingleRun();
        run.PushedAt = f.Time.Now;
        f.Store.Save(run);
        Ci(f, CheckState.Passed);
        f.Time.Advance(TimeSpan.FromSeconds(10));
        await f.TickAsync();
        Assert.Single(f.Host.Merges);

        async Task<int> AskedInThreeRoundsAsync()
        {
            var before = asked;
            for (var i = 0; i < 3; i++)
            {
                f.Time.Advance(TimeSpan.FromSeconds(10));
                await f.TickAsync();
            }

            return asked - before;
        }
    }

    [Fact]
    public async Task The_host_is_asked_again_when_it_only_was_the_wrong_moment()
    {
        using var f = AutoMerging();
        await f.PublishAsync();
        Release(f);
        f.Host.OnMerge = () => f.Host.Merges.Count < 3
            ? MergeOutcome.Refused(405, "Base branch was modified. Review and try the merge again.")
            : new MergeOutcome(Merged: true, Accepted: true);
        await f.TickWithPollAsync();
        var run = f.SingleRun();
        Assert.Equal((AutoMergeVerdict.Waiting, 1), (run.AutoMerge!.Verdict, run.AutoMerge.MergeTries));
        Assert.Equal("Trying the merge again", RunProgress.Of(run, f.Project, f.Config.Signals)!.Now);

        await f.WorkAsync(TimeSpan.FromMinutes(2));
        Assert.Equal(3, f.Host.Merges.Count);
        Assert.Equal((FactoryState.Done, true), (f.SingleRun().State, f.SingleRun().AutoMerge!.Merged));
        Assert.DoesNotContain(f.Host.PullRequestComments, c => c.Contains("A person has to do it", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_person_is_told_when_the_wrong_moment_does_not_end()
    {
        using var f = AutoMerging();
        await f.PublishAsync();
        Release(f);
        f.Host.OnMerge = () => MergeOutcome.Refused(409, "Head branch was modified. Review and try the merge again.");
        await f.TickWithPollAsync();
        await f.WorkAsync(TimeSpan.FromMinutes(8));

        Assert.Equal(6, f.Host.Merges.Count);
        Assert.Equal(AutoMergeVerdict.Person, f.SingleRun().AutoMerge!.Verdict);
        Assert.Single(f.Host.PullRequestComments, c => c.Contains("The host refused the merge", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_merge_whose_answer_got_lost_holds_the_others_back_until_it_is_clear()
    {
        using var f = await PublishedAsync(AutoMerging(), "12", "13");
        f.Host.BaseChecks["b1"] = [Check("main-ci", CheckState.Passed)];
        Release(f);
        Release(f, "13");
        f.Host.MergeAnswerLost = true;
        await f.TickWithPollAsync();
        Assert.Single(f.Host.Merges);

        f.Host.MergeAnswerLost = false;
        await f.WorkAsync(TimeSpan.FromMinutes(6));
        Assert.Equal(2, f.Host.Merges.Count);
        Assert.All(["12", "13"], id =>
        {
            var run = f.Store.LastRunFor("demo", id)!;
            Assert.Equal((FactoryState.Done, true), (run.State, run.AutoMerge!.Merged));
        });
    }
}
