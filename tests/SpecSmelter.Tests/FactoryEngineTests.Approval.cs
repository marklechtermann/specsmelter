using SpecSmelter.Core.Domain;

namespace SpecSmelter.Tests;

/// <summary>The second switch: a person has to approve the spec, if the project asks for it.</summary>
public sealed partial class FactoryEngineTests
{
    private static Factory WithApproval() => new(project: p => p.RequireSpecApproval = true);

    /// <summary>Alice approves the spec 10, for the engine and for the tickets that carry a copy of its tags.</summary>
    private static void Approve(Factory f, DateTimeOffset at, string by = "alice")
    {
        f.Tracker.Setters["10:spec-approved"] = by;
        f.Tracker.SetAt["10:spec-approved"] = at;
        SetSpecTags(f, t => [.. t.Where(x => x != "spec-approved"), "spec-approved"]);
    }

    private static void SetSpecTags(Factory f, Func<IReadOnlyList<string>, IReadOnlyList<string>> change)
    {
        foreach (var item in f.Tracker.Items.Values.ToList())
        {
            f.Tracker.Items[item.Id] = item.Id == "10" ? item with { Tags = change(item.Tags) }
                : item.Parent is { Id: "10" } parent ? item with { Parent = parent with { Tags = change(parent.Tags) } }
                : item;
        }
    }

    [Fact]
    public async Task Without_the_second_switch_the_ready_signal_is_enough()
    {
        using var f = new Factory();
        f.AddSpec("12");
        await f.TickAsync();
        Assert.Equal(FactoryState.Running, f.SingleRun().State);
    }

    [Fact]
    public async Task A_released_spec_waits_for_its_approval_and_then_starts_by_itself()
    {
        using var f = WithApproval();
        f.AddSpec("12", "13");
        await f.TickAsync();
        await f.TickWithPollAsync();

        Assert.Empty(f.Store.Recent());
        Assert.Empty(f.Store.OpenReleases("demo"));
        Assert.Equal(["ready-for-agent"], f.Tracker.TagsOf("10"));
        Assert.Contains(f.Context.Health.Waiting, w => w.StartsWith("10:", StringComparison.Ordinal) && w.Contains("spec-approved", StringComparison.Ordinal));
        var comment = Assert.Single(f.Tracker.Comments);
        Assert.Equal("10", comment.Id);
        Assert.Contains("One of alice has to read the spec and set `spec-approved`", comment.Text, StringComparison.Ordinal);

        Approve(f, f.Time.Now);
        await f.TickWithPollAsync();
        Assert.Equal("12", f.SingleRun().WorkItemId);
        Assert.Equal(["spec-approved", "agent-running"], f.Tracker.TagsOf("10"));

        await FinishAsync(f);
        Assert.Equal("13", Assert.Single(f.Store.OpenRuns()).WorkItemId);
    }

    [Fact]
    public async Task The_approval_may_come_before_the_ready_signal()
    {
        using var f = WithApproval();
        f.AddSpec("12");
        Approve(f, f.Time.Now.AddDays(-1));
        await f.TickAsync();
        Assert.Equal(FactoryState.Running, f.SingleRun().State);
        Assert.DoesNotContain(f.Tracker.Comments, c => c.Text.Contains("waits for its approval", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Approval_by_somebody_else_does_not_count()
    {
        using var f = WithApproval();
        f.AddSpec("12");
        Approve(f, f.Time.Now, by: "mallory");
        await f.TickAsync();
        Assert.Empty(f.Store.Recent());
        Assert.Contains("mallory", Assert.Single(f.Tracker.Comments).Text, StringComparison.Ordinal);

        Approve(f, f.Time.Now);
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.Running, f.SingleRun().State);
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(1, false)]
    public async Task The_approval_is_for_the_text_the_person_saw(int minutesAfterApproval, bool starts)
    {
        using var f = WithApproval();
        f.AddSpec("12");
        var approved = f.Time.Now.AddMinutes(10);
        Approve(f, approved);
        f.Tracker.Changes.Add(("10", new TextChange("mallory", approved.AddMinutes(minutesAfterApproval))));
        await f.TickAsync();

        Assert.Equal(starts ? 1 : 0, f.Runner.Starts.Count);
        if (!starts)
        {
            Assert.Contains("after `spec-approved` was set", LastOn(f, "10"), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Taking_the_approval_back_stops_the_next_ticket()
    {
        using var f = WithApproval();
        f.AddSpec("12", "13");
        Approve(f, f.Time.Now);
        await f.TickAsync();
        SetSpecTags(f, t => [.. t.Where(x => x != "spec-approved")]);
        await FinishAsync(f);
        Assert.Empty(f.Store.OpenRuns());
        Assert.Contains("waits for its approval", LastOn(f, "10"), StringComparison.Ordinal);

        Approve(f, f.Time.Now);
        await f.TickWithPollAsync();
        Assert.Equal("13", Assert.Single(f.Store.OpenRuns()).WorkItemId);
    }

    [Fact]
    public async Task A_ticket_released_by_itself_waits_for_the_approval_of_its_spec()
    {
        using var f = WithApproval();
        f.AddTicket("12");
        await f.TickAsync();
        Assert.Empty(f.Store.Recent());
        Assert.Contains("ready-for-agent", f.Tracker.TagsOf("12"));
        Assert.Equal("10", Assert.Single(f.Tracker.Comments).Id);

        Approve(f, f.Time.Now);
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.Running, f.SingleRun().State);
    }

    [Fact]
    public async Task A_ticket_without_a_spec_carries_the_approval_itself()
    {
        using var f = WithApproval();
        var item = f.AddTicket("12", inSpec: false);
        await f.TickAsync();
        Assert.Empty(f.Store.Recent());
        Assert.Equal("12", Assert.Single(f.Tracker.Comments).Id);

        f.Tracker.Items["12"] = item with { Tags = [.. item.Tags, "spec-approved"] };
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.Running, f.SingleRun().State);
    }

    [Fact]
    public async Task The_request_for_an_approval_is_sent_again_after_an_outage()
    {
        using var f = WithApproval();
        f.AddSpec("12");
        f.Tracker.Down = true;
        await f.TickAsync();
        Assert.Empty(f.Tracker.Comments);

        f.Tracker.Down = false;
        await f.TickWithPollAsync();
        Assert.Single(f.Tracker.Comments);
    }

    [Fact]
    public async Task Shadow_mode_does_not_ask_for_an_approval()
    {
        using var f = new Factory(c => c.Factory.ShadowMode = true, p => p.RequireSpecApproval = true);
        f.AddSpec("12");
        await f.TickAsync();
        Assert.Empty(f.Tracker.Comments);
    }
}
