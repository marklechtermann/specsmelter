using System.Net;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Engine;
using SpecSmelter.Core.Setup;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Tests;

public sealed class DemoTests
{
    private static readonly GitHubTrackerOptions Repository = new() { Owner = "o", Repo = "r" };

    private static GitHubIssues Issues(StubHttp http) => new(Repository, new HttpClient(http), new FakeCredentials());

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Creates_independent_tickets_and_releases_them_when_all_exist(bool autoMerge)
    {
        var http = new StubHttp()
            .On("POST", "/labels", "[]")
            .On("POST", "/issues", """{"number":7,"html_url":"https://github.com/o/r/issues/7"}""", HttpStatusCode.Created);
        var told = new List<string>();
        var tickets = Demo.Plan(2, 1, []);

        await Demo.CreateAsync(Issues(http), tickets, new SignalOptions(), autoMerge, (ticket, issue) => told.Add($"{issue.Number} {ticket.Title}"), Factory.Ct);

        Assert.Equal(tickets.Select(t => "7 " + t.Title), told);
        string[] ticket = autoMerge ? ["issue", """{"labels":["auto-merge"]}"""] : ["issue"];
        const string Ready = """{"labels":["ready-for-agent"]}""";
        Assert.Equal([.. ticket, .. ticket, .. ticket, Ready, Ready, Ready],
            http.Requests.Select(r => r.Url.EndsWith("/issues", StringComparison.Ordinal) ? "issue" : r.Body));
    }

    [Fact]
    public async Task A_failure_releases_nothing()
    {
        var http = new StubHttp()
            .On("POST", "/labels", "{}", HttpStatusCode.Forbidden)
            .On("POST", "/issues", """{"number":7}""", HttpStatusCode.Created);

        await Assert.ThrowsAsync<TrackerException>(() => Demo.CreateAsync(Issues(http), Demo.Plan(3, 0, []), new SignalOptions(), true, (_, _) => { }, Factory.Ct));
        Assert.DoesNotContain(http.Requests, r => r.Body.Contains("ready-for-agent", StringComparison.Ordinal));
    }

    [Fact]
    public void A_demo_has_as_many_tickets_as_asked_for()
    {
        Assert.Equal(["test1.txt", "test2.txt", "test3.txt"], Files(Demo.Plan(Demo.DefaultCount, 0, [])));
        Assert.Equal(12, Demo.Plan(12, 0, []).Count);
        var mixed = Demo.Plan(1, 2, []);
        Assert.Equal(["test1.txt", "refused1.txt", "refused2.txt"], Files(mixed));
        Assert.Equal([false, true, true], mixed.Select(t => t.Refused));
        Assert.Equal(["refused1.txt"], Files(Demo.Plan(0, 1, [])));
    }

    [Fact]
    public void Demos_side_by_side_never_write_into_the_same_file()
    {
        var first = Demo.Plan(3, 1, ["About the demo"]);
        var second = Demo.Plan(3, 1, first.Select(t => t.Title));
        Assert.Equal(["test4.txt", "test5.txt", "test6.txt", "refused2.txt"], Files(second));

        // The first demo is over except for one ticket: its other files are free again.
        Assert.Equal(["test1.txt", "test3.txt", "test7.txt", "refused1.txt"], Files(Demo.Plan(3, 1, second.Concat([first[1]]).Select(t => t.Title))));
    }

    private static IEnumerable<string> Files(IEnumerable<DemoTicket> tickets) => tickets.Select(t => t.File);

    [Fact]
    public async Task Reads_the_titles_of_all_open_issues_page_by_page()
    {
        var full = "[" + string.Join(',', Enumerable.Range(1, 100).Select(n => $$"""{"number":{{n}},"title":"Issue {{n}}"}""")) + "]";
        var http = new StubHttp()
            .On("GET", "&page=1", full)
            .On("GET", "&page=2", """[{"number":4,"title":"Demo: write the time into test1.txt"},{"number":5,"title":"A pull request","pull_request":{}}]""");

        var titles = await Issues(http).OpenTitlesAsync(Factory.Ct);

        Assert.Equal(101, titles.Count);
        Assert.Equal("Demo: write the time into test1.txt", titles[^1]);
        Assert.Equal(2, http.Requests.Count);
        Assert.All(http.Requests, r => Assert.Contains("state=open", r.Url, StringComparison.Ordinal));
    }

    [Fact]
    public void The_tickets_pass_the_intake_check_and_change_only_ordinary_files()
    {
        var project = new ProjectOptions { Name = "demo", Repository = new RepositoryOptions { LocalPath = "/src/demo", Name = "o/r" } };
        var tickets = Demo.Plan(3, 3, []);
        foreach (var ticket in tickets)
        {
            var item = new WorkItem { Id = "8", Title = ticket.Title, Url = "", Tags = ["ready-for-agent"], Description = ticket.Text };
            Assert.Empty(IntakeCheck.Evaluate(item, project, new SignalOptions()).Problems);
            Assert.Contains($"> {ticket.File}", ticket.Text, StringComparison.Ordinal);
        }

        Assert.Empty(DiffScope.Violations(Files(tickets), project.ProtectedPaths.Concat(project.AutoMerge.SensitivePaths)));
    }

