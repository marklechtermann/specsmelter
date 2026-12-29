using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Engine;

namespace SpecSmelter.Tests;

// No time is lost between two merges: who is next, how soon SpecSmelter looks again, and what may not hold up a round.
public sealed partial class FactoryEngineTests
{
    /// <summary>Published and released pull requests with known checks. Every merge moves the base branch on.</summary>
    private static async Task<Factory> QueueAsync(params string[] tickets)
    {
        var f = await PublishedAsync(AutoMerging(), tickets);
        f.Host.Expected = new ExpectedChecks([], ["ci"], ["main-ci"], 3);
        f.Host.BaseChecks["b1"] = [Check("main-ci", CheckState.Passed)];
        f.Git.UpToDate = [];
        f.Git.RemoteTip = "b1";
        var tip = 1;
        f.Host.OnMerge = () =>
        {
            f.Git.RemoteTip = $"b{++tip}";
            f.Host.BaseChecks[f.Git.RemoteTip] = [Check("main-ci", CheckState.Pending)];
            return new MergeOutcome(Merged: true, Accepted: true) { MergeCommit = f.Git.RemoteTip };
        };
        return f;
    }

    private static RunRecord RunOf(Factory f, string ticket) => f.Store.LastRunFor("demo", ticket)!;

    private static async Task QuickAsync(Factory f)
    {
        var (after, quick) = f.Engine.NextRound();
        Assert.True(quick, "The next round is not a quick one.");
        Assert.True(after <= TimeSpan.FromSeconds(3), $"The next round comes after {after}.");
        f.Time.Advance(after);
        await f.Engine.TickAsync(Factory.Ct, quick);
    }

    [Fact]
    public async Task Who_waits_longest_is_merged_next()
    {
        using var f = await QueueAsync("12", "13", "14");
        int NumberOf(string ticket) => RunOf(f, ticket).PullRequestNumber!.Value;
        var (last, middle) = (NumberOf("14"), NumberOf("13"));
        foreach (var id in new[] { "14", "13", "12" })
        {
            // CI of 14 does not end before the two others are in the queue.
            Release(f, id);
            await f.TickWithPollAsync();
            f.Host.DetailsOf = number => number == last ? f.Host.Details with { Checks = [Check("ci", CheckState.Pending)] } : null;
        }

        Assert.Empty(f.Host.Merges);
        Assert.Equal((1, 0, 0), Updates());

        // 12 is the first one that decides after the merge of 14, but 13 waits longer.
        f.Host.DetailsOf = null;
        f.Host.BeforeAnswer = (number, ct) => number == middle ? Task.Delay(100, ct) : Task.CompletedTask;
        await f.TickWithPollAsync();
        Assert.Single(f.Host.Merges);
        Assert.Equal((1, 1, 0), Updates());
        Assert.Equal([MergeWait.Turn], RunOf(f, "12").AutoMerge!.Waits);

        f.Host.BaseChecks["b2"] = [Check("main-ci", CheckState.Passed)];
        await f.TickWithPollAsync();
        await f.TickAsync();
        Assert.Equal(FactoryState.Done, RunOf(f, "13").State);
        Assert.Equal((1, 1, 1), Updates());

        (int, int, int) Updates() => (RunOf(f, "14").AutoMerge!.BranchUpdates, RunOf(f, "13").AutoMerge!.BranchUpdates, RunOf(f, "12").AutoMerge?.BranchUpdates ?? 0);
    }

