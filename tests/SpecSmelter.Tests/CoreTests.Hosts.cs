using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Infrastructure;
using SpecSmelter.Core.Trackers;

namespace SpecSmelter.Tests;

/// <summary>Answers requests from a list of "METHOD path-fragment" rules and records what was sent.</summary>
internal sealed class StubHttp : HttpMessageHandler
{
    private readonly List<(string Method, string Fragment, HttpStatusCode Status, string Body)> _rules = [];

    public List<(string Method, string Url, string Body)> Requests { get; } = [];

    public StubHttp On(string method, string fragment, string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        _rules.Add((method, fragment, status, body));
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        Requests.Add((request.Method.Method, url, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
        var rule = _rules.FirstOrDefault(r => r.Method == request.Method.Method && url.Contains(r.Fragment, StringComparison.Ordinal));
        return new HttpResponseMessage(rule.Method is null ? HttpStatusCode.NotFound : rule.Status)
        {
            Content = new StringContent(rule.Body ?? "{}", Encoding.UTF8, "application/json"),
        };
    }
}

/// <summary>A host that knows its answers by a tag, like GitHub, and counts what it allows.</summary>
internal sealed class TaggingHttp : HttpMessageHandler
{
    public string Tag { get; set; } = "\"v1\"";

    public string Body { get; set; } = """{"name":"first"}""";

    public int Left { get; set; } = 5000;

    public DateTimeOffset Reset { get; set; }

    public List<string?> Asked { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var known = request.Headers.IfNoneMatch.SingleOrDefault()?.ToString();
        Asked.Add(known);
        var response = known == Tag
            ? new HttpResponseMessage(HttpStatusCode.NotModified)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body, Encoding.UTF8, "application/json") };
        response.Headers.TryAddWithoutValidation("ETag", Tag);
        response.Headers.TryAddWithoutValidation("X-RateLimit-Limit", "5000");
        response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", $"{Left}");
        response.Headers.TryAddWithoutValidation("X-RateLimit-Reset", $"{Reset.ToUnixTimeSeconds()}");
        return Task.FromResult(response);
    }
}

public sealed class RestClientTests
{
    private static Task<AccessToken> Token(CancellationToken cancellationToken) => Task.FromResult(new AccessToken("secret", AccessTokenKind.GitHub, "test"));

    private static async Task<string> NameAsync(RestClient client, string url = "https://api.test/a") =>
        (await client.SendAsync(HttpMethod.Get, url, null, Factory.Ct)).Str("name");

    [Theory]
    [InlineData("\"v1\"")]
    [InlineData("W/\"v1\"")]
    public async Task Asks_only_for_changes_when_it_knows_an_answer(string tag)
    {
        var http = new TaggingHttp { Tag = tag };
        var client = new RestClient(new HttpClient(http), Token, asksForChanges: true);
        Assert.Equal(["first", "first"], [await NameAsync(client), await NameAsync(client)]);
        (http.Tag, http.Body) = ("\"v2\"", """{"name":"second"}""");
        Assert.Equal(["second", "second"], [await NameAsync(client), await NameAsync(client)]);
        Assert.Equal([null, tag, tag, "\"v2\""], http.Asked);

        // Another address has its own answer, and a change is never answered from memory.
        await NameAsync(client, "https://api.test/b");
        await client.SendAsync(HttpMethod.Put, "https://api.test/a", new { }, Factory.Ct);
        Assert.Equal([null, null], http.Asked[^2..]);
    }

    [Fact]
    public async Task Does_not_ask_that_way_when_the_host_is_not_known_for_it()
    {
        var http = new TaggingHttp();
        var client = new RestClient(new HttpClient(http), Token);
        await NameAsync(client);
        await NameAsync(client);
        Assert.Equal([null, null], http.Asked);
    }