    [Fact]
    public void The_review_that_refuses_runs_for_the_failing_tickets_only()
    {
        var tickets = Demo.Plan(3, 3, []);
        Assert.Equal(["refused1.txt", "refused2.txt", "refused3.txt"], DiffScope.Violations(Files(tickets), [Demo.RefusedFiles]));
        Assert.Contains(Demo.Reviewer, tickets[^1].Text, StringComparison.Ordinal);
        Assert.DoesNotContain(Demo.Reviewer, tickets[0].Text, StringComparison.Ordinal);

        var file = AgentFile.Parse(Demo.ReviewerFile, Demo.Reviewer);
        Assert.Null(file.Harness);
        Assert.Contains("in every round", file.Instructions, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("gates: []\n", "gates: []\n\nreviews:\n  - agent: demo-refuse\n    paths: ['refused*.txt']\n")]
    [InlineData("reviews: []  # none yet\nnotify: [a]\n", "reviews:  # none yet\n  - agent: demo-refuse\n    paths: ['refused*.txt']\nnotify: [a]\n")]
    [InlineData("reviews:\nnotify: [a]\n", "reviews:\n  - agent: demo-refuse\n    paths: ['refused*.txt']\nnotify: [a]\n")]
    [InlineData("reviews:\n- agent: scope   # every change\n- agent: docs\n  paths: ['*.md']\n", "reviews:\n- agent: demo-refuse\n  paths: ['refused*.txt']\n- agent: scope   # every change\n- agent: docs\n  paths: ['*.md']\n")]
    [InlineData("reviews: [{ agent: scope }]\n", null)]
    public void Adds_the_review_and_keeps_the_rest(string before, string? after) =>
        Assert.Equal(after, SetupFiles.AddReview(before, Demo.Reviewer, Demo.RefusedFiles));

    [Fact]
    public void Adds_the_review_to_the_file_that_init_writes()
    {
        var before = SetupFiles.FactoryYaml([], null, azure: false);
        var after = SetupFiles.AddReview(SetupFiles.SwitchAutoMergeOn(before)!, Demo.Reviewer, Demo.RefusedFiles);
        Assert.NotNull(after);
        Assert.False(SetupFiles.HasReview(ProjectFile.ParseMapping(before, ProjectFile.FileName), Demo.Reviewer));
        Assert.True(SetupFiles.HasReview(ProjectFile.ParseMapping(after, ProjectFile.FileName), Demo.Reviewer));
    }

    [Fact]
    public void The_workflow_checks_pull_requests_and_the_base_branch()
    {
        var workflow = ProjectFile.ParseMapping(Demo.Workflow("it's/main"), Demo.WorkflowPath);
        Assert.NotNull(ProjectFile.Find(workflow, ["on", "pull_request"]));
        var branches = Assert.IsType<YamlDotNet.RepresentationModel.YamlSequenceNode>(ProjectFile.Find(workflow, ["on", "push", "branches"]));
        Assert.Equal("it's/main", branches.Children[0].ToString());
        Assert.NotNull(ProjectFile.Find(workflow, ["jobs", "demo", "steps"]));
    }

    [Theory]
    [InlineData("autoMerge:\n  mode: off  # people merge\n  maxChangedLines: 50\nnotify: [a]\n", "autoMerge:\n  mode: on  # people merge\n  maxChangedLines: 50\nnotify: [a]\n")]
    [InlineData("autoMerge:\n    # small ones\n    maxChangedLines: 50\n", "autoMerge:\n    mode: on\n    # small ones\n    maxChangedLines: 50\n")]
    [InlineData("autoMerge:\n  mode: 'shadow'\n", "autoMerge:\n  mode: on\n")]
    [InlineData("gates: []\n", "gates: []\n\nautoMerge:\n  mode: on\n")]
    [InlineData("autoMerge: { mode: off }\n", null)]
    [InlineData("autoMerge:\n", null)]
    public void Switches_automatic_merging_on_and_keeps_the_rest(string before, string? after) =>
        Assert.Equal(after, SetupFiles.SwitchAutoMergeOn(before));

    [Fact]
    public void Switches_automatic_merging_on_in_the_file_that_init_writes()
    {
        var before = SetupFiles.FactoryYaml([], null, azure: false);
        Assert.Equal(before.Replace("  mode: off", "  mode: on", StringComparison.Ordinal), SetupFiles.SwitchAutoMergeOn(before));
    }
}