    [Fact]
    public async Task A_waiting_pull_request_says_how_many_go_first()
    {
        using var f = await QueueAsync("12", "13", "14");
        var first = RunOf(f, "12").PullRequestNumber;
        foreach (var id in new[] { "12", "13", "14" })
        {
            Release(f, id);
            await f.TickWithPollAsync();

            // CI of the first one does not end, so it keeps its turn.
            f.Host.DetailsOf = number => number == first ? f.Host.Details with { Checks = [Check("ci", CheckState.Pending)] } : null;
        }

        Assert.Contains($"#{first} is merged first. After", RunOf(f, "13").AutoMerge!.Reasons.Single(), StringComparison.Ordinal);
        Assert.Contains($"#{first} is merged first, and 1 more before this one.", RunOf(f, "14").AutoMerge!.Reasons.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_that_cannot_be_looked_at_does_not_hold_up_the_queue()
    {
        using var f = await QueueAsync("12", "13");
        Release(f, "12");
        var run = RunOf(f, "12");
        run.AutoMerge = new AutoMergeRecord { Verdict = AutoMergeVerdict.Waiting, Waits = [MergeWait.Turn], Commit = run.PushedCommit, WaitingSince = f.Time.Now };
        f.Store.Save(run);
        var broken = run.PullRequestNumber;
        f.Host.BeforeAnswer = (number, _) => number == broken ? throw new InvalidOperationException("Something is wrong with it.") : Task.CompletedTask;
        Release(f, "13");
        await f.TickWithPollAsync();
        await f.TickWithPollAsync();
        Assert.Equal((0, 1), (RunOf(f, "12").AutoMerge!.BranchUpdates, RunOf(f, "13").AutoMerge!.BranchUpdates));
    }

    [Fact]
    public async Task The_next_one_takes_in_a_merge_that_happened_while_it_was_looked_at()
    {
        using var f = await QueueAsync("12", "13");
        Release(f, "12");
        Release(f, "13");
        f.Git.UpToDate = [RunOf(f, "12").WorktreePath!];

        // 13 has fetched the base branch before 12 is merged, and decides after it.
        var fetched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (merging, atMerge) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), 0);
        f.Host.BeforeAnswer = (number, ct) => number == RunOf(f, "13").PullRequestNumber ? merging.Task.WaitAsync(TimeSpan.FromSeconds(20), ct) : Task.CompletedTask;
        f.Host.BeforeMerge = async () =>
        {
            atMerge = f.Git.Fetches;
            merging.SetResult();
            await fetched.Task.WaitAsync(TimeSpan.FromSeconds(20), Factory.Ct);
        };
        f.Git.Fetched = () =>
        {
            if (merging.Task.IsCompleted && f.Git.Fetches > atMerge)
            {
                fetched.TrySetResult();
            }
        };
        await f.TickWithPollAsync();

        Assert.Single(f.Host.Merges);
        var next = RunOf(f, "13");
        Assert.Equal((1, "b2", "c1+b2"), (next.AutoMerge!.BranchUpdates, next.AutoMerge.UntestedBase, next.PushedCommit));

        // One update was enough.
        f.Host.BeforeMerge = () => Task.CompletedTask;
        f.Host.BaseChecks["b2"] = [Check("main-ci", CheckState.Passed)];
        await f.TickWithPollAsync();
        Assert.Equal((FactoryState.Done, 1), (RunOf(f, "13").State, RunOf(f, "13").AutoMerge!.BranchUpdates));
    }

    [Fact]
    public async Task A_quick_round_asks_only_whether_ci_still_runs()
    {
        using var f = await QueueAsync("12");
        f.AddTicket("20", inSpec: false);
        Release(f, "12");
        await f.TickWithPollAsync();
        Ci(f, CheckState.Pending);
        var looks = 0;
        f.Host.BeforeAnswer = (_, _) =>
        {
            looks++;
            return Task.CompletedTask;
        };
        await f.TickWithPollAsync();
        var run = RunOf(f, "12");
        Assert.Equal(1, run.AutoMerge!.BranchUpdates);
        Assert.Equal([MergeWait.ChecksRunning], run.AutoMerge.Waits);
        Assert.True(f.Engine.LooksOftenAt(run, f.Store.OpenRuns()));

        f.Host.BaseChecks[run.PushedCommit!] = [Check("ci", CheckState.Pending)];
        (looks, var agents) = (0, f.Runner.StatusQuestions);
        f.Host.CheckQuestions.Clear();
        await QuickAsync(f);
        await QuickAsync(f);
        Assert.Equal((0, agents), (looks, f.Runner.StatusQuestions));
        Assert.Equal([run.PushedCommit!, run.PushedCommit!], f.Host.CheckQuestions);

        // A few seconds after CI ended the change is merged, long before the next poll.
        f.Host.BaseChecks[run.PushedCommit!] = [Check("ci", CheckState.Passed)];
        Ci(f, CheckState.Passed);
        await QuickAsync(f);
        Assert.Equal(FactoryState.Done, RunOf(f, "12").State);

        // The agents still get their question every ten seconds.
        f.Time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal((TimeSpan.Zero, false), f.Engine.NextRound());
    }

    [Fact]
    public async Task Without_anything_to_wait_for_no_round_is_quick()
    {
        using var f = await QueueAsync("12");
        await f.TickWithPollAsync();
        Assert.Equal((TimeSpan.FromSeconds(10), false), f.Engine.NextRound());
    }

    [Fact]
    public async Task Near_the_limit_of_the_host_only_polls_ask()
    {
        using var f = await QueueAsync("12");
        Release(f, "12");
        await f.TickWithPollAsync();
        Ci(f, CheckState.Pending);
        await f.TickWithPollAsync();
        Assert.True(f.Engine.NextRound().Quick);

        f.Host.NearLimit = true;
        Assert.Equal((TimeSpan.FromSeconds(10), false), f.Engine.NextRound());
        await f.TickWithPollAsync();
        Assert.Contains(f.Context.Health.Waiting, w => w.Contains("few more requests", StringComparison.Ordinal));
        Ci(f, CheckState.Passed);
        await f.TickWithPollAsync();
        Assert.Single(f.Host.Merges);
    }

