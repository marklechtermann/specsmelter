using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Runners;
using SpecSmelter.Core.Setup;

namespace SpecSmelter.Tests;

public sealed partial class FactoryEngineTests
{
    [Fact]
    public async Task Ticket_goes_from_ready_to_done_through_gate_review_and_merge()
    {
        using var f = new Factory();
        f.AddTicket("12");

        // Poll, intake, claim, agent start.
        await f.TickAsync();
        var run = f.SingleRun();
        Assert.Equal(FactoryState.Running, run.State);
        Assert.Equal(RunPhase.Implementing, run.Phase);
        var start = Assert.Single(f.Runner.Starts).Request;
        Assert.Equal(AgentRole.Implement, start.Role);
        Assert.Equal("origin/main", start.StartPoint);
        Assert.StartsWith("specsmelter/12-add-a-greeting-endpoint-", start.Branch, StringComparison.Ordinal);
        Assert.Contains("GET /hello", start.Prompt, StringComparison.Ordinal);
        Assert.Equal([FactoryState.Claimed, FactoryState.Running], f.Tracker.States.Select(s => s.State));
        Assert.Contains("agent-running", f.Tracker.TagsOf("12"));
        Assert.DoesNotContain("ready-for-agent", f.Tracker.TagsOf("12"));
        Assert.True(File.Exists(Path.Combine(f.Paths.RunDirectory(run.RunId), "brief.md")));

        // The agent finishes; the gate is green; push, draft PR, review starts.
        f.Runner.FinishImplementation();
        await f.TickAsync();
        run = f.SingleRun();
        Assert.Equal(FactoryState.Review, run.State);
        Assert.Equal(RunPhase.Reviewing, run.Phase);
        Assert.Equal("build passed, test passed", run.GateSummary);
        var push = Assert.Single(f.Git.Pushes);
        Assert.Equal(run.Branch, push.Branch);
        Assert.Equal("secret", push.Token?.Value);
        var draft = Assert.Single(f.Host.Created);
        Assert.Contains("Closes #12", draft.Body, StringComparison.Ordinal);
        Assert.Equal(7, run.PullRequestNumber);
        var review = f.Runner.Starts[^1].Request;
        Assert.Equal(AgentRole.Review, review.Role);
        Assert.Equal("opencode", review.HarnessName);
        Assert.Equal(run.Branch, review.StartPoint);

        // The reviewer approves; the PR is published.
        f.Runner.FinishReview("approve");
        await f.TickAsync();
        run = f.SingleRun();
        Assert.Equal(FactoryState.Published, run.State);
        Assert.True(f.Host.Published);
        Assert.Single(f.Host.PullRequestComments);
        Assert.Contains("pr-published", f.Tracker.TagsOf("12"));

        // Nothing happens until a person merges.
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.Published, f.SingleRun().State);

