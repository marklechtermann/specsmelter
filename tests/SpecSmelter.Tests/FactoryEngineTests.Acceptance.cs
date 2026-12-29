using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Tests;

// A person has the last word: they accept the findings of a change that the reviews refused in every round.
public sealed partial class FactoryEngineTests
{
    private const string Accept = "accept-findings";

    /// <summary>A factory whose ticket was refused in all three rounds and waits for a person.</summary>
    private static async Task<Factory> RefusedAsync(Factory? factory = null)
    {
        var f = factory ?? new Factory();
        f.AddTicket("12");
        await f.TickAsync();
        f.Runner.FinishImplementation();
        await f.TickAsync();
        await RefuseThreeTimesAsync(f);
        return f;
    }

    private static async Task RefuseThreeTimesAsync(Factory f)
    {
        for (var round = 1; round <= 3; round++)
        {
            f.Runner.FinishReview("changes", ("blocker", "The greeting is not friendly."), ("minor", "A typo."));
            await f.TickAsync();
            if (round < 3)
            {
                f.Runner.FinishImplementation();
                await f.TickAsync();
            }
        }

        Assert.Equal(FactoryState.NeedsHuman, f.SingleRun().State);
    }

    /// <summary>A person sets the signal now, or at another time.</summary>
    private static void AcceptFindings(Factory f, string? by = "alice", TimeSpan ago = default)
    {
        var item = f.Tracker.Items["12"];
        f.Tracker.Items["12"] = item with { Tags = [.. item.Tags.Where(t => t != Accept), Accept] };
        f.Tracker.Setters[$"12:{Accept}"] = by;
        f.Tracker.SetAt[$"12:{Accept}"] = f.Time.Now - ago;
    }

    [Fact]
    public async Task A_person_accepts_the_findings_and_the_pull_request_is_published()
    {
        using var f = await RefusedAsync();
        var asked = f.Tracker.Comments[^1].Text;
        Assert.Contains("The greeting is not friendly.", asked, StringComparison.Ordinal);
        Assert.DoesNotContain("A typo.", asked, StringComparison.Ordinal);
        Assert.Contains("set `accept-findings` on this ticket", asked, StringComparison.Ordinal);
        Assert.Contains("mark the pull request as ready and merge it", asked, StringComparison.Ordinal);
        Assert.Contains("set `ready-for-agent` again", asked, StringComparison.Ordinal);
        Assert.Contains(Accept, f.SingleRun().Question, StringComparison.Ordinal);

        await f.TickWithPollAsync();
        Assert.False(f.Host.Published);

        var messages = f.Runner.Sent.Count;
        var agents = f.Runner.Starts.Count;
        AcceptFindings(f);
        await f.TickWithPollAsync();

        var run = f.SingleRun();
        Assert.Equal(FactoryState.Published, run.State);
        Assert.True(f.Host.Published);
        Assert.Null(run.Question);
        Assert.Equal("alice", run.Refusal!.AcceptedBy);
        Assert.Equal((messages, agents), (f.Runner.Sent.Count, f.Runner.Starts.Count));
        Assert.Contains("alice accepted the findings of the review", f.Tracker.Comments[^1].Text, StringComparison.Ordinal);
        var note = Assert.Single(f.Host.PullRequestComments, c => c.Contains("accepted findings", StringComparison.Ordinal));
        Assert.Contains("The reviews did not approve commit `c1`", note, StringComparison.Ordinal);
        Assert.Contains("The greeting is not friendly.", note, StringComparison.Ordinal);

        // Whoever reads only the ticket sees what was accepted, and where it is written.
        Assert.Contains("The greeting is not friendly.", f.Tracker.Comments[^1].Text, StringComparison.Ordinal);
        Assert.Contains($"[on record in the pull request](https://example.test/o/r/pull/7#comment-{f.Host.PullRequestComments.IndexOf(note) + 1})", f.Tracker.Comments[^1].Text, StringComparison.Ordinal);

        // The signal belongs to people, so it stays.
        Assert.Equal(["pr-published"], f.Tracker.TagsOf("12").Where(t => t is "pr-published" or "needs-human"));
        Assert.Contains(Accept, f.Tracker.TagsOf("12"));
    }