    [Fact]
    public async Task Knows_when_the_host_allows_only_few_more_requests()
    {
        var now = new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
        var http = new TaggingHttp { Left = 1000, Reset = now.AddMinutes(20) };
        var client = new RestClient(new HttpClient(http), Token);
        Assert.False(client.IsNearLimit(now));
        await NameAsync(client);
        Assert.False(client.IsNearLimit(now));

        http.Left = 999;
        await NameAsync(client);
        Assert.True(client.IsNearLimit(now));
        Assert.False(client.IsNearLimit(now.AddMinutes(21)));
    }
}

/// <summary>A host that accepts requests and never answers.</summary>
internal sealed class SilentHttp : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return new HttpResponseMessage();
    }
}

public sealed class GitHubHostTests
{
    private static readonly PullRequestInfo Pr = new("1", 7, "https://github.com/o/r/pull/7", "b");
    private static readonly GitHubTrackerOptions Options = new() { Owner = "o", Repo = "r" };

    private static GitHubHost Host(StubHttp http) => new("o/r", Options, new HttpClient(http), new FakeCredentials());

    [Fact]
    public async Task Says_where_a_comment_is_so_that_the_ticket_can_link_to_it()
    {
        var http = new StubHttp().On("POST", "/issues/7/comments", """{"id":5,"html_url":"https://github.com/o/r/pull/7#issuecomment-5"}""", HttpStatusCode.Created);
        Assert.Equal("https://github.com/o/r/pull/7#issuecomment-5", await Host(http).CommentOnPullRequestAsync(Pr, "Hello.", Factory.Ct));
    }

    private const string PullRequest = """
        {"data":{"repository":{"pullRequest":{
          "state":"OPEN","isDraft":false,"mergeable":"MERGEABLE","reviewDecision":"REVIEW_REQUIRED","headRefOid":"abc",
          "labels":{"nodes":[{"name":"do-not-merge"}]},
          "latestOpinionatedReviews":{"nodes":[{"state":"CHANGES_REQUESTED","author":{"login":"bob"}},{"state":"APPROVED","author":{"login":"carol"}}]},
          "reviews":{"nodes":[
            {"state":"CHANGES_REQUESTED","body":"","submittedAt":"2026-12-14T10:00:00Z","author":{"login":"bob"},"authorAssociation":"MEMBER"},
            {"state":"COMMENTED","body":"","submittedAt":"2026-12-14T10:00:00Z","author":{"login":"bob"},"authorAssociation":"MEMBER"}]},
          "comments":{"nodes":[
            {"body":"<!-- specsmelter -->\nfrom the factory","createdAt":"2026-12-14T09:00:00Z","author":{"login":"alice"},"authorAssociation":"OWNER"},
            {"body":"hello","createdAt":"2026-12-14T09:30:00Z","author":{"login":"eve"},"authorAssociation":"NONE"}]},
          "reviewThreads":{"totalCount":3,"nodes":[
            {"isResolved":true,"path":"a.cs","line":1,"comments":{"nodes":[{"body":"old","createdAt":"2026-12-14T08:00:00Z","author":{"login":"bob"},"authorAssociation":"MEMBER"}]}},
            {"isResolved":false,"path":"b.cs","line":5,"comments":{"nodes":[{"body":"rename","createdAt":"2026-12-14T11:00:00Z","author":{"login":"bob"},"authorAssociation":"MEMBER"}]}}]}
        }}}}
        """;

