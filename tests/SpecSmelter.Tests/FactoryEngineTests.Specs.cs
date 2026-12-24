using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;

namespace SpecSmelter.Tests;

/// <summary>A person releases a spec, and the factory works through its tickets.</summary>
public sealed partial class FactoryEngineTests
{
    private static async Task FinishAsync(Factory f)
    {
        f.Runner.FinishImplementation();
        await f.TickAsync();
        f.Runner.FinishReview("approve");
        await f.TickAsync();
        f.Host.Status = PullRequestStatus.Merged;
        await f.TickWithPollAsync();
        f.Host.Status = PullRequestStatus.Draft;
    }

    private static string LastOn(Factory f, string id) => f.Tracker.Comments.Last(c => c.Id == id).Text;

    [Fact]
    public async Task A_released_spec_starts_its_tickets_one_after_the_other()
    {
        using var f = new Factory(c => c.Factory.MaxParallelRuns = 3);
        f.AddSpec("12", "13");

        await f.TickAsync();
        Assert.Equal("12", Assert.Single(f.Store.OpenRuns()).WorkItemId);
        Assert.Equal(["agent-running"], f.Tracker.TagsOf("10"));
        Assert.Equal(["bug", "agent-running"], f.Tracker.TagsOf("12"));
        Assert.Equal(["bug"], f.Tracker.TagsOf("13"));
        Assert.Contains("Released by alice", LastOn(f, "10"), StringComparison.Ordinal);
        Assert.Contains(f.Context.Health.Waiting, w => w.Contains("1 more ticket(s) wait until ticket 12 is merged", StringComparison.Ordinal));

        await FinishAsync(f);
        Assert.Equal("13", Assert.Single(f.Store.OpenRuns()).WorkItemId);
        Assert.Equal(["agent-running"], f.Tracker.TagsOf("10"));

        await FinishAsync(f);
        Assert.Empty(f.Store.OpenRuns());
        Assert.Empty(f.Tracker.TagsOf("10"));
        Assert.Contains("- 12: Step 12 (merged)\n- 13: Step 13 (merged)", LastOn(f, "10"), StringComparison.Ordinal);
        Assert.Equal(2, f.Tracker.Comments.Count(c => c.Id == "10"));

        await f.TickWithPollAsync();
        Assert.Equal(2, f.Store.Recent().Count);
    }