    [Fact]
    public async Task The_next_one_does_not_wait_for_a_poll_when_the_first_one_goes_to_a_person()
    {
        using var f = await QueueAsync("12", "13");
        Release(f, "12");
        await f.TickWithPollAsync();
        var first = RunOf(f, "12").PullRequestNumber;
        f.Host.DetailsOf = number => number == first ? f.Host.Details with { Checks = [Check("ci", CheckState.Pending)] } : null;
        Release(f, "13");
        await f.TickWithPollAsync();
        Assert.Equal([MergeWait.Turn], RunOf(f, "13").AutoMerge!.Waits);
        Assert.False(f.Engine.LooksOftenAt(RunOf(f, "13"), f.Store.OpenRuns()));

        // The host refuses 12 for good after 13 was told to wait.
        f.Host.DetailsOf = null;
        f.Host.OnMerge = () => MergeOutcome.Refused(405, "At least 1 approving review is required.");
        await QuickAsync(f);
        Assert.Equal((AutoMergeVerdict.Person, 0), (RunOf(f, "12").AutoMerge!.Verdict, RunOf(f, "13").AutoMerge!.BranchUpdates));
        await QuickAsync(f);
        Assert.Equal(1, RunOf(f, "13").AutoMerge!.BranchUpdates);
    }

    [Fact]
    public async Task The_next_one_starts_in_the_round_of_the_merge_and_costs_nothing_before_it()
    {
        using var f = await QueueAsync("12", "13");
        var looks = new Dictionary<int, int>();
        f.Host.BeforeAnswer = (number, _) =>
        {
            looks[number] = looks.GetValueOrDefault(number) + 1;
            return Task.CompletedTask;
        };
        Release(f, "12");
        await f.TickWithPollAsync();
        var (first, second) = (RunOf(f, "12"), RunOf(f, "13").PullRequestNumber!.Value);
        f.Host.DetailsOf = number => number == first.PullRequestNumber ? f.Host.Details with { Checks = [Check("ci", CheckState.Pending)] } : null;
        f.Host.BaseChecks[first.PushedCommit!] = [Check("ci", CheckState.Pending)];
        Release(f, "13");
        await f.TickWithPollAsync();
        Assert.Equal([MergeWait.Turn], RunOf(f, "13").AutoMerge!.Waits);

        // While CI of the first one runs, nobody asks about the second one.
        var before = looks[second];
        await QuickAsync(f);
        Assert.Equal((before, 0), (looks[second], RunOf(f, "13").AutoMerge!.BranchUpdates));

        f.Host.DetailsOf = null;
        f.Host.BaseChecks[first.PushedCommit!] = [Check("ci", CheckState.Passed)];
        await QuickAsync(f);
        Assert.Equal(FactoryState.Done, RunOf(f, "12").State);
        Assert.Equal((1, "b2"), (RunOf(f, "13").AutoMerge!.BranchUpdates, RunOf(f, "13").AutoMerge!.UntestedBase));
    }

    [Fact]
    public async Task Slow_starts_of_agents_do_not_hold_up_a_round()
    {
        using var f = new Factory(c => c.Factory.MaxParallelRuns = 3);
        string[] tickets = ["12", "13", "14"];
        foreach (var id in tickets)
        {
            f.AddTicket(id, inSpec: false);
        }

        f.Runner.Starting = () => f.Time.Advance(TimeSpan.FromSeconds(6));
        await f.TickAsync();
        Assert.Single(f.Runner.Starts);
        Assert.Equal(2, f.Store.OpenRuns().Count(r => r is { State: FactoryState.Claimed, ThreadId: null }));
        Assert.Equal(3, f.Engine.BusySlots);

        // The next round follows at once, and each one starts at least one agent.
        Assert.Equal((TimeSpan.Zero, false), f.Engine.NextRound());
        await f.TickAsync();
        Assert.Equal(2, f.Runner.Starts.Count);
        await f.TickAsync();
        Assert.Equal(tickets, f.Runner.Starts.Select(s => s.Request.Title.Split('#')[1].Split(' ')[0]).Order());
        Assert.All(f.Store.OpenRuns(), r => Assert.Equal(FactoryState.Running, r.State));
        Assert.NotEqual(TimeSpan.Zero, f.Engine.NextRound().After);
    }
}