        f.Host.Status = PullRequestStatus.Merged;
        await f.TickWithPollAsync();
        run = f.SingleRun();
        Assert.Equal(FactoryState.Done, run.State);
        Assert.NotNull(run.FinishedAt);
        Assert.DoesNotContain(f.Tracker.TagsOf("12"), t => f.Config.Signals.All.Contains(t));
        Assert.Equal(["thread-1", "thread-2"], f.Runner.Cleaned.Order(StringComparer.Ordinal));
        Assert.All(f.Tracker.Comments, c => Assert.StartsWith("**SpecSmelter**", c.Text, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Ticket_without_acceptance_criteria_from_an_unknown_person_goes_to_needs_info()
    {
        using var f = new Factory();
        f.AddTicket("5", readySetBy: "mallory", acceptanceCriteria: false);

        await f.TickAsync();

        var run = f.SingleRun();
        Assert.Equal(FactoryState.NeedsInfo, run.State);
        Assert.Empty(f.Runner.Starts);
        Assert.Contains("needs-info", f.Tracker.TagsOf("5"));
        var comment = Assert.Single(f.Tracker.Comments).Text;
        Assert.Contains("mallory", comment, StringComparison.Ordinal);
        Assert.Contains("Acceptance criteria", comment, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ticket_with_open_predecessor_waits_without_a_run()
    {
        using var f = new Factory();
        var item = f.AddTicket("8");
        f.Tracker.Items["8"] = item with { Predecessors = [new PredecessorInfo("7", "Earlier step", IsDone: false)] };

        await f.TickAsync();

        Assert.Empty(f.Store.Recent());
        Assert.Contains(f.Context.Health.Waiting, w => w.Contains("Predecessors", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Red_gate_gets_repair_rounds_and_then_a_human()
    {
        using var f = new Factory(c => c.Factory.RepairRounds = 2);
        f.AddTicket("12");
        f.Gate.Outcomes.Enqueue(false);
        f.Gate.Outcomes.Enqueue(false);
        f.Gate.Outcomes.Enqueue(false);
        await f.TickAsync();

        for (var round = 1; round <= 2; round++)
        {
            f.Runner.FinishImplementation();
            await f.TickAsync();
            var run = f.SingleRun();
            Assert.Equal(FactoryState.Running, run.State);
            Assert.Equal(RunPhase.Repairing, run.Phase);
            Assert.Equal(round, run.RepairRound);
            Assert.Contains("Failed HelloTests.Greets", f.Runner.Sent[^1].Message, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(run.WorktreePath!, AgentResult.RelativePath)));
            Assert.Contains($"The work goes back to the agent (repair round {round} of 2). Script gate failed: build passed, test failed (1)", f.Tracker.Comments[^1].Text, StringComparison.Ordinal);
        }

        f.Runner.FinishImplementation();
        await f.TickAsync();

        var final = f.SingleRun();
        Assert.Equal(FactoryState.NeedsHuman, final.State);
        Assert.Contains("No repair round left", final.Question, StringComparison.Ordinal);
        Assert.Equal(1, f.Context.Health.ConsecutiveFailures);
        Assert.Empty(f.Git.Pushes);
    }

    [Fact]
    public async Task Change_to_protected_paths_goes_to_a_human_without_push()
    {
        using var f = new Factory();
        f.AddTicket("12");
        f.Git.Changed = ["src/Hello.cs", ".github/workflows/ci.yml"];
        await f.TickAsync();

        f.Runner.FinishImplementation();
        await f.TickAsync();

        var run = f.SingleRun();
        Assert.Equal(FactoryState.NeedsHuman, run.State);
        Assert.Contains(".github/workflows/ci.yml", run.Question, StringComparison.Ordinal);
        Assert.Equal(0, f.Gate.Calls);
        Assert.Empty(f.Git.Pushes);
    }

    [Fact]
    public async Task Uncommitted_work_is_sent_back_as_a_repair_round()
    {
        using var f = new Factory();
        f.AddTicket("12");
        f.Git.Uncommitted = ["src/Hello.cs"];
        await f.TickAsync();

        f.Runner.FinishImplementation();
        await f.TickAsync();

        var run = f.SingleRun();
        Assert.Equal(RunPhase.Repairing, run.Phase);
        Assert.Contains("src/Hello.cs", f.Runner.Sent[^1].Message, StringComparison.Ordinal);
        Assert.Equal(0, f.Gate.Calls);
    }

    [Fact]
    public async Task Blocked_agent_waits_for_an_answer_from_the_ticket()
    {
        using var f = new Factory();
        f.AddTicket("12");
        await f.TickAsync();

        f.Runner.FinishImplementation("blocked", "Unclear", "Which status code for unknown users?", "Should it be 404?");
        await f.TickAsync();
        var run = f.SingleRun();
        Assert.Equal(FactoryState.NeedsHuman, run.State);
        Assert.Equal(RunPhase.AwaitingAnswer, run.Phase);
        Assert.Contains("Should it be 404?", run.Question, StringComparison.Ordinal);
        Assert.Equal(0, f.Context.Health.ConsecutiveFailures);

        f.Time.Advance(TimeSpan.FromMinutes(5));
        f.Tracker.HumanComments.Add(new TrackerComment("c1", "alice", "Use 404.", f.Time.GetUtcNow(), IsFromFactory: false));
        await f.TickWithPollAsync();

        run = f.SingleRun();
        Assert.Equal(FactoryState.Running, run.State);
        var sent = f.Runner.Sent[^1];
        Assert.Equal("thread-1", sent.ThreadId);
        Assert.Contains("Use 404.", sent.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Review_with_blocking_findings_sends_a_fix_round_to_the_implementer()
    {
        using var f = new Factory();
        f.AddTicket("12");
        await f.TickAsync();
        f.Runner.FinishImplementation();
        await f.TickAsync();

        f.Runner.FinishReview("changes", ("major", "Null input crashes the handler."), ("nit", "Rename x."));
        await f.TickAsync();

        var run = f.SingleRun();
        Assert.Equal(FactoryState.Running, run.State);
        Assert.Equal(RunPhase.Fixing, run.Phase);
        Assert.Equal(1, run.ReviewRound);
        Assert.Empty(run.CurrentReviews);
        var sent = f.Runner.Sent[^1];
        Assert.Equal("thread-1", sent.ThreadId);
        Assert.Contains("Null input crashes the handler.", sent.Message, StringComparison.Ordinal);
        Assert.False(f.Host.Published);

        // The fix passes the gate; the same PR is reused and a second review starts.
        f.Runner.FinishImplementation();
        await f.TickAsync();
        run = f.SingleRun();
        Assert.Equal(FactoryState.Review, run.State);
        Assert.Equal(2, f.Host.Created.Count);
        Assert.Equal("thread-3", Assert.Single(run.CurrentReviews).ThreadId);
        Assert.EndsWith("-review-2", f.Runner.Starts[^1].Request.Branch, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Review_rounds_are_limited()
    {
        using var f = new Factory(c => c.Factory.ReviewRounds = 1);
        f.AddTicket("12");
        await f.TickAsync();
        f.Runner.FinishImplementation();
        await f.TickAsync();

        f.Runner.FinishReview("changes", ("blocker", "Deletes user data."));
        await f.TickAsync();

        var run = f.SingleRun();
        Assert.Equal(FactoryState.NeedsHuman, run.State);
        Assert.Contains("blocking findings", run.Question, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Agent_question_in_the_thread_goes_to_a_human()
    {
        using var f = new Factory();
        f.AddTicket("12");
        await f.TickAsync();

        f.Runner.Set(f.Runner.LastImplement, RunnerActivity.WaitingForInput, "May I add a package?");
        await f.TickAsync();

        var run = f.SingleRun();
        Assert.Equal(FactoryState.NeedsHuman, run.State);
        Assert.Equal(RunPhase.AwaitingAnswer, run.Phase);
        Assert.Contains("May I add a package?", run.Question, StringComparison.Ordinal);

        // Someone answers directly in the T3 Code thread.
        f.Runner.Set(f.Runner.LastImplement, RunnerActivity.Running);
        await f.TickAsync();
        Assert.Equal(FactoryState.Running, f.SingleRun().State);
    }

    [Fact]
    public async Task Idle_thread_without_result_file_gets_a_grace_period()
    {
        using var f = new Factory();
        f.AddTicket("12");
        await f.TickAsync();

        f.Runner.Set(f.Runner.LastImplement, RunnerActivity.Finished, "I think I am done?");
        await f.TickAsync();
        Assert.Equal(FactoryState.Running, f.SingleRun().State);

        f.Time.Advance(TimeSpan.FromMinutes(2));
        await f.TickAsync();
        var run = f.SingleRun();
        Assert.Equal(FactoryState.NeedsHuman, run.State);
        Assert.Contains("I think I am done?", run.Question, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_timeout_goes_to_a_human()
    {
        using var f = new Factory(c => c.Factory.RunTimeoutMinutes = 30);
        f.AddTicket("12");
        await f.TickAsync();

        await f.WorkAsync(TimeSpan.FromMinutes(31));

        Assert.Contains("timeout", f.SingleRun().Question, StringComparison.Ordinal);
        Assert.Equal(["thread-1"], f.Runner.Stopped);
    }

    [Fact]
    public async Task Slot_limit_keeps_the_second_ticket_waiting()
    {
        using var f = new Factory(c => c.Factory.MaxParallelRuns = 1);
        f.AddTicket("1", "First");
        f.AddTicket("2", "Second");

        await f.TickAsync();

        Assert.Single(f.Store.OpenRuns());
        Assert.Contains(f.Context.Health.Waiting, w => w.Contains("free run slot", StringComparison.Ordinal));
        Assert.Equal(2, f.Context.Health.ReadyCount);
    }

    [Fact]
    public async Task Tickets_of_the_same_spec_run_one_after_the_other()
    {
        using var f = new Factory(c => c.Factory.MaxParallelRuns = 3);
        f.AddTicket("1", "First");
        f.AddTicket("2", "Second");

        await f.TickAsync();

        Assert.Single(f.Store.OpenRuns());
        Assert.Contains(f.Context.Health.Waiting, w => w.Contains("spec 10", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Tickets_without_a_spec_run_at_the_same_time()
    {
        using var f = new Factory(c => c.Factory.MaxParallelRuns = 3);
        foreach (var (id, ticket) in new[] { "1", "2", "3" }.Zip(Demo.Plan(2, 1, [])))
        {
            f.AddTicket(id, ticket.Title, inSpec: false, acceptanceCriteria: false, description: ticket.Text);
        }

        await f.TickAsync();

        Assert.Equal(["1", "2", "3"], f.Store.OpenRuns().Select(r => r.WorkItemId).Order(StringComparer.Ordinal));
        Assert.All(f.Store.OpenRuns(), r => Assert.Equal(FactoryState.Running, r.State));
    }

    [Fact]
    public async Task Circuit_breaker_pauses_the_lane_until_resumed()
    {
        using var f = new Factory(c => c.Factory.FailuresBeforePause = 1);
        f.AddTicket("1", "First");
        f.Git.Changed = [".github/workflows/ci.yml"];
        await f.TickAsync();
        f.Runner.FinishImplementation();
        await f.TickAsync();
        Assert.True(f.Context.Health.LanePaused);

        f.AddTicket("2", "Second", description: "Other work.");
        f.Tracker.Items["2"] = f.Tracker.Items["2"] with { Parent = null };
        await f.TickWithPollAsync();
        Assert.Single(f.Store.Recent());
        Assert.Contains("lane paused by the circuit breaker", f.Context.Health.Waiting);

        Assert.True(f.Engine.ResumeLane("demo"));
        await f.TickAsync();
        Assert.Equal(2, f.Store.Recent().Count);
        Assert.False(f.Context.Health.LanePaused);
    }

    [Fact]
    public async Task Pause_stops_dispatch_but_not_running_runs()
    {
        using var f = new Factory();
        f.AddTicket("1", "First");
        await f.TickAsync();

        f.Engine.Pause();
        f.AddTicket("2", "Second");
        f.Tracker.Items["2"] = f.Tracker.Items["2"] with { Parent = null };
        f.Runner.FinishImplementation();
        await f.TickWithPollAsync();

        Assert.Single(f.Store.Recent());
        Assert.Equal(FactoryState.Review, f.SingleRun().State);
        Assert.True(f.Engine.Paused);
    }

    [Fact]
    public async Task Setting_ready_again_supersedes_a_stuck_run()
    {
        using var f = new Factory();
        f.AddTicket("12");
        await f.TickAsync();
        f.Runner.Set(f.Runner.LastImplement, RunnerActivity.Failed);
        f.Time.Advance(TimeSpan.FromMinutes(2));
        await f.TickAsync();
        Assert.Equal(FactoryState.NeedsHuman, f.SingleRun().State);

        f.Tracker.SetReady("12");
        await f.TickWithPollAsync();

        var runs = f.Store.Recent();
        Assert.Equal(2, runs.Count);
        Assert.Contains(runs, r => r.State == FactoryState.Cancelled);
        Assert.Contains(runs, r => r.State == FactoryState.Running);
    }

    [Fact]
    public async Task Cancel_ends_the_run_and_clears_the_signals()
    {
        using var f = new Factory();
        f.AddTicket("12");
        await f.TickAsync();
        var run = f.SingleRun();

        Assert.True(await f.Engine.CancelRunAsync(run.RunId, "not needed", Factory.Ct));
        Assert.False(await f.Engine.CancelRunAsync(run.RunId, "again", Factory.Ct));

        Assert.Equal(FactoryState.Cancelled, f.SingleRun().State);
        Assert.DoesNotContain(f.Tracker.TagsOf("12"), t => f.Config.Signals.All.Contains(t));
    }

    [Fact]
    public async Task Shadow_mode_only_reports()
    {
        using var f = new Factory(c => c.Factory.ShadowMode = true);
        f.AddTicket("12");

        await f.TickAsync();

        Assert.Empty(f.Store.Recent());
        Assert.Empty(f.Tracker.States);
        Assert.Contains(f.Bus.Recent(), e => e.Kind == "shadow" && e.Message.Contains("would claim", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Open_runs_survive_a_restart()
    {
        using var f = new Factory();
        f.AddTicket("12");
        await f.TickAsync();
        f.Runner.FinishImplementation();

        // A new engine on the same store and runner picks the run up where it was.
        var engine = new Core.Engine.FactoryEngine(f.Config, f.Paths, f.Store, f.Runner, f.Gate, f.Git, f.Bus,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, f.Time, [f.Context]);
        await engine.TickAsync(Factory.Ct);

        Assert.Equal(FactoryState.Review, f.SingleRun().State);
    }

    [Fact]
    public async Task Board_follows_the_factory_state()
    {
        var board = new FakeBoard();
        using var f = new Factory(board: board);
        f.AddTicket("12");

        await f.TickAsync();
        f.Runner.FinishImplementation();
        await f.TickAsync();
        f.Runner.FinishReview("approve");
        await f.TickAsync();
        f.Host.Status = PullRequestStatus.Merged;
        await f.TickWithPollAsync();

        Assert.Equal(
            [FactoryState.Claimed, FactoryState.Running, FactoryState.Review, FactoryState.Published, FactoryState.Done],
            board.Moves.Select(m => m.State));
        Assert.All(board.Moves, m => Assert.Equal("12", m.Id));
    }

    [Fact]
    public async Task Board_failure_is_reported_and_the_run_goes_on()
    {
        var board = new FakeBoard { Fail = true };
        using var f = new Factory(board: board);
        f.AddTicket("12");

        await f.TickAsync();

        Assert.Equal(FactoryState.Running, f.SingleRun().State);
        Assert.Null(f.SingleRun().LastError);
        Assert.Contains(f.Bus.Recent(), e => e.Kind == "board" && e.Level == "warn" && e.Message.Contains("not accessible", StringComparison.Ordinal));
    }
}