    [Fact]
    public async Task Reads_reviews_threads_labels_and_checks()
    {
        var marker = PullRequest.Replace("<!-- specsmelter -->", TrackerText.HiddenMarker, StringComparison.Ordinal);
        var http = new StubHttp()
            .On("POST", "/graphql", marker)
            .On("GET", "/check-runs", """{"total_count":3,"check_runs":[{"id":1,"name":"unit","status":"completed","conclusion":"failure","app":{"slug":"github-actions"}},{"id":2,"name":"lint","status":"in_progress"},{"id":3,"name":"deploy","status":"completed","conclusion":"action_required"}]}""")
            .On("GET", "/commits/abc/status", """{"statuses":[{"id":9,"context":"sonar","state":"success"}]}""");
        var pr = await Host(http).GetPullRequestAsync(Pr, Factory.Ct);

        Assert.Equal((PullRequestStatus.Open, "abc", false, true), (pr.Status, pr.HeadCommit, pr.HasConflicts, pr.ApprovalMissing));
        Assert.True(pr.HasLabel("do-not-merge"));
        Assert.Equal(["bob"], pr.ChangesRequestedBy);
        Assert.Equal(2, pr.OpenThreads);
        Assert.Equal([("eve", FeedbackKind.Comment, false), ("bob", FeedbackKind.ChangeRequest, true), ("bob", FeedbackKind.ReviewComment, true)], pr.Feedback.Select(f => (f.Author, f.Kind, f.AuthorHasAccess)));
        Assert.Equal(("b.cs", 5), (pr.Feedback[^1].File, pr.Feedback[^1].Line));
        Assert.Equal([("unit", CheckState.Failed), ("lint", CheckState.Pending), ("deploy", CheckState.Stopped), ("sonar", CheckState.Passed)], pr.Checks.Select(c => (c.Name, c.State)));
        Assert.Null(pr.ChecksProblem);
    }

    [Fact]
    public async Task Fine_grained_tokens_read_workflow_runs_instead_of_check_runs()
    {
        var http = new StubHttp()
            .On("GET", "/check-runs", """{"message":"Resource not accessible by personal access token"}""", HttpStatusCode.Forbidden)
            .On("GET", "/actions/runs?head_sha=abc", """{"workflow_runs":[{"id":1,"workflow_id":5,"event":"push","run_number":1,"name":"ci","status":"completed","conclusion":"failure"},{"id":2,"workflow_id":5,"event":"push","run_number":2,"name":"ci","status":"completed","conclusion":"success"}]}""")
            .On("GET", "/commits/abc/status", """{"statuses":[]}""");
        var check = Assert.Single(await Host(http).GetCommitChecksAsync("main", "abc", Factory.Ct));
        Assert.Equal(("run:2", CheckState.Passed), (check.Id, check.State));
    }

    private static StubHttp Merged() => new StubHttp()
        .On("GET", "/pulls?state=closed&base=main", """
            [{"number":9,"merged_at":"2026-12-14T11:59:30Z","head":{"sha":"new"},"merge_commit_sha":"mnew"},
             {"number":8,"merged_at":null,"head":{"sha":"closed"},"merge_commit_sha":"x"},
             {"number":7,"merged_at":"2026-12-14T11:00:00Z","head":{"sha":"h7"},"merge_commit_sha":"m7"},
             {"number":6,"merged_at":"2026-12-14T10:00:00Z","head":{"sha":"h6"},"merge_commit_sha":"m6"}]
            """)
        .On("GET", "/rules/branches/main", """[{"type":"deletion"},{"type":"required_status_checks","parameters":{"required_status_checks":[{"context":"unit"},{"context":"license/cla"}]}}]""")
        .On("GET", "/branches/main", """{"protection":{"enabled":true,"required_status_checks":{"checks":[{"context":"unit"},{"context":"build"}]}}}""")
        .On("GET", "/status?per_page", """{"statuses":[]}""");

    [Fact]
    public async Task Reads_which_checks_to_expect_from_branch_rules_and_merged_pull_requests()
    {
        static string Runs(params string[] names) => $$"""{"check_runs":[{{string.Join(',', names.Select((n, i) => $$"""{"id":{{i}},"name":"{{n}}","status":"completed","conclusion":"success"}"""))}}]}""";
        var http = Merged()
            .On("GET", "/commits/h7/check-runs", Runs("unit", "build", "build"))
            .On("GET", "/commits/h6/check-runs", Runs("unit", "docs", "build"))
            .On("GET", "/commits/m7/check-runs", Runs("deploy"))
            .On("GET", "/check-runs", Runs())
            .On("GET", "/actions/runs", """{"workflow_runs":[]}""");
        var expected = await Host(http).GetExpectedChecksAsync("main", new DateTimeOffset(2026, 12, 14, 11, 58, 0, TimeSpan.Zero), Factory.Ct);

        Assert.Equal(["unit", "license/cla", "build"], expected.Required);
        Assert.Equal(["unit", "build", "build", "docs"], expected.PullRequest);
        Assert.Equal(["deploy"], expected.Base);
        Assert.Equal(2, expected.Merged);
    }

