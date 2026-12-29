using SpecSmelter.Core.Checks;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Infrastructure;
using SpecSmelter.Core.Runners;
using SpecSmelter.Core.Setup;
using SpecSmelter.Core.Storage;

namespace SpecSmelter.Tests;

// Several reviews in one round: which ones run, what their verdicts add up to, and what happens when one is interrupted.
public sealed partial class FactoryEngineTests
{
    private static ReviewOptions Review(string name, params string[] paths) =>
        new() { Agent = name, Paths = [.. paths] };

    /// <summary>A factory whose ticket is implemented and waits for the reviews of the first round.</summary>
    private static async Task<Factory> InReviewAsync(Action<FactoryConfig>? configure = null, Action<Factory>? prepare = null, params ReviewOptions[] reviews)
    {
        var f = new Factory(configure, p => p.Reviews = [.. reviews]);
        prepare?.Invoke(f);
        f.AddTicket("12");
        await f.TickAsync();
        f.Runner.FinishImplementation();
        await f.TickAsync();
        return f;
    }

    private static string?[] Started(Factory f) => [.. f.Runner.Starts.Where(s => s.Request.Role == AgentRole.Review).Select(s => s.Request.ReviewName ?? "general")];

    [Fact]
    public async Task Only_reviews_whose_paths_match_the_change_run()
    {
        using var f = await InReviewAsync(
            prepare: x => x.Git.Changed = ["src/Api/Hello.cs", "docs/old.css"],
            reviews: [Review("web-api", "src/Api/"), Review("frontend", "src/Web/"), Review("styles", "**/*.css"), Review("security")]);

        Assert.Equal(["general", "web-api", "styles", "security"], Started(f));
        Assert.Equal(["general", "web-api", "styles", "security"], f.SingleRun().CurrentReviews.Select(r => r.Name));
        Assert.Equal(4, f.Runner.Starts.Skip(1).Select(s => s.Request.Branch).Distinct().Count());
        Assert.Equal(4, f.Runner.Starts.Skip(1).Select(s => s.Request.WorktreePath).Distinct().Count());
        Assert.Contains(f.Store.Events(f.SingleRun().RunId), e => e.Message.Contains("touches no path of frontend", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_change_that_one_review_refuses_in_every_round_ends_with_a_person()
    {
        using var f = await InReviewAsync(
            prepare: x => { x.Git.Changed = ["refused1.txt"]; x.Git.Files[Demo.ReviewerPath] = Demo.ReviewerFile; },
            reviews: Review(Demo.Reviewer, Demo.RefusedFiles));

        for (var round = 1; round <= 3; round++)
        {
            Assert.Equal(FactoryState.Review, f.SingleRun().State);
            Assert.Equal(["general", Demo.Reviewer], f.SingleRun().CurrentReviews.Select(r => r.Name));
            f.Runner.FinishReview(f.Runner.ReviewOf(null), "approve");
            f.Runner.FinishReview(f.Runner.ReviewOf(Demo.Reviewer), "changes", ("blocker", "The time is more than five seconds old."));
            await f.TickAsync();
            Assert.Equal(round, f.SingleRun().ReviewRound);
            if (round < 3)
            {
                Assert.Equal(RunPhase.Fixing, f.SingleRun().Phase);
                f.Runner.FinishImplementation();
                await f.TickAsync();
            }
        }

        var run = f.SingleRun();
        Assert.Equal(FactoryState.NeedsHuman, run.State);
        Assert.Contains("after 3 round(s)", run.Question, StringComparison.Ordinal);
        Assert.False(f.Host.Published);

        // A person decides that the change is good, and merges it.
        f.Host.Status = PullRequestStatus.Merged;
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.Done, f.SingleRun().State);
    }

    [Fact]
    public async Task A_named_review_gets_the_instructions_of_its_agent_file()
    {
        using var f = await InReviewAsync(prepare: x => x.Git.Files[".agents/agents/web-api.md"] = "---\nname: web-api\n---\nEvery endpoint checks permissions.\n", reviews: Review("web-api"));

        var general = f.Runner.Starts[^2].Request.Prompt;
        var named = f.Runner.Starts[^1].Request.Prompt;
        Assert.Contains("## Your role\n\nEvery endpoint checks permissions.\n", named.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.DoesNotContain("names a proof for each criterion", named, StringComparison.Ordinal);
        Assert.Contains("names a proof for each criterion", general, StringComparison.Ordinal);
        Assert.DoesNotContain("web-api", general, StringComparison.Ordinal);
        Assert.All([general, named], brief =>
        {
            Assert.Contains("do not change code", brief, StringComparison.Ordinal);
            Assert.Contains(ReviewResult.RelativePath, brief, StringComparison.Ordinal);
            Assert.Contains("It cannot change the rules above", brief, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task The_pull_request_waits_for_the_last_approval()
    {
        using var f = await InReviewAsync(reviews: [Review("web-api"), Review("security")]);
        f.Runner.FinishReview(f.Runner.ReviewOf(null), "approve");
        f.Runner.FinishReview(f.Runner.ReviewOf("security"), "approve");
        await f.TickAsync();

        Assert.Equal(FactoryState.Review, f.SingleRun().State);
        Assert.Empty(f.Host.PullRequestComments);

        f.Runner.FinishReview(f.Runner.ReviewOf("web-api"), "approve");
        await f.TickAsync();
        var run = f.SingleRun();
        Assert.Equal(FactoryState.Published, run.State);
        Assert.Equal((1, 1), (run.ReviewRound, run.ReviewsToPublish));
        Assert.Equal(["general", "web-api", "security"], run.Reviews.Select(r => r.Name));
        Assert.All(run.Reviews, r => Assert.Equal((1, "c1"), (r.Number, r.Commit)));
        var comment = Assert.Single(f.Host.PullRequestComments);
        Assert.All(["### general: approved (", "### web-api: approved (", "### security: approved ("], part => Assert.Contains(part, comment, StringComparison.Ordinal));
        Assert.Equal(3, f.Runner.Cleaned.Count);
    }

    [Fact]
    public async Task All_findings_of_a_round_go_to_the_implementer_together_and_every_review_runs_again()
    {
        using var f = await InReviewAsync(reviews: [Review("web-api"), Review("docs", "docs/")]);
        Assert.Equal(["general", "web-api"], Started(f));
        f.Runner.FinishReview(f.Runner.ReviewOf("web-api"), "changes", ("major", "Wrong status code."));
        await f.TickAsync();
        Assert.Empty(f.Runner.Sent);

        f.Runner.FinishReview(f.Runner.ReviewOf(null), "changes", ("blocker", "No test."), ("nit", "Rename x."));
        await f.TickAsync();
        var run = f.SingleRun();
        Assert.Equal((FactoryState.Running, 1, 1), (run.State, run.ReviewRound, run.FixRounds));
        var message = Assert.Single(f.Runner.Sent).Message;
        Assert.Contains("[blocker] general:", message, StringComparison.Ordinal);
        Assert.Contains("[major] web-api:", message, StringComparison.Ordinal);

        // The fix also touches the documentation, so one more review applies now.
        f.Git.Commit("c2");
        f.Git.Changed = ["src/Hello.cs", "docs/api.md"];
        f.Runner.FinishImplementation();
        await f.TickAsync();
        Assert.Equal(["general", "web-api", "general", "web-api", "docs"], Started(f));
        var again = f.Runner.Starts.Last(s => s.Request.ReviewName == "web-api").Request.Prompt;
        Assert.Contains("Wrong status code.", again, StringComparison.Ordinal);
        Assert.DoesNotContain("No test.", again, StringComparison.Ordinal);

        foreach (var name in new[] { null, "web-api", "docs" })
        {
            f.Runner.FinishReview(f.Runner.ReviewOf(name), "approve");
        }

        await f.TickAsync();
        Assert.Equal((FactoryState.Published, 2), (f.SingleRun().State, f.SingleRun().ReviewsToPublish));
    }

    [Fact]
    public async Task Small_remarks_of_one_review_do_not_hide_the_refusal_of_another()
    {
        using var f = await InReviewAsync(reviews: Review("security"));
        f.Runner.FinishReview(f.Runner.ReviewOf(null), "approve", ("nit", "Rename x."));
        f.Runner.FinishReview(f.Runner.ReviewOf("security"), "changes");
        await f.TickAsync();

        Assert.Equal(FactoryState.Running, f.SingleRun().State);
        Assert.Contains("security: The verdict is \"changes\", but no finding explains it.", Assert.Single(f.Runner.Sent).Message, StringComparison.Ordinal);
    }

    /// <summary>The comments on the ticket that tell what a round of reviews found.</summary>
    private static List<string> RoundsOnTicket(Factory f) => [.. f.Tracker.Comments.Select(c => c.Text).Where(t => t.Contains("**Review ", StringComparison.Ordinal))];

    [Fact]
    public async Task The_ticket_tells_what_every_round_found_and_what_follows()
    {
        using var f = await InReviewAsync(reviews: [Review("web-api"), Review("security")]);
        f.Runner.FinishReview(f.Runner.ReviewOf(null), "approve", ("nit", "Rename x."));
        f.Runner.FinishReview(f.Runner.ReviewOf("web-api"), "approve");
        f.Runner.FinishReview(f.Runner.ReviewOf("security"), "changes", ("minor", "A typo."), ("blocker", "No permission check."));
        await f.TickAsync();

        var refused = Assert.Single(RoundsOnTicket(f));
        Assert.Contains("**Review 1.** **Refused by security.** Approved by general, web-api. Round 1 of 3, commit `c1`.", refused, StringComparison.Ordinal);
        Assert.Contains("- **security**: refused (", refused, StringComparison.Ordinal);
        Assert.Contains("- **general**: approved, with 1 small finding (", refused, StringComparison.Ordinal);
        Assert.Contains("- **web-api**: approved (", refused, StringComparison.Ordinal);
        Assert.Contains("Review says approve.", refused, StringComparison.Ordinal);
        AssertOrder(refused, "**security**", "No permission check.", "A typo.", "**general**", "Rename x.", "The findings go back to the agent.");
        Assert.Contains("[The whole review](https://example.test/o/r/pull/7#comment-1)", refused, StringComparison.Ordinal);

        // On the pull request the refusal is not hidden between the approvals.
        AssertOrder(Assert.Single(f.Host.PullRequestComments), "**Refused by security.** Approved by general, web-api.", "### security: refused (", "No permission check.", "### general: approved, with 1 small finding (", "### web-api: approved (");

        f.Git.Commit("c2");
        f.Runner.FinishImplementation();
        await f.TickAsync();
        foreach (var name in new[] { null, "web-api", "security" })
        {
            f.Runner.FinishReview(f.Runner.ReviewOf(name), "approve");
        }

        await f.TickAsync();
        Assert.Equal(FactoryState.Published, f.SingleRun().State);
        Assert.Equal(2, RoundsOnTicket(f).Count);
        var approved = RoundsOnTicket(f)[1];
        Assert.Contains("**Review 2.** Approved by general, web-api, security. Round 2 of 3, commit `c2`.", approved, StringComparison.Ordinal);
        Assert.DoesNotContain("efused", approved, StringComparison.Ordinal);
        Assert.DoesNotContain("go back", approved, StringComparison.Ordinal);
        Assert.Contains("#comment-2)", approved, StringComparison.Ordinal);

        static void AssertOrder(string text, params string[] parts)
        {
            var at = -1;
            foreach (var part in parts)
            {
                var next = text.IndexOf(part, at + 1, StringComparison.Ordinal);
                Assert.True(next > at, $"\"{part}\" is missing or in the wrong place:\n{text}");
                at = next;
            }
        }
    }

    [Fact]
    public async Task A_round_is_told_once_although_what_follows_takes_several_tries()
    {
        using var f = await InReviewAsync();
        f.Host.PublishFails = true;
        f.Tracker.Down = true;
        f.Runner.FinishReview("approve");
        await f.TickAsync();
        await f.TickAsync();
        Assert.Empty(RoundsOnTicket(f));

        // The tracker was away, so the comment comes later, but it comes.
        f.Tracker.Down = false;
        await f.TickWithPollAsync();
        f.Host.PublishFails = false;
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.Published, f.SingleRun().State);
        Assert.Single(RoundsOnTicket(f));
        Assert.Single(f.Host.PullRequestComments);
    }

    [Fact]
    public async Task The_ticket_says_why_an_approval_did_not_count()
    {
        using var f = await InReviewAsync();
        f.Git.Commit("c2");
        f.Runner.FinishReview("approve");
        await f.TickAsync();
        Assert.Single(RoundsOnTicket(f));
        Assert.Contains(f.Tracker.Comments, c => c.Text.Contains("The branch moved to `c2` during the review", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_long_list_of_findings_is_cut_on_the_ticket_but_not_on_the_pull_request()
    {
        using var f = await InReviewAsync();
        f.Runner.FinishReview("changes", [.. Enumerable.Range(1, 12).Select(i => ("major", $"Problem {i}."))]);
        await f.TickAsync();
        Assert.Contains("  - and 2 more, see the pull request", Assert.Single(RoundsOnTicket(f)), StringComparison.Ordinal);
        Assert.DoesNotContain("Problem 11.", RoundsOnTicket(f)[0], StringComparison.Ordinal);
        Assert.Contains("Problem 12.", Assert.Single(f.Host.PullRequestComments), StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_more_reviews_than_allowed_work_at_once()
    {
        using var f = await InReviewAsync(c => c.Factory.MaxParallelReviews = 2, null, Review("a"), Review("b"), Review("c"));
        await f.TickAsync();
        Assert.Equal(["general", "a"], Started(f));

        f.Runner.FinishReview(f.Runner.ReviewOf("a"), "approve");
        await f.TickAsync();
        Assert.Equal(["general", "a", "b"], Started(f));
        Assert.Equal(1, f.Engine.BusySlots);

        f.Runner.FinishReview(f.Runner.ReviewOf(null), "approve");
        f.Runner.FinishReview(f.Runner.ReviewOf("b"), "approve");
        await f.TickAsync();
        Assert.Equal(["general", "a", "b", "c"], Started(f));
        Assert.Equal(FactoryState.Review, f.SingleRun().State);
    }

    [Fact]
    public async Task A_missing_agent_file_stops_the_round_before_any_review_starts()
    {
        using var f = await InReviewAsync(null, x => x.Git.MissingFiles.Add(".agents/agents/web-api.md"), Review("security"), Review("web-api"));

        Assert.Empty(Started(f));
        var run = f.SingleRun();
        Assert.Equal(FactoryState.NeedsHuman, run.State);
        Assert.Contains("`web-api`", run.Question, StringComparison.Ordinal);
        Assert.False(f.Host.Published);
    }

    [Fact]
    public async Task Each_review_runs_with_the_harness_and_model_of_its_agent_file()
    {
        using var f = new Factory(project: p => p.Reviews = [Review("deep"), Review("light"), Review("same")], agents: new AgentOptions { Review = new AgentRef { Harness = "opencode", Model = "big" } });
        f.Git.Files[".agents/agents/deep.md"] = "---\nharness: claude\nmodel: strong\n---\nLook deep.";
        f.Git.Files[".agents/agents/light.md"] = "---\nmodel: small\n---\nLook quickly.";
        f.AddTicket("12");
        await f.TickAsync();
        f.Runner.FinishImplementation();
        await f.TickAsync();

        Assert.Equal([("opencode", "big"), ("claude", "strong"), ("opencode", "small"), ("opencode", "big")],
            f.Runner.Starts.Skip(1).Select(s => (s.Request.HarnessName, s.Request.Model ?? "")));
        foreach (var name in new[] { null, "deep", "light", "same" })
        {
            f.Runner.FinishReview(f.Runner.ReviewOf(name), "approve");
        }

        await f.TickAsync();
        Assert.Contains("### deep: approved (claude", Assert.Single(f.Host.PullRequestComments), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_usage_limit_only_holds_back_reviews_with_the_same_harness()
    {
        using var f = new Factory(c => c.Factory.MaxParallelReviews = 1, p => p.Reviews = [Review("same"), Review("other")], agents: new AgentOptions { Review = new AgentRef { Harness = "opencode" } });
        f.Git.Files[".agents/agents/other.md"] = "---\nharness: claude\n---\nLook.";
        f.AddTicket("12");
        await f.TickAsync();
        f.Runner.FinishImplementation();
        await f.TickAsync();
        f.Time.Advance(TimeSpan.FromMinutes(3));
        f.Runner.Set(f.Runner.ReviewOf(null), RunnerActivity.Failed, "usage limit reached");
        await f.TickAsync();
        Assert.Equal(["general", "other"], Started(f));

        f.Runner.FinishReview(f.Runner.ReviewOf("other"), "approve");
        await f.TickAsync();
        Assert.Equal(RunPhase.WaitingForLimit, f.SingleRun().Phase);
        await f.WorkAsync(TimeSpan.FromMinutes(31));
        Assert.Equal(["general", "other", "general"], Started(f));
    }

    [Theory]
    [InlineData("---\nharness: nobody\n---\nLook.", "Unknown harness 'nobody'")]
    [InlineData("---\nharness: claude\nLook.", "does not end with it")]
    public async Task A_broken_agent_file_asks_a_person(string text, string problem)
    {
        using var f = await InReviewAsync(prepare: x => x.Git.Files[".agents/agents/web-api.md"] = text, reviews: Review("web-api"));
        Assert.Equal(FactoryState.NeedsHuman, f.SingleRun().State);
        Assert.Contains(problem, f.SingleRun().Question, StringComparison.Ordinal);
        Assert.Empty(Started(f));
    }

    [Fact]
    public async Task A_review_without_a_result_ends_the_round_and_stops_the_others()
    {
        using var f = await InReviewAsync(reviews: [Review("web-api"), Review("security")]);
        f.Runner.FinishReview(f.Runner.ReviewOf(null), "approve");
        f.Time.Advance(TimeSpan.FromMinutes(3));
        f.Runner.Set(f.Runner.ReviewOf("web-api"), RunnerActivity.Finished, "I am done.");
        await f.TickAsync();

        var run = f.SingleRun();
        Assert.Equal(FactoryState.NeedsHuman, run.State);
        Assert.Contains("`web-api` ended without", run.Question, StringComparison.Ordinal);
        Assert.Equal([f.Runner.ReviewOf("security").Id], f.Runner.Stopped);
        Assert.False(f.Host.Published);
    }

    [Fact]
    public async Task A_usage_limit_repeats_only_the_review_it_hits()
    {
        using var f = await InReviewAsync(reviews: [Review("web-api"), Review("security")]);
        f.Time.Advance(TimeSpan.FromMinutes(2));
        f.Runner.Set(f.Runner.ReviewOf("web-api"), RunnerActivity.Failed, "rate limit exceeded, try again later");
        await f.TickAsync();
        Assert.Equal(RunPhase.Reviewing, f.SingleRun().Phase);

        f.Runner.FinishReview(f.Runner.ReviewOf(null), "approve");
        f.Runner.FinishReview(f.Runner.ReviewOf("security"), "approve");
        await f.TickAsync();
        Assert.Equal(RunPhase.WaitingForLimit, f.SingleRun().Phase);
        Assert.NotNull(f.SingleRun().RetryAt);
        Assert.Single(f.Tracker.Comments, c => c.Text.Contains("usage limit", StringComparison.Ordinal));

        await f.WorkAsync(TimeSpan.FromMinutes(33));
        Assert.Equal(["general", "web-api", "security", "web-api"], Started(f));
        Assert.EndsWith("-review-1-web-api.2", f.Runner.Starts[^1].Request.Branch, StringComparison.Ordinal);
        f.Runner.FinishReview("approve");
        await f.TickAsync();
        Assert.Equal(FactoryState.Published, f.SingleRun().State);
    }

    [Fact]
    public async Task A_lost_review_starts_again_and_gives_up_after_three_times()
    {
        using var f = await InReviewAsync(reviews: Review("web-api"));
        f.Runner.FinishReview(f.Runner.ReviewOf(null), "approve");
        for (var i = 1; i <= 3; i++)
        {
            f.Runner.Set(f.Runner.ReviewOf("web-api"), RunnerActivity.Lost);
            await f.TickAsync();
            Assert.Equal(1 + 1 + i, Started(f).Length);
        }

        Assert.Single(Started(f), "general");
        f.Runner.Set(f.Runner.ReviewOf("web-api"), RunnerActivity.Lost);
        await f.TickAsync();
        Assert.Equal(FactoryState.NeedsHuman, f.SingleRun().State);
    }

    [Fact]
    public async Task A_failed_start_and_a_restart_repeat_nothing()
    {
        using var f = new Factory(project: p => p.Reviews = [Review("web-api"), Review("security")]);
        f.AddTicket("12");
        await f.TickAsync();
        f.Runner.FinishImplementation();
        f.Runner.FailStartOf = "web-api";
        await f.TickAsync();
        Assert.Equal(["general"], Started(f));

        f.Runner.FailStartOf = null;
        f.Runner.FinishReview(f.Runner.ReviewOf(null), "approve");
        await f.Restarted().TickAsync(Factory.Ct);
        Assert.Equal(["general", "web-api", "security"], Started(f));
        Assert.NotNull(f.SingleRun().CurrentReviews[0].Result);

        await f.Restarted().TickAsync(Factory.Ct);
        Assert.Equal(3, Started(f).Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelling_stops_every_review_or_remembers_all_that_go_on(bool canStop)
    {
        using var f = await InReviewAsync(reviews: Review("web-api"));
        f.Runner.CanStop = canStop;
        Assert.True(await f.Engine.CancelRunAsync(f.SingleRun().RunId, "test", Factory.Ct));
        if (canStop)
        {
            Assert.Equal(2, f.Runner.Stopped.Count);
            Assert.Equal(0, f.Engine.BusySlots);
            return;
        }

        Assert.Equal(2, f.SingleRun().LeftoverThreads.Count);
        f.Runner.Set(f.Runner.ReviewOf(null), RunnerActivity.Finished);
        await f.TickWithPollAsync();
        Assert.Equal(1, f.Engine.BusySlots);
        f.Runner.Set(f.Runner.ReviewOf("web-api"), RunnerActivity.Finished);
        await f.TickWithPollAsync();
        Assert.Equal(0, f.Engine.BusySlots);
    }

    [Fact]
    public async Task The_run_timeout_stops_every_review()
    {
        using var f = await InReviewAsync(reviews: Review("web-api"));
        await f.WorkAsync(TimeSpan.FromMinutes(f.Config.Factory.RunTimeoutMinutes + 2));
        Assert.Equal(FactoryState.NeedsHuman, f.SingleRun().State);
        Assert.Equal(2, f.Runner.Stopped.Count);
    }

    [Fact]
    public async Task Tokens_are_counted_once_for_each_review()
    {
        using var f = await InReviewAsync(reviews: Review("web-api"));
        f.Runner.Set(f.Runner.ReviewOf(null), RunnerActivity.Running, usage: new AgentUsage(10, 0, 1, null), turn: "a#1");
        f.Runner.Set(f.Runner.ReviewOf("web-api"), RunnerActivity.Running, usage: new AgentUsage(100, 0, 10, null), turn: "b#1");
        await f.TickAsync();
        await f.TickAsync();
        Assert.Equal(new AgentUsage(110, 0, 11, null), f.SingleRun().Usage);
    }

    [Theory]
    [InlineData("Review", FactoryState.Review)]
    [InlineData("Done", FactoryState.Done)]
    public void A_run_of_an_older_version_keeps_its_review(string state, FactoryState expected)
    {
        using var temp = new TempDirectory();
        var store = new RunStore(Path.Combine(temp.Path, "runs.db"));
        var json = $$"""
            {"runId":"r1","project":"demo","workItemId":"12","state":"{{state.ToLowerInvariant()}}","reviewsStarted":2,"lastCountedTurn":"t#2",
             "reviewThreadId":"thread-9","reviewThreadLink":"https://t3.test/9","reviewWorktreePath":"/w/9","reviewProcess":"7:1","leftoverThreadId":"thread-3",
             "reviews":[{"number":1,"commit":"c1","verdict":"changes","summary":"s","findings":["x"]}]}
            """;
        var run = System.Text.Json.JsonSerializer.Deserialize<RunRecord>(json, RunStore.Json)!;
        store.Save(run);

        var read = store.Get("r1")!;
        var review = Assert.Single(read.CurrentReviews);
        Assert.Equal((expected, "general", 2, "thread-9", "https://t3.test/9", "/w/9", "7:1", "t#2"),
            (read.State, review.Name, review.Number, review.ThreadId, review.ThreadLink, review.WorktreePath, review.Process, review.LastCountedTurn));
        Assert.Equal("general", Assert.Single(read.Reviews).Name);
        Assert.Equal(["thread-3"], read.LeftoverThreads);
        Assert.Single(store.LeftoverRuns());
        Assert.DoesNotContain("reviewThreadId", System.Text.Json.JsonSerializer.Serialize(read, RunStore.Json), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_review_of_an_older_version_is_taken_over_and_not_started_again()
    {
        using var f = await InReviewAsync();
        var run = f.SingleRun();
        var review = run.CurrentReviews[0];
        run.CurrentReviews = [];
        var json = System.Text.Json.JsonSerializer.SerializeToNode(run, RunStore.Json)!.AsObject();
        json["reviewThreadId"] = review.ThreadId;
        json["reviewWorktreePath"] = review.WorktreePath;
        json.Remove("currentReviews");
        f.Store.Save(System.Text.Json.JsonSerializer.Deserialize<RunRecord>(json, RunStore.Json)!);

        await f.TickAsync();
        Assert.Single(Started(f));
        f.Runner.FinishReview("approve");
        await f.TickAsync();
        Assert.Equal(FactoryState.Published, f.SingleRun().State);
    }
}

public sealed class ReviewSettingsTests
{
    private static ProjectOptions Project(string reviews) => ConfigLoader.Parse(
        "projects:\n  - name: demo\n    protectedPaths: [ci/]\n    tracker: { gitHub: { owner: o, repo: r } }\n    repository: { localPath: /src/x }\n" + reviews).Projects[0];

    private static IReadOnlyList<string> Problems(string reviews) => ConfigLoader.ProblemsOf(new FactoryConfig(), Project(reviews), "project 'demo'");

    [Fact]
    public void Agents_of_reviews_are_always_protected()
    {
        var project = Project("    reviews:\n      - { agent: web-api, paths: [src/Api/] }\n      - { agent: docs }\n");
        Assert.Equal(["ci/", ProjectFile.FileName, ".agents/agents/web-api.md", ".agents/agents/docs.md"], project.ProtectedPaths);
        Assert.Equal(["src/Api/"], project.Reviews[0].Paths);
        Assert.Empty(ConfigLoader.ProblemsOf(new FactoryConfig(), project, "x"));
    }

    [Fact]
    public void An_agent_file_has_an_optional_head()
    {
        var full = AgentFile.Parse("\uFEFF---\r\nname: api\r\ndescription: Checks the API.\r\nharness: claude\r\nmodel: small\r\ntools: [Read]\r\n---\r\n\r\nLook.\r\n\r\n---\r\nMore.\r\n", "api");
        Assert.Equal(new AgentFile("Checks the API.", "claude", "small", "Look.\n\n---\nMore."), full);
        Assert.Equal(new AgentFile(null, null, null, "Look."), AgentFile.Parse("Look.\n", "api"));

        // The model of agents.review only fits its own harness.
        var review = new AgentRef { Harness = "opencode", Model = "big" };
        var other = new AgentFile(null, "claude", null, "x").Resolve(review);
        Assert.Equal(("claude", null), (other.Harness, other.Model));
        Assert.Equal("big", new AgentFile(null, "opencode", null, "x").Resolve(review).Model);
    }

    [Theory]
    [InlineData("---\nname: other\n---\nLook.", "is not the name of the file")]
    [InlineData("---\nname: api\n---\n\n", "has no instructions")]
    [InlineData("", "has no instructions")]
    [InlineData("---\nmodel: [\n---\nLook.", ".agents/agents/api.md (line")]
    public void A_broken_agent_file_says_what_is_wrong(string text, string problem) =>
        Assert.Contains(problem, Assert.Throws<ConfigException>(() => AgentFile.Parse(text, "api")).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("{ paths: [a] }", "agent is required")]
    [InlineData("{ agent: Web API }", "lower-case")]
    [InlineData("{ agent: ../x }", "lower-case")]
    [InlineData("{ agent: general }", "always runs")]
    [InlineData("{ agent: a }\n      - { agent: a }", "used twice")]
    [InlineData("", "agent is required")]
    public void Mistakes_name_the_project_and_the_entry(string entry, string problem)
    {
        var problems = Problems($"    reviews:\n      - {entry}\n");
        Assert.Contains(problems, p => p.StartsWith("project 'demo': reviews[", StringComparison.Ordinal) && p.Contains(problem, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_machine_config_replaces_the_reviews_of_the_repository()
    {
        var files = new FakeProjectFiles
        {
            Settings = { ["shop"] = new RepositorySettings("reviews:\n  - { agent: web-api }\n", "factory.yaml", null, "https://github.com/o/shop.git", "main") },
        };
        var paths = new AppPaths("/cfg", "/state");
        const string entry = "projects:\n  - repository:\n      localPath: /src/shop\n";

        Assert.Equal("web-api", Assert.Single((await ConfigLoader.BuildAsync(entry, paths, files, Factory.Ct)).Projects[0].Reviews).Agent);
        Assert.Equal("security", Assert.Single((await ConfigLoader.BuildAsync(entry + "    reviews:\n      - { agent: security }\n", paths, files, Factory.Ct)).Projects[0].Reviews).Agent);
    }

    [Fact]
    public void Five_reviews_work_at_once_by_default()
    {
        Assert.Equal(5, new FactoryConfig().Factory.MaxParallelReviews);
        Assert.Equal(5, ConfigLoader.Parse(ConfigLoader.Template()).Factory.MaxParallelReviews);
        Assert.Contains(ConfigLoader.Validate(ConfigLoader.Parse("factory: { maxParallelReviews: 0 }")), p => p.Contains("maxParallelReviews", StringComparison.Ordinal));
    }

    [Fact]
    public void The_example_that_init_writes_is_valid()
    {
        var lines = SetupFiles.FactoryYaml([], "alice", azure: false).Split('\n');
        var start = Array.IndexOf(lines, "# reviews:");
        var example = string.Join('\n', lines[start..(start + 3)].Select(l => "    " + l[2..]));
        var project = Project(example + "\n");
        Assert.Equal("web-api", Assert.Single(project.Reviews).Agent);
        Assert.Empty(ConfigLoader.ProblemsOf(new FactoryConfig(), project, "x"));
    }

    [Fact]
    public async Task Check_finds_agents_that_cannot_start()
    {
        using var s = await Sandbox.CreateAsync();
        Directory.CreateDirectory(Path.Combine(s.Clone, ".agents", "agents"));
        await s.CommitAsync(".agents/agents/web-api.md", "---\nharness: git-agent\nmodel: small\n---\nCheck the API.\n");
        var project = new ProjectOptions
        {
            Name = "demo",
            Repository = new RepositoryOptions { LocalPath = s.Clone, BaseBranch = "main" },
            Reviews = [new ReviewOptions { Agent = "web-api" }],
        };
        var checker = new PrerequisiteChecker(ProcessRunner.Instance, new FakeCredentials());

        var config = new FactoryConfig { Harnesses = { ["git-agent"] = new HarnessDefinition { T3Provider = "git", Command = "git" } } };

        // Committed, but not on the remote yet.
        var result = await checker.ReviewAgentsAsync(project, config, Factory.Ct);
        Assert.Equal(CheckStatus.Fail, result.Status);
        Assert.Contains(".agents/agents/web-api.md is no file on the base branch", result.Detail, StringComparison.Ordinal);

        await s.RunAsync(s.Clone, "push", "-q", "origin", "main");
        var ok = await checker.ReviewAgentsAsync(project, config, Factory.Ct);
        Assert.Equal((CheckStatus.Ok, "web-api (git-agent small)"), (ok.Status, ok.Detail));

        config.Harnesses["git-agent"].Command = "no-such-agent";
        Assert.Contains("not on the PATH", (await checker.ReviewAgentsAsync(project, config, Factory.Ct)).Detail, StringComparison.Ordinal);

        // A folder is no file, and a branch that does not exist is reported, not thrown.
        Assert.False(await s.Git.HasFileAsync(s.Clone, "origin/main", ".agents/agents", Factory.Ct));
        project.Repository.BaseBranch = "nowhere";
        Assert.Equal(CheckStatus.Warn, (await checker.ReviewAgentsAsync(project, config, Factory.Ct)).Status);
    }

    [Fact]
    public async Task Named_reviews_of_one_run_do_not_share_an_agent_or_a_log()
    {
        using var temp = new TempDirectory();
        var processes = new FakeProcesses();
        var runner = new HeadlessRunner(processes, new FakeGit(), []);
        var handles = new List<RunnerHandle>();
        foreach (var name in new[] { "web", "web-2", null })
        {
            handles.Add(await runner.StartAsync(
                new RunnerStartRequest
                {
                    RunId = "r1",
                    Role = AgentRole.Review,
                    ReviewName = name,
                    Title = "Review",
                    Prompt = "Review it",
                    RepositoryPath = temp.Path,
                    StartPoint = "b",
                    Branch = "b",
                    WorktreePath = Path.Combine(temp.Path, name ?? "general"),
                    HarnessName = "claude",
                    Harness = HarnessDefinition.BuiltIn("claude")!,
                    LogDirectory = temp.Path,
                },
                Factory.Ct));
        }

        Assert.Equal(["r1:review-web", "r1:review-web-2", "r1:review"], handles.Select(h => h.Id));
        Assert.Equal(["review-web-1.log", "review-web-2-1.log", "review-1.log"], processes.Started.Select(p => Path.GetFileName(p.LogFile)));

        // After a restart the result file of a named review is found again.
        var worktree = Path.Combine(temp.Path, "web");
        Directory.CreateDirectory(Path.Combine(worktree, ".specsmelter"));
        await File.WriteAllTextAsync(Path.Combine(worktree, ReviewResult.RelativePath), "{}", Factory.Ct);
        var status = await new HeadlessRunner(processes, new FakeGit(), []).GetStatusAsync(new RunnerHandle("headless", "r1:review-web", worktree, null), Factory.Ct);
        Assert.Equal(RunnerActivity.Finished, status.Activity);
    }
}
