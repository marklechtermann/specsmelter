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

        await Demo.CreateAsync(Issues(http), new SignalOptions(), autoMerge, (title, issue) => told.Add($"{issue.Number} {title}"), Factory.Ct);

        Assert.Equal(Demo.Files.Select(f => "7 " + Demo.TicketTitle(f)), told);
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

        await Assert.ThrowsAsync<TrackerException>(() => Demo.CreateAsync(Issues(http), new SignalOptions(), true, (_, _) => { }, Factory.Ct));
        Assert.DoesNotContain(http.Requests, r => r.Body.Contains("ready-for-agent", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Finds_open_tickets_of_the_last_demo_by_their_titles()
    {
        var http = new StubHttp().On("GET", "/issues?state=open", """
            [{"number":4,"title":"Demo: write the time into test1.txt"},{"number":5,"title":"Demo: write the time into test2.txt","pull_request":{}},{"number":6,"title":"About the demo"}]
            """);
        Assert.Equal(["4"], await Issues(http).FindOpenAsync([.. Demo.Files.Select(Demo.TicketTitle)], Factory.Ct));
    }

    [Fact]
    public void The_tickets_pass_the_intake_check_and_change_only_ordinary_files()
    {
        var project = new ProjectOptions { Name = "demo", Repository = new RepositoryOptions { LocalPath = "/src/demo", Name = "o/r" } };
        foreach (var file in Demo.Files)
        {
            var ticket = new WorkItem { Id = "8", Title = Demo.TicketTitle(file), Url = "", Tags = ["ready-for-agent"], Description = Demo.TicketText(file) };
            Assert.Empty(IntakeCheck.Evaluate(ticket, project, new SignalOptions()).Problems);
        }

        Assert.Empty(DiffScope.Violations(Demo.Files, project.ProtectedPaths.Concat(project.AutoMerge.SensitivePaths)));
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
