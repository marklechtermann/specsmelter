using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Engine;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Tests;

public sealed partial class FactoryEngineTests
{
    private static Factory AutoMerging(string mode = "on", Action<ProjectOptions>? project = null)
    {
        var f = new Factory(
            project: p =>
            {
                p.AutoMerge.Mode = mode;
                project?.Invoke(p);
            },
            agents: new AgentOptions
            {
                Implement = new AgentRef { Harness = "claude", Model = "claude-opus-5-6" },
                Review = new AgentRef { Harness = "codex", Model = "gpt-5.5" },
            });
        f.Host.Details = f.Host.Details with { Checks = [Check("ci", CheckState.Passed)] };
        return f;
    }

    private static void Release(Factory f, string id = "12") =>
        f.Tracker.Items[id] = f.Tracker.Items[id] with { Tags = [.. f.Tracker.Items[id].Tags, "auto-merge"] };

    [Fact]
    public async Task Merges_exactly_the_tested_commit_when_a_person_released_it()
    {
        using var f = AutoMerging();
        await f.PublishAsync();
        Release(f);
        await f.TickWithPollAsync();

        Assert.Equal([("c1", "squash")], f.Host.Merges);
        var run = f.SingleRun();
        Assert.Equal(FactoryState.Done, run.State);
        Assert.True(run.AutoMerge!.Merged);
        Assert.Contains(f.Tracker.Comments, c => c.Text.Contains("SpecSmelter merged the pull request", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_spec_releases_all_its_tickets()
    {
        using var f = AutoMerging();
        await f.PublishAsync();
        var item = f.Tracker.Items["12"];
        f.Tracker.Items["12"] = item with { Parent = item.Parent! with { Tags = ["auto-merge"] } };
        await f.TickWithPollAsync();

        Assert.Single(f.Host.Merges);
    }

    [Fact]
    public async Task The_spec_does_not_release_a_ticket_that_only_names_it()
    {
        using var f = AutoMerging();
        await f.PublishAsync();
        var item = f.Tracker.Items["12"];
        f.Tracker.Items["12"] = item with { Parent = item.Parent! with { Tags = ["auto-merge"], IsLinked = false } };
        await f.TickWithPollAsync();

        Assert.Empty(f.Host.Merges);
        Assert.Contains(f.Host.PullRequestComments, c => c.Contains("only names the spec in its text", StringComparison.Ordinal));

        f.Tracker.Items["12"] = f.Tracker.Items["12"] with { Tags = [.. f.Tracker.Items["12"].Tags, "auto-merge"] };
        await f.TickWithPollAsync();
        Assert.Single(f.Host.Merges);
    }

    [Fact]
    public async Task Without_a_release_people_merge_and_nobody_is_bothered()
    {
        using var f = AutoMerging();
        await f.PublishAsync();
        var comments = f.Host.PullRequestComments.Count;
        await f.TickWithPollAsync();

        Assert.Empty(f.Host.Merges);
        Assert.Equal(comments, f.Host.PullRequestComments.Count);
        Assert.Equal(FactoryState.Published, f.SingleRun().State);
    }

    [Theory]
    [InlineData("mallory", "who is not in authorizedUsers")]
    [InlineData(null, "Cannot tell who set `auto-merge`")]
    public async Task A_release_by_somebody_else_does_not_count(string? setter, string reason)
    {
        using var f = AutoMerging();
        await f.PublishAsync();
        Release(f);
        f.Tracker.Setters["12:auto-merge"] = setter;
        await f.TickWithPollAsync();
        await f.TickWithPollAsync();

        Assert.Empty(f.Host.Merges);
        Assert.Single(f.Host.PullRequestComments, c => c.Contains(reason, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("bob", 1)]
    [InlineData(null, 0)]
    public async Task Without_a_list_of_people_everybody_who_can_set_the_signal_releases(string? setter, int merges)
    {
        using var f = AutoMerging(project: p => p.AuthorizedUsers = []);
        await f.PublishAsync();
        Release(f);
        f.Tracker.Setters["12:auto-merge"] = setter;
        await f.TickWithPollAsync();

        Assert.Equal(merges, f.Host.Merges.Count);
    }

    [Fact]
    public async Task Off_never_merges()
    {
        using var f = AutoMerging("off");
        await f.PublishAsync();
        Release(f);
        await f.TickWithPollAsync();

        Assert.Empty(f.Host.Merges);
        Assert.Null(f.SingleRun().AutoMerge);
    }

    [Fact]
    public async Task Shadow_reports_and_merges_nothing()
    {
        using var f = AutoMerging("shadow");
        await f.PublishAsync();
        await f.TickWithPollAsync();
        await f.TickWithPollAsync();

        Assert.Empty(f.Host.Merges);
        var comment = Assert.Single(f.Host.PullRequestComments, c => c.Contains("Shadow mode", StringComparison.Ordinal));
        Assert.Contains("would merge", comment, StringComparison.Ordinal);
        Assert.NotNull(f.SingleRun().AutoMerge!.PassedAt);

        f.Host.Status = PullRequestStatus.Closed;
        await f.TickWithPollAsync();
        Assert.True(f.SingleRun().AutoMerge!.Contradicted);
        Assert.DoesNotContain("merge it", f.Tracker.Comments[^1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Waits_for_ci_and_says_nothing_meanwhile()
    {
        using var f = AutoMerging();
        f.Host.Details = f.Host.Details with { Checks = [Check("ci", CheckState.Pending)] };
        await f.PublishAsync();
        Release(f);
        await f.TickWithPollAsync();
        Assert.Empty(f.Host.Merges);
        Assert.DoesNotContain(f.Host.PullRequestComments, c => c.Contains("automatic merge", StringComparison.Ordinal));

        f.Host.Details = f.Host.Details with { Checks = [Check("ci", CheckState.Passed)] };
        await f.TickWithPollAsync();
        Assert.Single(f.Host.Merges);
    }

    [Fact]
    public async Task Tests_together_with_the_current_base_branch_before_the_merge()
    {
        using var f = AutoMerging();
        await f.PublishAsync();
        Release(f);
        f.Git.Behind = 2;
        var gates = f.Gate.Calls;
        await f.TickWithPollAsync();

        Assert.Empty(f.Host.Merges);
        Assert.Equal(gates + 1, f.Gate.Calls);
        Assert.Equal(2, f.Git.Pushes.Count);
        Assert.Equal(FactoryState.Published, f.SingleRun().State);

        // CI needs a moment to start on the new commit, and then to end.
        var green = f.Host.Details;
        f.Host.Details = green with { Checks = [] };
        await f.TickWithPollAsync();
        f.Host.Details = green with { Checks = [Check("ci", CheckState.Pending)] };
        await f.TickWithPollAsync();
        Assert.Empty(f.Host.Merges);

        f.Host.Details = green;
        await f.TickWithPollAsync();
        Assert.Equal([("c1+b1", "squash")], f.Host.Merges);
    }

    [Fact]
    public async Task A_change_that_looks_different_on_the_new_base_is_reviewed_again()
    {
        using var f = AutoMerging();
        await f.PublishAsync();
        Release(f);
        f.Git.Behind = 1;
        f.Git.Pushed += () => f.Git.ChangeId = "change-2";
        await f.TickWithPollAsync();
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.Review, f.SingleRun().State);

        await f.TickAsync();
        f.Runner.FinishReview("approve");
        await f.TickAsync();
        await f.WorkAsync(TimeSpan.FromMinutes(2));
        Assert.Equal([("c1+b1", "squash")], f.Host.Merges);
    }

    [Fact]
    public async Task Red_gates_on_the_new_base_go_to_the_agent()
    {
        using var f = AutoMerging();
        await f.PublishAsync();
        Release(f);
        f.Git.Behind = 1;
        f.Gate.Outcomes.Enqueue(false);
        await f.TickWithPollAsync();

        Assert.Empty(f.Host.Merges);
        Assert.Equal((FactoryState.Running, RunPhase.FollowingUp), (f.SingleRun().State, f.SingleRun().Phase));
        Assert.Contains("Failed HelloTests.Greets", f.Runner.Sent[^1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_red_base_branch_after_the_merge_switches_automatic_merging_off()
    {
        using var f = AutoMerging();
        await f.PublishAsync();
        Release(f);
        f.Host.BaseChecks["b1"] = [Check("main-ci", CheckState.Passed)];
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.Done, f.SingleRun().State);

        f.Host.BaseChecks["b1"] = [Check("main-ci", CheckState.Failed)];
        await f.TickWithPollAsync();
        Assert.Contains("main-ci", f.Context.Health.AutoMergeOff, StringComparison.Ordinal);
        Assert.Contains(f.Tracker.Comments, c => c.Text.Contains("specsmelter resume --project demo", StringComparison.Ordinal));

        f.Host.Status = PullRequestStatus.Draft;
        f.Host.BaseChecks["b1"] = [Check("main-ci", CheckState.Passed)];
        await f.PublishAsync("13");
        Release(f, "13");
        await f.TickWithPollAsync();
        Assert.Single(f.Host.Merges);

        Assert.True(f.Engine.ResumeLane("demo"));
        await f.TickAsync();
        Assert.Equal(2, f.Host.Merges.Count);
    }

    [Fact]
    public async Task One_merge_at_a_time()
    {
        using var f = AutoMerging();
        await f.PublishAsync();
        Release(f);
        f.Host.BaseChecks["b1"] = [Check("main-ci", CheckState.Passed)];
        await f.TickWithPollAsync();

        f.Host.BaseChecks["b1"] = [Check("main-ci", CheckState.Pending)];
        f.Host.Status = PullRequestStatus.Draft;
        await f.PublishAsync("13");
        Release(f, "13");
        await f.TickWithPollAsync();
        Assert.Single(f.Host.Merges);
        Assert.Equal(AutoMergeVerdict.Waiting, f.Store.OpenRunFor("demo", "13")!.AutoMerge!.Verdict);

        f.Host.BaseChecks["b1"] = [Check("main-ci", CheckState.Passed)];
        await f.TickWithPollAsync();
        Assert.Equal(2, f.Host.Merges.Count);
    }

    [Fact]
    public async Task Only_the_next_pull_request_is_brought_up_to_date()
    {
        using var f = AutoMerging();
        f.Host.HeadOf = pr => f.Store.Recent().Single(r => r.PullRequestNumber == pr.Number).PushedCommit;
        f.Host.BaseChecks["b2"] = f.Host.BaseChecks["b3"] = [Check("main-ci", CheckState.Passed)];
        f.Git.UpToDate = [];
        foreach (var id in new[] { "12", "13", "14" })
        {
            await f.PublishAsync(id, inSpec: false);
        }

        var tip = 1;
        f.Host.OnMerge = () =>
        {
            f.Git.BaseTip = $"b{++tip}";
            f.Git.UpToDate.Clear();
            return new MergeOutcome(Merged: true, Accepted: true);
        };
        Release(f);
        Release(f, "13");
        Release(f, "14");
        await f.TickWithPollAsync();

        int[] Updates() => [.. new[] { "12", "13", "14" }.Select(id => f.Store.LastRunFor("demo", id)!.AutoMerge!.BranchUpdates)];
        Assert.Equal(1, Updates().Sum());
        var waiting = f.Store.OpenRuns().First(r => r.AutoMerge!.BranchUpdates == 0);
        Assert.Equal([MergeWait.Turn], waiting.AutoMerge!.Waits);
        Assert.Contains("is merged first", RunProgress.Of(waiting, f.Project, new SignalOptions())!.Detail, StringComparison.Ordinal);

        // The check is known from the commit before, so nobody waits two minutes for more of them.
        await f.WorkAsync(TimeSpan.FromMinutes(1));
        Assert.Single(f.Host.Merges);

        // The next one takes in the base branch while that is still tested, and only the next one.
        Assert.Equal(2, Updates().Sum());

        // What CI runs on the base branch is not known yet after the first merge, but it is after the second.
        await f.WorkAsync(TimeSpan.FromMinutes(4));
        Assert.Equal([1, 1, 1], Updates());

        // Each one was tested together with the merge before it.
        Assert.Equal(["c1+b1", "c1+b2", "c1+b3"], f.Host.Merges.Select(m => m.Commit));
    }

    /// <summary>Ticket 12 is merged, the tests on the base branch (b2) are running, and 13 has taken it in already.</summary>
    private static async Task<Factory> MergedWithTheNextOneUpdatedAsync(bool gates = true)
    {
        var f = AutoMerging();
        f.Host.Expected = new ExpectedChecks([], ["ci"], ["main-ci"], 3);
        f.Host.HeadOf = pr => f.Store.Recent().Single(r => r.PullRequestNumber == pr.Number).PushedCommit;
        await f.PublishAsync("12", inSpec: false);
        await f.PublishAsync("13", inSpec: false);
        f.Host.BaseChecks["b2"] = [Check("main-ci", CheckState.Pending)];
        f.Host.OnMerge = () =>
        {
            f.Git.BaseTip = "b2";
            f.Git.UpToDate = [];
            return new MergeOutcome(Merged: true, Accepted: true);
        };
        Release(f);
        await f.TickWithPollAsync();
        Assert.Single(f.Host.Merges);

        f.Gate.Outcomes.Enqueue(gates);
        Release(f, "13");
        await f.TickWithPollAsync();
        Assert.Equal((1, "b2"), (Next(f).AutoMerge!.BranchUpdates, Next(f).AutoMerge!.UntestedBase));
        return f;
    }

    private static RunRecord Next(Factory f) => f.Store.LastRunFor("demo", "13")!;

    private static void Ci(Factory f, CheckState state) => f.Host.Details = f.Host.Details with { Checks = [Check("ci", state)] };

    [Fact]
    public async Task The_next_pull_request_is_tested_while_the_base_branch_is_but_merged_only_after_both()
    {
        using var f = await MergedWithTheNextOneUpdatedAsync();
        await f.TickWithPollAsync();
        Assert.Single(f.Host.Merges);
        var merge = Next(f).AutoMerge!;
        Assert.Equal([MergeWait.BaseTested], merge.Waits);
        Assert.Contains("have not ended yet after the merge of pull request #7.", merge.Reasons.Single(), StringComparison.Ordinal);

        f.Host.BaseChecks["b2"] = [Check("main-ci", CheckState.Passed)];
        await f.TickWithPollAsync();
        Assert.Equal([("c1", "squash"), ("c1+b2", "squash")], f.Host.Merges);
        Assert.Equal((1, null), (Next(f).AutoMerge!.BranchUpdates, Next(f).AutoMerge!.UntestedBase));
    }

    [Fact]
    public async Task A_merge_that_the_host_still_works_on_does_not_update_the_next_pull_request()
    {
        using var f = AutoMerging();
        f.Host.HeadOf = pr => f.Store.Recent().Single(r => r.PullRequestNumber == pr.Number).PushedCommit;
        await f.PublishAsync("12", inSpec: false);
        await f.PublishAsync("13", inSpec: false);
        f.Host.OnMerge = () => new MergeOutcome(Merged: false, Accepted: true);
        Release(f);
        await f.TickWithPollAsync();
        f.Git.UpToDate = [];
        Release(f, "13");
        await f.TickWithPollAsync();
        Assert.Equal([MergeWait.BaseTested], Next(f).AutoMerge!.Waits);
        Assert.Equal(0, Next(f).AutoMerge!.BranchUpdates);
    }

    [Fact]
    public async Task Red_ci_goes_to_the_agent_only_when_the_base_branch_is_not_the_reason()
    {
        using var f = await MergedWithTheNextOneUpdatedAsync();
        var sent = f.Runner.Sent.Count;
        Ci(f, CheckState.Failed);
        await f.TickWithPollAsync();
        await f.TickWithPollAsync();
        Assert.Equal((FactoryState.Published, sent), (Next(f).State, f.Runner.Sent.Count));
        Assert.Contains("see where the failure comes from", Next(f).AutoMerge!.Reasons.Single(), StringComparison.Ordinal);

        f.Host.BaseChecks["b2"] = [Check("main-ci", CheckState.Passed)];
        await f.TickWithPollAsync();
        Assert.Equal((RunPhase.FollowingUp, sent + 1), (Next(f).Phase, f.Runner.Sent.Count));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_red_base_branch_is_no_work_for_the_agent_and_is_taken_in_again_when_it_is_repaired(bool gates)
    {
        using var f = await MergedWithTheNextOneUpdatedAsync(gates);
        var sent = f.Runner.Sent.Count;
        Ci(f, gates ? CheckState.Failed : CheckState.Passed);
        Assert.Equal(gates, Next(f).AutoMerge!.RedCommit is null);
        f.Host.BaseChecks["b2"] = [Check("main-ci", CheckState.Failed)];
        await f.TickWithPollAsync();
        await f.TickWithPollAsync();
        Assert.Contains("main-ci", f.Context.Health.AutoMergeOff, StringComparison.Ordinal);
        Assert.Equal((FactoryState.Published, 1), (Next(f).State, Next(f).AutoMerge!.BranchUpdates));

        // Somebody repairs it. Its tests have to end first.
        f.Git.BaseTip = "b3";
        f.Git.UpToDate = [];
        f.Host.BaseChecks["b3"] = [Check("main-ci", CheckState.Pending)];
        await f.TickWithPollAsync();
        Assert.Equal(1, Next(f).AutoMerge!.BranchUpdates);
        f.Host.BaseChecks["b3"] = [Check("main-ci", CheckState.Passed)];
        await f.TickWithPollAsync();
        Assert.Equal((2, null), (Next(f).AutoMerge!.BranchUpdates, Next(f).AutoMerge!.UntestedBase));

        Ci(f, CheckState.Passed);
        Assert.True(f.Engine.ResumeLane("demo"));
        await f.TickWithPollAsync();
        Assert.Equal((2, "c1+b2+b3"), (f.Host.Merges.Count, f.Host.Merges[^1].Commit));
        Assert.Equal(sent, f.Runner.Sent.Count);
    }

    [Fact]
    public async Task Red_gates_on_an_untested_base_branch_wait_for_its_tests()
    {
        using var f = await MergedWithTheNextOneUpdatedAsync(gates: false);
        var (sent, gates) = (f.Runner.Sent.Count, f.Gate.Calls);
        await f.TickWithPollAsync();
        Assert.Equal((FactoryState.Published, sent, gates), (Next(f).State, f.Runner.Sent.Count, f.Gate.Calls));

        f.Host.BaseChecks["b2"] = [Check("main-ci", CheckState.Passed)];
        await f.TickWithPollAsync();
        Assert.Equal((RunPhase.FollowingUp, sent + 1, gates), (Next(f).Phase, f.Runner.Sent.Count, f.Gate.Calls));
    }

    [Fact]
    public async Task Checks_of_merged_pull_requests_spare_the_wait_after_a_push_and_after_a_merge()
    {
        using var f = AutoMerging();
        f.Host.Expected = new ExpectedChecks([], ["ci"], ["main-ci"], 3);
        f.Host.BaseChecks["b1"] = [Check("main-ci", CheckState.Passed)];
        f.Host.HeadOf = pr => f.Store.Recent().Single(r => r.PullRequestNumber == pr.Number).PushedCommit;
        await f.PublishAsync("12", inSpec: false);
        await f.PublishAsync("13", inSpec: false);
        Release(f);
        Release(f, "13");
        foreach (var run in f.Store.OpenRuns())
        {
            run.PushedAt = f.Time.GetUtcNow();
            f.Store.Save(run);
        }

        await f.TickWithPollAsync();
        Assert.Single(f.Host.Merges);
        await f.TickWithPollAsync();
        Assert.Equal(2, f.Host.Merges.Count);
    }

    [Fact]
    public async Task A_base_branch_that_never_had_ci_holds_the_next_merge_only_shortly()
    {
        using var f = AutoMerging();
        f.Host.Expected = new ExpectedChecks([], ["ci"], [], 3);
        f.Host.HeadOf = pr => f.Store.Recent().Single(r => r.PullRequestNumber == pr.Number).PushedCommit;
        await f.PublishAsync("12", inSpec: false);
        await f.PublishAsync("13", inSpec: false);
        Release(f);
        Release(f, "13");
        await f.TickWithPollAsync();
        await f.TickWithPollAsync();
        Assert.Single(f.Host.Merges);
        await f.WorkAsync(TimeSpan.FromMinutes(3));
        Assert.Equal(2, f.Host.Merges.Count);
    }

    [Fact]
    public async Task An_error_at_a_published_pull_request_stays_visible_until_the_next_poll()
    {
        using var f = AutoMerging();
        await f.PublishAsync();
        f.Host.HeadOf = _ => throw new TrackerException("no answer in time");
        await f.TickWithPollAsync();
        await f.TickAsync();
        Assert.Equal("no answer in time", f.SingleRun().LastError);

        f.Host.HeadOf = null;
        await f.TickWithPollAsync();
        Assert.Null(f.SingleRun().LastError);
    }

    [Fact]
    public async Task A_pull_request_that_got_stuck_lets_the_others_go_first()
    {
        using var f = AutoMerging();
        f.Host.HeadOf = pr => f.Store.Recent().Single(r => r.PullRequestNumber == pr.Number).PushedCommit;
        f.Git.UpToDate = [];
        await f.PublishAsync("12", inSpec: false);
        await f.PublishAsync("13", inSpec: false);
        Release(f);
        Release(f, "13");
        await f.TickWithPollAsync();
        var first = f.Store.OpenRuns().Single(r => r.AutoMerge!.BranchUpdates == 1);
        var second = f.Store.OpenRuns().Single(r => r.AutoMerge!.BranchUpdates == 0);

        // A person holds the first one back.
        f.Tracker.Items[first.WorkItemId] = f.Tracker.Items[first.WorkItemId] with { Tags = [.. f.Tracker.Items[first.WorkItemId].Tags, "do-not-merge"] };
        await f.WorkAsync(TimeSpan.FromMinutes(4));

        Assert.Single(f.Host.Merges);
        Assert.Equal(FactoryState.Done, f.Store.Get(second.RunId)!.State);
        Assert.Equal(FactoryState.Published, f.Store.Get(first.RunId)!.State);
    }

    [Fact]
    public async Task A_refusal_of_the_host_is_reported_once_and_a_later_merge_counts_as_done_by_a_person()
    {
        using var f = AutoMerging();
        f.Host.OnMerge = () => new MergeOutcome(Merged: false, Accepted: false, "At least 1 approving review is required.");
        await f.PublishAsync();
        Release(f);
        await f.TickWithPollAsync();
        await f.WorkAsync(TimeSpan.FromMinutes(25));

        Assert.InRange(f.Host.Merges.Count, 2, 4);
        Assert.Single(f.Host.PullRequestComments, c => c.Contains("At least 1 approving review", StringComparison.Ordinal));

        f.Host.Status = PullRequestStatus.Merged;
        await f.TickWithPollAsync();
        Assert.False(f.SingleRun().AutoMerge!.Merged);
    }

    [Fact]
    public async Task The_release_of_another_spec_does_not_count()
    {
        using var f = AutoMerging();
        await f.PublishAsync();
        f.Tracker.Items["12"] = f.Tracker.Items["12"] with { Parent = new WorkItemParent("30", "Other", "https://example.test/30", "", ["auto-merge"]) };
        await f.TickWithPollAsync();
        Assert.Empty(f.Host.Merges);

        // Released on the ticket itself, but nobody knows whether the first spec holds it back.
        Release(f);
        await f.TickWithPollAsync();
        Assert.Empty(f.Host.Merges);
        Assert.Contains("belongs to 30 now", f.Host.PullRequestComments[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Red_gates_on_the_new_base_run_once_and_wait_for_a_slot()
    {
        using var f = new Factory(
            configure: c => c.Factory.MaxParallelRuns = 1,
            project: p => p.AutoMerge.Mode = "on",
            agents: new AgentOptions { Implement = new AgentRef { Harness = "claude", Model = "claude-opus-5-6" }, Review = new AgentRef { Harness = "codex", Model = "gpt-5.5" } });
        f.Host.Details = f.Host.Details with { Checks = [Check("ci", CheckState.Passed)] };
        await f.PublishAsync();
        f.AddTicket("40", inSpec: false);
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.Running, f.Store.OpenRunFor("demo", "40")!.State);

        Release(f);
        f.Git.Behind = 1;
        f.Gate.Outcomes.Enqueue(false);
        var gates = f.Gate.Calls;
        await f.WorkAsync(TimeSpan.FromMinutes(10));
        Assert.Equal(gates + 1, f.Gate.Calls);
        Assert.Equal(1, f.Store.OpenRunFor("demo", "12")!.AutoMerge!.BranchUpdates);

        Assert.True(await f.Engine.CancelRunAsync(f.Store.OpenRunFor("demo", "40")!.RunId, "test", Factory.Ct));
        await f.TickWithPollAsync();
        Assert.Equal(RunPhase.FollowingUp, f.Store.OpenRunFor("demo", "12")!.Phase);
        Assert.Contains("Failed HelloTests.Greets", f.Runner.Sent[^1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_push_whose_answer_got_lost_does_not_block_the_pull_request()
    {
        using var f = AutoMerging();
        await f.PublishAsync();
        Release(f);
        f.Git.Behind = 1;
        f.Git.PushAnswerLost = true;
        await f.TickWithPollAsync();
        Assert.Equal("c1", f.SingleRun().PushedCommit);

        f.Git.PushAnswerLost = false;
        await f.WorkAsync(TimeSpan.FromMinutes(4));
        Assert.Equal([("c1+b1", "squash")], f.Host.Merges);
    }

    [Fact]
    public async Task Files_that_are_not_committed_stop_the_update()
    {
        using var f = AutoMerging();
        await f.PublishAsync();
        Release(f);
        f.Git.Behind = 1;
        f.Git.Uncommitted = ["src/Forgotten.cs"];
        await f.TickWithPollAsync();

        Assert.Single(f.Git.Pushes);
        Assert.Contains("src/Forgotten.cs", f.Host.PullRequestComments[^1], StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the rules alone

    private static AutoMergeFacts Facts() => new()
    {
        Run = new RunRecord
        {
            RunId = "r1",
            Project = "demo",
            WorkItemId = "12",
            GatedCommit = "c1",
            ReviewedChangeId = "change-1",
            Model = "claude-opus-5-6",
            ReviewModel = "gpt-5.5",
            Reviews = [new ReviewNote(1, "c1", "approve", "Good.", [])],
        },
        Project = new ProjectOptions { Name = "demo", AutoMerge = new AutoMergeOptions { Mode = "on" } },
        PullRequest = new PullRequestDetails { Status = PullRequestStatus.Open, HeadCommit = "c1", HasConflicts = false, Checks = [Check("ci", CheckState.Passed)] },
        ReleasedBy = "alice",
        Changes = [new("src/Hello.cs", 20, 2)],
        ChangeId = "change-1",
    };

    [Fact]
    public void Passes_when_nothing_speaks_against_it() =>
        Assert.Equal(AutoMergeVerdict.Passed, AutoMergeRules.Decide(Facts()).Verdict);

    public static TheoryData<string, string> Blockers() => new()
    {
        { "release", "Nobody released it" },
        { "hold", "hold signal" },
        { "off", "switched off" },
        { "commit", "did not go through" },
        { "change", "not the one the independent review approved" },
        { "reviewer", "asks for a person" },
        { "earlier-reviewer", "asks for a person" },
        { "parent", "belongs to 30 now" },
        { "no-ci", "no CI checks" },
        { "skipped-ci", "skipped every check" },
        { "missing-ci", "are missing on this one: e2e" },
        { "red-ci", "CI is not green" },
        { "stopped-ci", "CI is not green" },
        { "ci-unreadable", "cannot read" },
        { "requested", "Changes were requested" },
        { "threads", "not resolved" },
        { "approval", "approval by a person" },
        { "conflict", "conflicts" },
        { "size", "more than the limit" },
        { "protected", "Sensitive files" },
        { "deleted-tests", "Test files were deleted" },
        { "rounds", "fix rounds" },
        { "same-model", "same model" },
        { "no-model", "cannot tell" },
    };

    [Theory]
    [MemberData(nameof(Blockers))]
    public void Every_rule_can_stop_the_merge(string what, string reason)
    {
        var f = Facts();
        var pr = f.PullRequest;
        f = what switch
        {
            "release" => f with { ReleasedBy = null },
            "hold" => f with { HeldOn = "ticket 12" },
            "off" => f with { SwitchedOff = "main is red" },
            "commit" => f with { PullRequest = pr with { HeadCommit = "c2" } },
            "change" => f with { ChangeId = "change-2" },
            "parent" => f with { ParentChanged = "The ticket belongs to 30 now." },
            "skipped-ci" => f with { PullRequest = pr with { Checks = [Check("ci", CheckState.Skipped)] } },
            "no-ci" => f with { PullRequest = pr with { Checks = [] } },
            "red-ci" => f with { PullRequest = pr with { Checks = [Check("ci", CheckState.Failed)] } },
            "stopped-ci" => f with { PullRequest = pr with { Checks = [Check("ci", CheckState.Stopped)] } },
            "ci-unreadable" => f with { PullRequest = pr with { ChecksProblem = "SpecSmelter cannot read the checks." } },
            "requested" => f with { PullRequest = pr with { ChangesRequestedBy = ["bob"] } },
            "threads" => f with { PullRequest = pr with { OpenThreads = 1 } },
            "approval" => f with { PullRequest = pr with { ApprovalMissing = true } },
            "conflict" => f with { PullRequest = pr with { HasConflicts = true } },
            "size" => f with { Changes = [new("src/Hello.cs", 250, 51)] },
            "protected" => f with { Changes = [new(".github/workflows/ci.yml", 1, 1)] },
            "deleted-tests" => f with { Changes = [new("tests/HelloTests.cs", 0, 10, IsDeleted: true)] },
            _ => f,
        };
        switch (what)
        {
            case "reviewer": f.Run.Reviews = [f.Run.Reviews[0] with { NeedsPerson = "Changes a public API." }]; break;
            case "earlier-reviewer": f.Run.Reviews = [f.Run.Reviews[0] with { NeedsPerson = "Risk for existing data." }, f.Run.Reviews[0]]; break;
            case "missing-ci": f.Run.KnownChecks = ["ci", "e2e"]; break;
            case "rounds": f.Run.FixRounds = 2; break;
            case "same-model": f.Run.ReviewModel = "openrouter/anthropic/claude-opus-5-6"; break;
            case "no-model": f.Run.ReviewModel = null; break;
            default: break;
        }

        var decision = AutoMergeRules.Decide(f);
        Assert.Equal(AutoMergeVerdict.Person, decision.Verdict);
        Assert.Contains(reason, string.Join(" ", decision.Person), StringComparison.Ordinal);
    }

    [Fact]
    public void Gives_ci_time_to_start_on_a_new_commit()
    {
        var f = Facts() with { Now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero) };
        f.Run.PushedAt = f.Now.AddMinutes(-1);
        Assert.Equal(AutoMergeVerdict.Waiting, AutoMergeRules.Decide(f).Verdict);
        Assert.Equal(AutoMergeVerdict.Waiting, AutoMergeRules.Decide(f with { PullRequest = f.PullRequest with { Checks = [] } }).Verdict);

        // The checks of an earlier commit tell what to expect, but only when all of them are back.
        f.Run.SettledChecks = ["ci"];
        Assert.Equal(AutoMergeVerdict.Passed, AutoMergeRules.Decide(f).Verdict);
        f.Run.SettledChecks = ["ci", "e2e"];
        Assert.Equal([MergeWait.ChecksStarting], AutoMergeRules.Decide(f).Waits);
        f.Run.SettledChecks = [];

        f.Run.PushedAt = f.Now.AddMinutes(-10);
        Assert.Equal(AutoMergeVerdict.Passed, AutoMergeRules.Decide(f).Verdict);
        f.Run.KnownChecks = ["ci", "e2e"];
        Assert.Equal(AutoMergeVerdict.Waiting, AutoMergeRules.Decide(f).Verdict);
    }

    [Fact]
    public void Knows_from_merged_pull_requests_which_checks_are_still_to_come()
    {
        var f = Facts() with { Now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero), Expected = new ExpectedChecks([], ["ci"], [], 3) };
        f.Run.PushedAt = f.Now.AddSeconds(-20);
        Assert.Equal(AutoMergeVerdict.Passed, AutoMergeRules.Decide(f).Verdict);

        // Two checks with one name, for example a workflow for the push and for the pull request.
        var twice = AutoMergeRules.Decide(f with { Expected = new ExpectedChecks([], ["ci", "ci"], [], 3) });
        Assert.Equal([MergeWait.ChecksStarting], twice.Waits);
        Assert.Contains("these checks to start: ci.", twice.Waiting[0], StringComparison.Ordinal);

        // One that ran on an earlier commit of this pull request is named once, by the stricter rule.
        f.Run.KnownChecks = ["ci", "e2e"];
        Assert.Equal([MergeWait.ChecksMissing], AutoMergeRules.Decide(f with { Expected = new ExpectedChecks([], ["ci", "e2e"], [], 3) }).Waits);
        Assert.Equal([MergeWait.ChecksMissing], AutoMergeRules.Decide(f with { PullRequest = f.PullRequest with { Checks = [] } }).Waits);
        f.Run.KnownChecks = ["ci"];

        // A check that is gone costs the two minutes, not the merge.
        var gone = f with { Expected = new ExpectedChecks([], ["ci", "old"], [], 3) };
        Assert.Contains("to start: old.", AutoMergeRules.Decide(gone).Waiting[0], StringComparison.Ordinal);
        f.Run.PushedAt = f.Now.AddMinutes(-2);
        Assert.Equal(AutoMergeVerdict.Passed, AutoMergeRules.Decide(gone).Verdict);
    }

    [Fact]
    public void Checks_that_the_branch_rules_require_are_always_waited_for()
    {
        var f = Facts() with { Now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero), Expected = new ExpectedChecks(["e2e"], [], [], 0) };
        f.Run.SettledChecks = ["ci"];
        f.Run.PushedAt = f.Now.AddSeconds(-20);
        Assert.Equal([MergeWait.ChecksStarting], AutoMergeRules.Decide(f).Waits);
        f.Run.PushedAt = f.Now.AddMinutes(-10);
        Assert.Equal([MergeWait.ChecksMissing], AutoMergeRules.Decide(f).Waits);
        f.Run.PushedAt = f.Now.AddMinutes(-31);
        Assert.Contains("require did not start: e2e", AutoMergeRules.Decide(f).Person[0], StringComparison.Ordinal);

        f.Run.PushedAt = f.Now.AddSeconds(-20);
        Assert.Equal(AutoMergeVerdict.Passed, AutoMergeRules.Decide(f with { PullRequest = f.PullRequest with { Checks = [Check("ci", CheckState.Passed), Check("e2e", CheckState.Passed)] } }).Verdict);
    }

    [Fact]
    public void Waits_for_things_that_end_by_themselves()
    {
        var f = Facts();
        Assert.Equal(AutoMergeVerdict.Waiting, AutoMergeRules.Decide(f with { PullRequest = f.PullRequest with { Checks = [Check("ci", CheckState.Pending)] } }).Verdict);
        Assert.Equal(AutoMergeVerdict.Waiting, AutoMergeRules.Decide(f with { PullRequest = f.PullRequest with { HasConflicts = null } }).Verdict);
        Assert.Equal(AutoMergeVerdict.Waiting, AutoMergeRules.Decide(f with { BaseChecks = [Check("ci", CheckState.Failed)] }).Verdict);
        Assert.Equal([MergeWait.Host], AutoMergeRules.Decide(f with { PullRequest = f.PullRequest with { SummaryPending = true } }).Waits);

        // Right after a merge the host works out every pull request again. The reason to wait is the merge.
        var merged = AutoMergeRules.Decide(f with { MergeInProgress = "pull request #6", PullRequest = f.PullRequest with { HasConflicts = null, SummaryPending = true } });
        Assert.Equal(AutoMergeVerdict.Waiting, merged.Verdict);
        Assert.Contains("after the merge of pull request #6", Assert.Single(merged.Waiting), StringComparison.Ordinal);
    }
}
