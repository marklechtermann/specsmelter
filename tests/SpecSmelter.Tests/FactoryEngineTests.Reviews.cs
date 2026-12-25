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
        new() { Name = name, Skill = $".agents/skills/{name}/SKILL.md", Paths = [.. paths] };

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
    public async Task A_named_review_follows_its_skill_from_the_base_branch()
    {
        using var f = await InReviewAsync(reviews: Review("web-api"));

        var general = f.Runner.Starts[^2].Request.Prompt;
        var named = f.Runner.Starts[^1].Request.Prompt;
        Assert.Contains($"git show \"{f.Context.BaseRef}:.agents/skills/web-api/SKILL.md\"", named, StringComparison.Ordinal);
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
        Assert.All(["### general: approve", "### web-api: approve", "### security: approve"], part => Assert.Contains(part, comment, StringComparison.Ordinal));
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
    public async Task A_missing_skill_stops_the_round_before_any_review_starts()
    {
        using var f = await InReviewAsync(null, x => x.Git.MissingFiles.Add(".agents/skills/web-api/SKILL.md"), Review("security"), Review("web-api"));

        Assert.Empty(Started(f));
        var run = f.SingleRun();
        Assert.Equal(FactoryState.NeedsHuman, run.State);
        Assert.Contains("`web-api`", run.Question, StringComparison.Ordinal);
        Assert.False(f.Host.Published);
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
    public void Skills_of_reviews_are_always_protected()
    {
        var project = Project("    reviews:\n      - { name: web-api, skill: skills/api/SKILL.md, paths: [src/Api/] }\n      - { name: docs, skill: docs/review.md }\n");
        Assert.Equal(["ci/", ProjectFile.FileName, "skills/api/", "docs/review.md"], project.ProtectedPaths);
        Assert.Equal(["src/Api/"], project.Reviews[0].Paths);
        Assert.Empty(ConfigLoader.ProblemsOf(new FactoryConfig(), project, "x"));
    }

    [Theory]
    [InlineData("{ skill: a.md }", "name is required")]
    [InlineData("{ name: Web API, skill: a.md }", "lower-case")]
    [InlineData("{ name: general, skill: a.md }", "always runs")]
    [InlineData("{ name: a, skill: a.md }\n      - { name: a, skill: a.md }", "used twice")]
    [InlineData("{ name: a }", "skill is required")]
    [InlineData("{ name: a, skill: /etc/passwd }", "inside the repository")]
    [InlineData("{ name: a, skill: skills/../../x.md }", "inside the repository")]
    [InlineData("{ name: a, skill: 'a`b.md' }", "inside the repository")]
    [InlineData("{ name: a, skill: '**/*.md' }", "inside the repository")]
    [InlineData("", "name is required")]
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
            Settings = { ["shop"] = new RepositorySettings("reviews:\n  - { name: web-api, skill: a.md }\n", "factory.yaml", null, "https://github.com/o/shop.git", "main") },
        };
        var paths = new AppPaths("/cfg", "/state");
        const string entry = "projects:\n  - repository:\n      localPath: /src/shop\n";

        Assert.Equal("web-api", Assert.Single((await ConfigLoader.BuildAsync(entry, paths, files, Factory.Ct)).Projects[0].Reviews).Name);
        Assert.Equal("security", Assert.Single((await ConfigLoader.BuildAsync(entry + "    reviews:\n      - { name: security, skill: b.md }\n", paths, files, Factory.Ct)).Projects[0].Reviews).Name);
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
        var example = string.Join('\n', lines[start..(start + 4)].Select(l => "    " + l[2..]));
        var project = Project(example + "\n");
        Assert.Equal(("web-api", ".agents/skills/web-api-review/SKILL.md"), (Assert.Single(project.Reviews).Name, project.Reviews[0].Skill));
        Assert.Empty(ConfigLoader.ProblemsOf(new FactoryConfig(), project, "x"));
    }

    [Fact]
    public async Task Check_finds_skills_that_are_not_on_the_base_branch()
    {
        using var s = await Sandbox.CreateAsync();
        Directory.CreateDirectory(Path.Combine(s.Clone, "skills"));
        await s.CommitAsync("skills/api.md", "Check the API.\n");
        var project = new ProjectOptions
        {
            Name = "demo",
            Repository = new RepositoryOptions { LocalPath = s.Clone, BaseBranch = "main" },
            Reviews = [new ReviewOptions { Name = "web-api", Skill = "skills/api.md" }],
        };
        var checker = new PrerequisiteChecker(ProcessRunner.Instance, new FakeCredentials());

        // Committed, but not on the remote yet.
        var result = await checker.ReviewSkillsAsync(project, Factory.Ct);
        Assert.Equal(CheckStatus.Fail, result.Status);
        Assert.Contains("web-api (skills/api.md)", result.Detail, StringComparison.Ordinal);

        await s.RunAsync(s.Clone, "push", "-q", "origin", "main");
        Assert.Equal(CheckStatus.Ok, (await checker.ReviewSkillsAsync(project, Factory.Ct)).Status);

        // A folder is no file, and a branch that does not exist is reported, not thrown.
        Assert.False(await s.Git.HasFileAsync(s.Clone, "origin/main", "skills", Factory.Ct));
        project.Repository.BaseBranch = "nowhere";
        Assert.Equal(CheckStatus.Warn, (await checker.ReviewSkillsAsync(project, Factory.Ct)).Status);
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