    [Fact]
    public async Task Required_checks_are_left_to_github_when_the_token_sees_only_workflows()
    {
        var http = Merged()
            .On("GET", "/check-runs", "{}", HttpStatusCode.Forbidden)
            .On("GET", "/actions/runs", """{"workflow_runs":[{"id":1,"workflow_id":5,"event":"push","name":"CI","status":"completed","conclusion":"success"}]}""");
        var expected = await Host(http).GetExpectedChecksAsync("main", new DateTimeOffset(2026, 12, 14, 11, 58, 0, TimeSpan.Zero), Factory.Ct);
        Assert.Empty(expected.Required);
        Assert.Equal(["CI"], expected.PullRequest);
    }

    [Fact]
    public async Task A_red_check_that_the_token_cannot_read_keeps_the_pull_request_waiting()
    {
        StubHttp Http(string mergeState) => new StubHttp()
            .On("POST", "/graphql", PullRequest.Replace("\"mergeable\"", $"\"mergeStateStatus\":\"{mergeState}\",\"mergeable\"", StringComparison.Ordinal))
            .On("GET", "/check-runs", "{}", HttpStatusCode.Forbidden)
            .On("GET", "/actions/runs", """{"workflow_runs":[{"id":2,"name":"ci","status":"completed","conclusion":"success"}]}""")
            .On("GET", "/commits/abc/status", """{"statuses":[]}""");

        Assert.Equal([CheckState.Passed], (await Host(Http("CLEAN")).GetPullRequestAsync(Pr, Factory.Ct)).Checks.Select(c => c.State));
        Assert.Equal([CheckState.Passed, CheckState.Pending], (await Host(Http("UNSTABLE")).GetPullRequestAsync(Pr, Factory.Ct)).Checks.Select(c => c.State));

        // After every merge GitHub works out its summary again. That is no sign of another check.
        var unknown = await Host(Http("UNKNOWN")).GetPullRequestAsync(Pr, Factory.Ct);
        Assert.Equal([CheckState.Passed], unknown.Checks.Select(c => c.State));
        Assert.True(unknown.SummaryPending);
        Assert.False((await Host(Http("CLEAN")).GetPullRequestAsync(Pr, Factory.Ct)).SummaryPending);
    }

    [Fact]
    public async Task Jobs_that_did_not_start_yet_and_skipped_ones_are_not_green()
    {
        var http = new StubHttp()
            .On("GET", "/check-runs", """{"total_count":2,"check_runs":[{"id":1,"name":"build","status":"completed","conclusion":"success"},{"id":2,"name":"docs","status":"completed","conclusion":"skipped"}]}""")
            .On("GET", "/actions/runs", """{"workflow_runs":[{"id":7,"workflow_id":1,"name":"ci","status":"in_progress"},{"id":8,"workflow_id":2,"name":"docs","status":"completed","conclusion":"success"}]}""")
            .On("GET", "/commits/abc/status", """{"statuses":[]}""");
        Assert.Equal(
            [("build", CheckState.Passed), ("docs", CheckState.Skipped), ("ci", CheckState.Pending)],
            (await Host(http).GetCommitChecksAsync("main", "abc", Factory.Ct)).Select(c => (c.Name, c.State)));
    }