    [Fact]
    public async Task Tickets_added_later_wait_until_the_spec_is_released_again()
    {
        using var f = new Factory();
        f.AddSpec("12");
        await f.TickAsync();
        f.AddTicket("13");
        f.Tracker.Items["13"] = f.Tracker.Items["13"] with { Tags = [] };
        f.Tracker.Children["10"].Add(new ChildItem("13", "Step 13", IsDone: false));
        await FinishAsync(f);
        await f.TickWithPollAsync();
        Assert.Empty(f.Store.OpenRuns());

        f.Tracker.SetReady("10", f.Time.Now);
        await f.TickWithPollAsync();
        Assert.Equal("13", Assert.Single(f.Store.OpenRuns()).WorkItemId);
        Assert.Contains("- 12: Step 12 (merged before)", LastOn(f, "10"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_authorised_people_release_a_spec()
    {
        using var f = new Factory();
        f.AddSpec("12");
        f.Tracker.SetReady("10", f.Time.Now, by: "mallory");
        await f.TickAsync();

        Assert.Empty(f.Runner.Starts);
        Assert.Equal(("10", FactoryState.NeedsInfo), (f.SingleRun().WorkItemId, f.SingleRun().State));
        Assert.Equal(["needs-info"], f.Tracker.TagsOf("10"));
        Assert.Contains("mallory", LastOn(f, "10"), StringComparison.Ordinal);

        f.Tracker.SetReady("10", f.Time.Now);
        await f.TickWithPollAsync();
        Assert.Equal("12", Assert.Single(f.Store.OpenRuns()).WorkItemId);
    }

    [Fact]
    public async Task A_ticket_that_a_stranger_changed_after_the_release_does_not_start()
    {
        using var f = new Factory();
        f.AddSpec("12", "13");
        f.Tracker.Changes.Add(("12", new TextChange("mallory", f.Time.Now.AddMinutes(1), AuthorHasAccess: false)));
        f.Tracker.Changes.Add(("13", new TextChange("mallory", f.Time.Now.AddMinutes(-1), AuthorHasAccess: false)));
        f.Tracker.Changes.Add(("13", new TextChange("alice", f.Time.Now.AddMinutes(1))));
        await f.TickAsync();

        Assert.Equal(FactoryState.NeedsInfo, f.Store.OpenRunFor("demo", "12")!.State);
        Assert.Contains("changed by mallory", LastOn(f, "12"), StringComparison.Ordinal);
        Assert.Equal(FactoryState.Running, f.Store.OpenRunFor("demo", "13")!.State);

        // A person read it and says so on the ticket.
        await FinishAsync(f);
        f.Tracker.SetReady("12", f.Time.Now.AddMinutes(1));
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.Running, f.Store.OpenRunFor("demo", "12")!.State);
    }

    [Theory]
    [InlineData(true, "alice")]
    [InlineData(false)]
    public async Task A_ticket_released_by_itself_is_checked_for_later_changes_too(bool hasAccess, params string[] authorized)
    {
        using var f = new Factory(project: p => p.AuthorizedUsers = [.. authorized]);
        f.AddTicket("12", inSpec: false);
        f.Tracker.Changes.Add(("12", new TextChange("mallory", f.Time.Now, hasAccess)));
        await f.TickAsync();
        Assert.Equal(FactoryState.NeedsInfo, f.SingleRun().State);
    }

    [Fact]
    public async Task Without_a_list_people_with_access_may_change_the_text()
    {
        using var f = new Factory(project: p => p.AuthorizedUsers = []);
        f.AddTicket("12", readySetBy: "bob");
        f.Tracker.Changes.Add(("12", new TextChange("carol", f.Time.Now.AddMinutes(1))));
        await f.TickAsync();
        Assert.Equal(FactoryState.Running, f.SingleRun().State);
    }

    [Fact]
    public async Task A_changed_spec_ends_the_release_once_and_keeps_the_running_ticket()
    {
        using var f = new Factory();
        f.AddSpec("12", "13", "14");
        await f.TickAsync();
        f.Tracker.Changes.Add(("10", new TextChange("mallory", f.Time.Now.AddMinutes(1))));
        await FinishAsync(f);

        Assert.Equal(FactoryState.Done, f.Store.LastRunFor("demo", "12")!.State);
        Assert.Equal(("10", FactoryState.NeedsInfo), (Assert.Single(f.Store.OpenRuns()).WorkItemId, f.Store.OpenRuns()[0].State));
        Assert.Equal(["needs-info"], f.Tracker.TagsOf("10"));
        await f.TickWithPollAsync();
        Assert.Single(f.Store.OpenRuns());

        f.Tracker.SetReady("10", f.Time.Now.AddMinutes(5));
        await f.TickWithPollAsync();
        Assert.Equal("13", Assert.Single(f.Store.OpenRuns()).WorkItemId);
    }

    [Fact]
    public async Task The_spec_asks_for_a_person_only_when_nothing_else_can_go_on()
    {
        using var f = new Factory();
        f.AddSpec("12", "13");
        f.Tracker.Items["12"] = f.Tracker.Items["12"] with { Description = "No criteria." };
        await f.TickAsync();
        Assert.Equal(FactoryState.NeedsInfo, f.Store.OpenRunFor("demo", "12")!.State);
        Assert.Equal(["agent-running"], f.Tracker.TagsOf("10"));

        f.Runner.FinishImplementation(status: "blocked", blockedReason: "Which greeting?");
        await f.TickWithPollAsync();
        Assert.Equal(["needs-human"], f.Tracker.TagsOf("10"));
        Assert.Contains("- 12: Step 12\n- 13: Step 13", LastOn(f, "10"), StringComparison.Ordinal);
        var comments = f.Tracker.Comments.Count(c => c.Id == "10");
        await f.TickWithPollAsync();
        Assert.Equal(comments, f.Tracker.Comments.Count(c => c.Id == "10"));

        f.Tracker.HumanComments.Add(new TrackerComment("c1", "alice", "Say hello.", f.Time.Now.AddSeconds(1), false));
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.Running, f.Store.OpenRunFor("demo", "13")!.State);
        Assert.Equal(["agent-running"], f.Tracker.TagsOf("10"));
    }

    [Fact]
    public async Task Closing_the_spec_stops_the_tickets_that_have_not_started()
    {
        using var f = new Factory();
        f.AddSpec("12", "13");
        await f.TickAsync();
        f.Tracker.Items["10"] = f.Tracker.Items["10"] with { IsDone = true };
        await FinishAsync(f);

        Assert.Equal("12", f.SingleRun().WorkItemId);
        Assert.Empty(f.Tracker.TagsOf("10"));
        Assert.Contains("13: Step 13 (not started, the spec was closed)", LastOn(f, "10"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Closed_and_unlinked_tickets_are_left_out()
    {
        using var f = new Factory();
        f.AddSpec("12", "13", "14");
        await f.TickAsync();
        f.Tracker.Items["13"] = f.Tracker.Items["13"] with { IsDone = true };
        f.Tracker.Children["10"].RemoveAll(c => c.Id == "14");
        await FinishAsync(f);

        Assert.Equal("12", f.SingleRun().WorkItemId);
        Assert.Contains("13: Step 13 (closed without a run)", LastOn(f, "10"), StringComparison.Ordinal);
        Assert.Contains("14: Step 14 (not started, it does not belong to this spec any more)", LastOn(f, "10"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_spec_without_tickets_is_a_ticket_itself()
    {
        using var f = new Factory();
        f.AddTicket("12", inSpec: false);
        await f.TickAsync();
        Assert.Equal(FactoryState.Running, f.SingleRun().State);

        f.AddTicket("20", acceptanceCriteria: false, inSpec: false);
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.NeedsInfo, f.Store.OpenRunFor("demo", "20")!.State);
    }

    [Fact]
    public async Task A_ticket_with_tickets_of_its_own_is_not_released_by_the_spec_above()
    {
        using var f = new Factory();
        f.AddSpec("12");
        f.Tracker.Children["12"] = [new ChildItem("30", "Deeper", IsDone: false)];
        await f.TickAsync();
        Assert.Empty(f.Runner.Starts);
        Assert.Contains("has sub-items itself", LastOn(f, "12"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_outage_of_the_tracker_does_not_lose_or_double_a_release()
    {
        using var f = new Factory();
        f.AddSpec("12", "13");
        f.Tracker.Down = true;
        await f.TickAsync();
        Assert.Contains("ready-for-agent", f.Tracker.TagsOf("10"));
        await f.TickWithPollAsync();

        f.Tracker.Down = false;
        await f.TickWithPollAsync();
        Assert.Equal(["agent-running"], f.Tracker.TagsOf("10"));
        Assert.Single(f.Tracker.Comments, c => c.Id == "10");
        Assert.Equal("12", f.SingleRun().WorkItemId);
    }

    [Fact]
    public async Task Shadow_mode_only_reports_a_released_spec()
    {
        using var f = new Factory(c => c.Factory.ShadowMode = true);
        f.AddSpec("12", "13");
        await f.TickAsync();
        Assert.Empty(f.Store.Recent());
        Assert.Empty(f.Store.OpenReleases("demo"));
        Assert.Empty(f.Tracker.Comments);
        Assert.Contains("ready-for-agent", f.Tracker.TagsOf("10"));
    }

    [Fact]
    public async Task The_agent_gets_the_text_that_was_checked()
    {
        using var f = new Factory();
        f.AddTicket("12");
        await f.TickAsync();
        var run = f.SingleRun();
        run.State = FactoryState.Claimed;
        run.ThreadId = null;
        f.Store.Save(run);
        f.Tracker.Items["12"] = f.Tracker.Items["12"] with { Description = "Something else entirely." };

        await f.TickAsync();
        Assert.Equal(2, f.Runner.Starts.Count);
        Assert.DoesNotContain("Something else", f.Runner.Starts[^1].Request.Prompt, StringComparison.Ordinal);
    }
}