    [Fact]
    public async Task An_accepted_change_is_merged_when_it_is_released_and_the_other_rules_pass()
    {
        using var f = AutoMerging();
        f.Runner.NeedsPerson = "It changes the public API.";
        await RefusedAsync(f);
        Release(f);
        await f.TickWithPollAsync();
        Assert.Empty(f.Host.Merges);

        AcceptFindings(f);
        await f.TickWithPollAsync();
        await f.TickWithPollAsync();

        // Two fix rounds are more than the default limit, but the person knew them, and is the one the reviewer asked for.
        Assert.Equal(2, f.SingleRun().FixRounds);
        Assert.Equal([("c1", "squash")], f.Host.Merges);
        Assert.Equal(FactoryState.Done, f.SingleRun().State);
        var done = f.Tracker.Comments[^1].Text;
        Assert.Contains("alice accepted the findings of the review", done, StringComparison.Ordinal);
        Assert.DoesNotContain("independent review", done, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("nothing", "")]
    [InlineData("hold", "The hold signal is set")]
    [InlineData("large", "changed lines are more than the limit")]
    [InlineData("conflict", "")]
    public async Task Accepting_findings_does_not_replace_another_rule(string rule, string reason)
    {
        using var f = AutoMerging();
        await RefusedAsync(f);
        AcceptFindings(f);
        if (rule != "nothing")
        {
            Release(f);
        }

        switch (rule)
        {
            case "hold":
                f.Tracker.Items["12"] = f.Tracker.Items["12"] with { Tags = [.. f.Tracker.Items["12"].Tags, "do-not-merge"] };
                break;
            case "large":
                f.Git.Diff = [new("src/Hello.cs", 900, 0)];
                break;
            case "conflict":
                f.Host.Details = f.Host.Details with { HasConflicts = true };
                break;
            default:
                break;
        }

        await f.TickWithPollAsync();
        await f.TickWithPollAsync();

        Assert.True(f.Host.Published);
        Assert.Empty(f.Host.Merges);
        Assert.True(reason.Length == 0 || f.Host.PullRequestComments.Any(c => c.Contains(reason, StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("mallory", 0, "who is not in authorizedUsers")]
    [InlineData(null, 0, "Cannot tell who set `accept-findings`")]
    [InlineData("alice", 60, "was set before the reviews refused this change")]
    public async Task A_signal_that_does_not_count_changes_nothing_and_is_explained_once(string? by, int minutesAgo, string reason)
    {
        using var f = await RefusedAsync();
        AcceptFindings(f, by, TimeSpan.FromMinutes(minutesAgo));
        await f.TickWithPollAsync();
        await f.TickWithPollAsync();

        Assert.Equal(FactoryState.NeedsHuman, f.SingleRun().State);
        Assert.False(f.Host.Published);
        Assert.Single(f.Tracker.Comments, c => c.Text.Contains(reason, StringComparison.Ordinal));
        Assert.Contains(reason, f.SingleRun().Question, StringComparison.Ordinal);

        var item = f.Tracker.Items["12"];
        f.Tracker.Items["12"] = item with { Tags = [.. item.Tags.Where(t => t != Accept)] };
        await f.TickWithPollAsync();
        Assert.Contains("still has blocking findings after 3 round(s)", f.SingleRun().Question, StringComparison.Ordinal);

        AcceptFindings(f);
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.Published, f.SingleRun().State);
    }

    [Theory]
    [InlineData("bob", FactoryState.Published)]
    [InlineData(null, FactoryState.NeedsHuman)]
    public async Task Without_a_list_of_people_everybody_who_can_set_the_signal_accepts(string? by, FactoryState state)
    {
        using var f = await RefusedAsync(new Factory(project: p => p.AuthorizedUsers = []));
        AcceptFindings(f, by);
        await f.TickWithPollAsync();

        Assert.Equal(state, f.SingleRun().State);
    }

    [Fact]
    public async Task Accepted_is_only_the_commit_that_the_reviews_saw()
    {
        using var f = await RefusedAsync();
        f.Host.Details = f.Host.Details with { HeadCommit = "c9" };
        AcceptFindings(f);
        await f.TickWithPollAsync();
        await f.TickWithPollAsync();

        Assert.Equal(FactoryState.NeedsHuman, f.SingleRun().State);
        Assert.False(f.Host.Published);
        Assert.Single(f.Tracker.Comments, c => c.Text.Contains("The newest commit of the pull request is `c9`, but the reviews looked at `c1`", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Red_CI_is_not_accepted_with_the_findings()
    {
        using var f = new Factory(c => c.Factory.ChecksWaitMinutes = 30);
        f.Host.Details = f.Host.Details with { Checks = [Check("ci", CheckState.Failed)] };
        await RefusedAsync(f);
        AcceptFindings(f);
        await f.TickWithPollAsync();
        await f.TickWithPollAsync();

        Assert.False(f.Host.Published);
        Assert.Single(f.Tracker.Comments, c => c.Text.Contains("CI is red (ci)", StringComparison.Ordinal));

        // Hours later somebody starts CI again. While it runs there is nothing to say.
        var comments = f.Tracker.Comments.Count;
        f.Time.Advance(TimeSpan.FromHours(3));
        f.Host.Details = f.Host.Details with { Checks = [Check("ci", CheckState.Pending)] };
        await f.TickWithPollAsync();
        await f.TickWithPollAsync();
        Assert.Equal((FactoryState.NeedsHuman, comments), (f.SingleRun().State, f.Tracker.Comments.Count));

        f.Host.Details = f.Host.Details with { Checks = [Check("ci", CheckState.Passed)] };
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.Published, f.SingleRun().State);
        Assert.Contains("CI is green.", f.Tracker.Comments[^1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_CI_that_never_ends_does_not_hold_an_acceptance_forever()
    {
        using var f = new Factory(c => c.Factory.ChecksWaitMinutes = 30);
        f.Host.Details = f.Host.Details with { Checks = [Check("ci", CheckState.Pending)] };
        await RefusedAsync(f);
        AcceptFindings(f);
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.NeedsHuman, f.SingleRun().State);

        f.Time.Advance(TimeSpan.FromMinutes(31));
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.Published, f.SingleRun().State);
        Assert.Contains("CI gave no result", f.Tracker.Comments[^1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_closed_pull_request_is_not_published()
    {
        using var f = await RefusedAsync();
        f.Host.Status = PullRequestStatus.Closed;
        AcceptFindings(f);
        await f.TickWithPollAsync();

        Assert.Equal(FactoryState.NeedsHuman, f.SingleRun().State);
        Assert.Contains("The pull request is closed", f.Tracker.Comments[^1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_acceptance_that_the_host_interrupts_goes_on_at_the_next_poll()
    {
        using var f = await RefusedAsync();
        AcceptFindings(f);
        f.Host.PublishFails = true;
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.NeedsHuman, f.SingleRun().State);

        f.Host.PublishFails = false;
        await f.TickWithPollAsync();
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.Published, f.SingleRun().State);
        Assert.Single(f.Host.PullRequestComments, c => c.Contains("accepted findings", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_old_acceptance_does_not_cover_a_later_refusal()
    {
        using var f = await RefusedAsync();
        AcceptFindings(f);
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.Published, f.SingleRun().State);

        // Red CI sends the pull request back to the agent. The new change is refused again.
        f.Host.Details = f.Host.Details with { Checks = [Check("ci", CheckState.Failed)] };
        await f.TickWithPollAsync();
        Assert.Equal(FactoryState.Running, f.SingleRun().State);
        f.Git.Commit("c2");
        f.Git.ChangeId = "change-2";
        f.Host.Details = f.Host.Details with { Checks = [Check("ci", CheckState.Passed)] };
        f.Runner.FinishImplementation();
        await f.TickAsync();
        await RefuseThreeTimesAsync(f);
        await f.TickWithPollAsync();

        var run = f.SingleRun();
        Assert.Equal(FactoryState.NeedsHuman, run.State);
        Assert.Equal(("c2", null), (run.Refusal!.Commit, run.Refusal.AcceptedBy));
        Assert.Contains("was set before the reviews refused this change", f.Tracker.Comments[^1].Text, StringComparison.Ordinal);
    }
}