    [Fact]
    public async Task An_outage_is_an_error_and_not_a_missing_permission()
    {
        var http = new StubHttp().On("GET", "/check-runs", "{}", HttpStatusCode.BadGateway).On("GET", "/actions/runs", """{"workflow_runs":[]}""");
        Assert.Contains("502", (await Assert.ThrowsAsync<TrackerException>(() => Host(http).GetCommitChecksAsync("main", "abc", Factory.Ct))).Message, StringComparison.Ordinal);

        using var slow = new HttpClient(new SilentHttp()) { Timeout = TimeSpan.FromMilliseconds(50) };
        var host = new GitHubHost("o/r", Options, slow, new FakeCredentials());
        Assert.Contains("no answer in time", (await Assert.ThrowsAsync<TrackerException>(() => host.GetCommitChecksAsync("main", "abc", Factory.Ct))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unreadable_checks_are_a_problem_not_green()
    {
        var http = new StubHttp()
            .On("POST", "/graphql", PullRequest)
            .On("GET", "/check-runs", "{}", HttpStatusCode.Forbidden)
            .On("GET", "/actions/runs", "{}", HttpStatusCode.Forbidden)
            .On("GET", "/commits/abc/status", """{"statuses":[]}""");
        Assert.Contains("Actions: read", (await Host(http).GetPullRequestAsync(Pr, Factory.Ct)).ChecksProblem, StringComparison.Ordinal);
        await Assert.ThrowsAsync<TrackerException>(() => Host(http).GetCommitChecksAsync("main", "abc", Factory.Ct));
    }

    [Fact]
    public async Task Merges_only_the_named_commit()
    {
        var http = new StubHttp().On("PUT", "/pulls/7/merge", """{"merged":true}""");
        Assert.True((await Host(http).MergePullRequestAsync(Pr, "abc", "squash", Factory.Ct)).Merged);
        var body = JsonNode.Parse(Assert.Single(http.Requests).Body)!;
        Assert.Equal(("abc", "squash"), ((string)body["sha"]!, (string)body["merge_method"]!));

        http = new StubHttp().On("PUT", "/pulls/7/merge", """{"message":"Head branch was modified."}""", HttpStatusCode.Conflict);
        var refused = await Host(http).MergePullRequestAsync(Pr, "abc", "squash", Factory.Ct);
        Assert.False(refused.Merged || refused.Accepted);
        Assert.Contains("Head branch was modified.", refused.Refusal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Creates_only_missing_labels_and_finds_who_set_one_last()
    {
        var http = new StubHttp()
            .On("GET", "/labels?", """[{"name":"Ready-For-Agent"},{"name":"bug"}]""")
            .On("POST", "/labels", "{}", HttpStatusCode.Created)
            .On("GET", "/issues/12/events", """[{"event":"labeled","label":{"name":"auto-merge"},"actor":{"login":"mallory"}},{"event":"unlabeled","label":{"name":"auto-merge"},"actor":{"login":"alice"}},{"event":"labeled","label":{"name":"auto-merge"},"actor":{"login":"alice"},"created_at":"2026-12-14T09:00:00Z"}]""");
        var tracker = new GitHubTracker(Options, new SignalOptions(), new HttpClient(http), new FakeCredentials());

        var missing = await tracker.MissingSignalsAsync(create: true, Factory.Ct);
        Assert.Equal(10, missing.Count);
        Assert.DoesNotContain("ready-for-agent", missing);
        Assert.Equal(10, http.Requests.Count(r => r.Method == "POST"));
        Assert.Equal(new SignalSetter("alice", new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero)), await tracker.FindSignalSetterAsync("12", "auto-merge", Factory.Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tells_a_linked_spec_from_one_that_is_only_named(bool linked)
    {
        const string Spec = """{"number":10,"title":"Spec","state":"open","labels":[]}""";
        var http = new StubHttp()
            .On("GET", "/issues/12/parent", linked ? Spec : "{}")
            .On("GET", "/issues/12/dependencies", "[]")
            .On("GET", "/issues/12/events", "[]")
            .On("GET", "/issues/12", """{"number":12,"title":"T","state":"open","labels":[],"body":"Part of #10"}""")
            .On("GET", "/issues/10", Spec);
        var item = await new GitHubTracker(Options, new SignalOptions(), new HttpClient(http), new FakeCredentials()).GetAsync("12", Factory.Ct);

        Assert.Equal(("10", linked), (item.Parent!.Id, item.Parent.IsLinked));
    }

    [Fact]
    public async Task Sub_issues_of_another_repository_are_no_tickets()
    {
        var http = new StubHttp().On("GET", "/issues/10/sub_issues", """
            [{"number":12,"title":"One","state":"open","repository_url":"https://api.github.com/repos/O/r"},
             {"number":13,"title":"Two","state":"closed","repository_url":"https://api.github.com/repos/o/r"},
             {"number":12,"title":"Other","state":"open","repository_url":"https://api.github.com/repos/o/other"}]
            """);
        var tracker = new GitHubTracker(Options, new SignalOptions(), new HttpClient(http), new FakeCredentials());

        Assert.Equal([new("12", "One", false), new("13", "Two", true), new ChildItem("12", "Other", false, IsTicket: false)], await tracker.GetChildrenAsync("10", Factory.Ct));
        Assert.Empty(await tracker.GetChildrenAsync("11", Factory.Ct));
    }

    [Fact]
    public async Task Reads_who_wrote_an_issue_and_who_changed_it()
    {
        var http = new StubHttp().On("POST", "/graphql", """
            {"data":{"repository":{"issue":{
              "createdAt":"2026-12-14T08:00:00Z","authorAssociation":"NONE","author":{"__typename":"User","login":"mallory"},
              "userContentEdits":{"nodes":[{"editedAt":"2026-12-14T10:00:00Z","editor":{"__typename":"User","login":"mallory"}},{"editedAt":"2026-12-14T09:00:00Z","editor":null}]},
              "timelineItems":{"nodes":[{"createdAt":"2026-12-14T11:00:00Z","actor":{"__typename":"Bot","login":"helper"}}]}}}}}
            """);
        var tracker = new GitHubTracker(Options, new SignalOptions(), new HttpClient(http), new FakeCredentials());

        Assert.Equal(
            [("mallory", 8, false), ("mallory", 10, false), ("", 9, false), ("helper[bot]", 11, true)],
            (await tracker.GetTextChangesAsync("12", Factory.Ct)).Select(c => (c.By, c.At.Hour, c.AuthorHasAccess)));
        await Assert.ThrowsAsync<TrackerException>(() => new GitHubTracker(Options, new SignalOptions(), new HttpClient(new StubHttp()), new FakeCredentials()).GetTextChangesAsync("12", Factory.Ct));
    }
}

public sealed class AzureBoardsTrackerTests
{
    private static AzureBoardsTracker Tracker(StubHttp http) =>
        new(new AzureBoardsOptions { OrganizationUrl = "https://dev.azure.com/contoso", Project = "Toolkit", InProgressState = "Active" }, new SignalOptions(), new HttpClient(http), new FakeCredentials());

    [Fact]
    public async Task Children_of_the_ticket_type_are_tickets()
    {
        var http = new StubHttp()
            .On("GET", "/workitems/10?", """{"id":10,"relations":[{"rel":"System.LinkTypes.Hierarchy-Forward","url":"https://dev.azure.com/contoso/_apis/wit/workItems/12"},{"rel":"System.LinkTypes.Hierarchy-Forward","url":"https://dev.azure.com/contoso/_apis/wit/workItems/13"},{"rel":"System.LinkTypes.Hierarchy-Reverse","url":"https://dev.azure.com/contoso/_apis/wit/workItems/1"}]}""")
            .On("GET", "/workitems?ids=12,13", """{"value":[{"id":12,"fields":{"System.Title":"One","System.State":"Closed","System.WorkItemType":"Task"}},{"id":13,"fields":{"System.Title":"Two","System.State":"New","System.WorkItemType":"Bug"}}]}""");

        Assert.Equal([new("12", "One", true), new ChildItem("13", "Two", false, IsTicket: false)], await Tracker(http).GetChildrenAsync("10", Factory.Ct));
    }

    [Fact]
    public async Task History_tells_who_set_the_signal_and_who_changed_the_text()
    {
        var http = new StubHttp().On("GET", "/workItems/12/updates", """
            {"value":[
              {"revisedBy":{"uniqueName":"bob@contoso.com"},"revisedDate":"2026-12-14T09:00:00Z","fields":{"System.Title":{"newValue":"One"},"System.ChangedDate":{"newValue":"2026-12-14T08:00:00Z"}}},
              {"revisedBy":{"uniqueName":"alice@contoso.com"},"revisedDate":"2026-12-14T10:00:00Z","fields":{"System.Tags":{"newValue":"ready-for-agent"},"System.ChangedDate":{"oldValue":"2026-12-14T08:00:00Z","newValue":"2026-12-14T09:00:00Z"}}},
              {"revisedBy":{"uniqueName":"bob@contoso.com"},"revisedDate":"9999-01-01T00:00:00Z","fields":{"System.Description":{"newValue":"More"},"System.ChangedDate":{"newValue":"2026-12-14T10:00:00Z"}}}]}
            """);

        Assert.Equal(("alice@contoso.com", 9), await Tracker(http).FindSignalSetterAsync("12", "ready-for-agent", Factory.Ct) is { } s ? (s.By, s.At.Hour) : default);
        Assert.Equal([("bob@contoso.com", 8), ("bob@contoso.com", 10)], (await Tracker(http).GetTextChangesAsync("12", Factory.Ct)).Select(c => (c.By, c.At.Hour)));
    }

    [Theory]
    [InlineData("Task", true)]
    [InlineData("Product Backlog Item", false)]
    public async Task Only_tickets_move_to_the_configured_state(string type, bool moves)
    {
        var http = new StubHttp()
            .On("GET", "/workitems/10?", """{"id":10,"rev":3,"fields":{"System.State":"New","System.Tags":"ready-for-agent","System.WorkItemType":"TYPE"}}""".Replace("TYPE", type, StringComparison.Ordinal))
            .On("PATCH", "/workitems/10?", "{}");
        await Tracker(http).SetStateAsync("10", FactoryState.Claimed, Factory.Ct);
        Assert.Equal(moves, http.Requests[^1].Body.Contains("System.State", StringComparison.Ordinal));
    }
}

public sealed class AzureReposHostTests
{
    private static readonly PullRequestInfo Pr = new("7", 7, "https://dev.azure.com/contoso/Toolkit/_git/app/pullrequest/7", "b");

    private static AzureReposHost Host(StubHttp http) =>
        new("app", new AzureBoardsOptions { OrganizationUrl = "https://dev.azure.com/contoso", Project = "Toolkit" }, new HttpClient(http), new FakeCredentials());

    [Fact]
    public async Task Reads_votes_threads_policies_and_statuses()
    {
        var http = new StubHttp()
            .On("GET", "/pullrequests/7?", """{"status":"active","isDraft":false,"mergeStatus":"succeeded","lastMergeSourceCommit":{"commitId":"abc"},"repository":{"project":{"id":"p1"}},"reviewers":[{"uniqueName":"bob@contoso.com","vote":-5},{"uniqueName":"carol@contoso.com","vote":10}]}""")
            .On("GET", "/pullrequests/7/labels", """{"value":[{"name":"do-not-merge","active":true}]}""")
            .On("GET", "/pullrequests/7/threads", """{"value":[{"status":"active","threadContext":{"filePath":"/src/a.cs","rightFileStart":{"line":4}},"comments":[{"commentType":"text","content":"rename","publishedDate":"2026-12-14T10:00:00Z","author":{"uniqueName":"bob@contoso.com"}}]},{"status":"fixed","comments":[{"commentType":"text","content":"old","author":{"uniqueName":"bob@contoso.com"}}]},{"comments":[{"commentType":"system","content":"voted"}]}]}""")
            .On("GET", "/pullrequests/7/statuses", """{"value":[{"id":1,"iterationId":2,"state":"failed","context":{"genre":"ci","name":"scan"}},{"id":2,"iterationId":2,"state":"succeeded","context":{"genre":"ci","name":"scan"}},{"id":3,"iterationId":1,"state":"succeeded","context":{"name":"slow"}},{"id":4,"state":"succeeded","creationDate":"2026-12-14T09:00:00Z","context":{"name":"old"}},{"id":5,"state":"succeeded","creationDate":"2026-12-14T11:00:00Z","context":{"name":"new"}}]}""")
            .On("GET", "/pullrequests/7/iterations", """{"value":[{"id":1,"createdDate":"2026-12-14T08:00:00Z","sourceRefCommit":{"commitId":"aaa"}},{"id":2,"createdDate":"2026-12-14T10:00:00Z","sourceRefCommit":{"commitId":"abc"}}]}""")
            .On("GET", "/policy/evaluations", """{"value":[{"status":"rejected","evaluationId":"e1","context":{"buildId":42},"configuration":{"isEnabled":true,"isBlocking":true,"type":{"id":"0609b952-1397-4640-95ec-e00a01b2c241"},"settings":{"displayName":"PR build"}}},{"status":"queued","configuration":{"isEnabled":true,"isBlocking":true,"type":{"id":"fa4e907d-c16b-4a4c-9dfa-4906e5d171dd"}}}]}""");
        var pr = await Host(http).GetPullRequestAsync(Pr, Factory.Ct);

        Assert.Equal((PullRequestStatus.Open, "abc", false, true, 1), (pr.Status, pr.HeadCommit, pr.HasConflicts, pr.ApprovalMissing, pr.OpenThreads));
        Assert.Equal(["bob@contoso.com"], pr.ChangesRequestedBy);
        Assert.True(pr.HasLabel("do-not-merge"));
        Assert.Equal(("src/a.cs", 4, FeedbackKind.ReviewComment), (Assert.Single(pr.Feedback).File, pr.Feedback[0].Line, pr.Feedback[0].Kind));
        Assert.Equal(
            [("build:42", "PR build", CheckState.Failed), ("status:2", "ci/scan", CheckState.Passed), ("status:3", "slow", CheckState.Pending), ("status:4", "old", CheckState.Pending), ("status:5", "new", CheckState.Passed)],
            pr.Checks.Select(c => (c.Id, c.Name, c.State)));
    }

    [Theory]
    [InlineData("""{"id":31,"status":"active"}""", "https://dev.azure.com/contoso/Toolkit/_git/app/pullrequest/7?discussionId=31")]
    [InlineData("{}", null)]
    public async Task Says_where_a_comment_is_so_that_the_ticket_can_link_to_it(string answer, string? expected)
    {
        var http = new StubHttp().On("POST", "/pullrequests/7/threads", answer);
        Assert.Equal(expected, await Host(http).CommentOnPullRequestAsync(Pr, "Hello.", Factory.Ct));
    }

    [Fact]
    public async Task Completes_only_the_named_commit_and_never_bypasses_policies()
    {
        var http = new StubHttp().On("PATCH", "/pullrequests/7", """{"status":"active"}""");
        var outcome = await Host(http).MergePullRequestAsync(Pr, "abc", "merge", Factory.Ct);

        Assert.True(outcome is { Merged: false, Accepted: true });
        var body = JsonNode.Parse(Assert.Single(http.Requests).Body)!;
        Assert.Equal("abc", (string)body["lastMergeSourceCommit"]!["commitId"]!);
        Assert.False((bool)body["completionOptions"]!["bypassPolicy"]!);
        Assert.Equal("noFastForward", (string)body["completionOptions"]!["mergeStrategy"]!);
    }
}
