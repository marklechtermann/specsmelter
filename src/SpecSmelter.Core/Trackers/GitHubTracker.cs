using System.Globalization;
using System.Text.Json.Nodes;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Core.Trackers;

/// <summary>
/// GitHub Issues as the tracker. Signals are labels; the spec is the parent issue (sub-issues, or a
/// "Parent: #12" reference in the body); predecessors come from issue dependencies or "Blocked by #3".
/// </summary>
public sealed class GitHubTracker : ITracker
{
    private readonly GitHubTrackerOptions _options;
    private readonly SignalOptions _signals;
    private readonly RestClient _rest;
    private readonly string _repoApi;

    public GitHubTracker(GitHubTrackerOptions options, SignalOptions signals, HttpClient http, ICredentialProvider credentials)
    {
        _options = options;
        _signals = signals;
        _rest = CreateClient(http, credentials);
        _repoApi = $"{options.ApiUrl.TrimEnd('/')}/repos/{options.Owner}/{options.Repo}";
    }

    public string Kind => TrackerKinds.GitHub;

    internal static RestClient CreateClient(HttpClient http, ICredentialProvider credentials) =>
        new(http, credentials.GetGitHubTokenAsync, new Dictionary<string, string>
        {
            ["Accept"] = "application/vnd.github+json",
            ["X-GitHub-Api-Version"] = "2022-11-28",
        });

    public async Task<IReadOnlyList<WorkItem>> FindReadyAsync(CancellationToken cancellationToken)
    {
        var url = $"{_repoApi}/issues?state=open&per_page=100&labels={Uri.EscapeDataString(_signals.Ready)}";
        var items = await _rest.SendAsync(HttpMethod.Get, url, null, cancellationToken);
        return items.Items()
            .Where(i => i["pull_request"] is null)
            .Select(ToLightItem)
            .ToList();
    }

    public async Task<WorkItem> GetAsync(string id, CancellationToken cancellationToken)
    {
        var issue = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}/issues/{id}", null, cancellationToken)
            ?? throw new TrackerException($"Issue #{id} not found.");
        var body = issue.Str("body");

        var parent = await GetParentAsync(id, body, cancellationToken);
        var predecessors = await GetPredecessorsAsync(id, body, cancellationToken);
        var readySetBy = await FindReadySetterAsync(id, cancellationToken);

        return ToLightItem(issue) with
        {
            Description = body,
            Parent = parent,
            Predecessors = predecessors,
            ReadySetBy = readySetBy,
        };
    }

    public async Task SetStateAsync(string id, FactoryState state, CancellationToken cancellationToken)
    {
        var issue = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}/issues/{id}", null, cancellationToken)
            ?? throw new TrackerException($"Issue #{id} not found.");
        var labels = Labels(issue);
        var merged = TrackerText.MergeSignals(labels, _signals, state);
        if (merged.SequenceEqual(labels, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        var body = new JsonObject { ["labels"] = new JsonArray(merged.Select(l => (JsonNode)JsonValue.Create(l)!).ToArray()) };
        await _rest.SendAsync(HttpMethod.Put, $"{_repoApi}/issues/{id}/labels", body, cancellationToken);
    }

    public async Task CommentAsync(string id, string markdown, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["body"] = $"{TrackerText.HiddenMarker}\n{markdown}" };
        await _rest.SendAsync(HttpMethod.Post, $"{_repoApi}/issues/{id}/comments", body, cancellationToken);
    }

    public async Task<IReadOnlyList<TrackerComment>> GetCommentsAsync(string id, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var sinceText = since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var comments = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}/issues/{id}/comments?per_page=100&since={sinceText}", null, cancellationToken);
        return comments.Items()
            .Select(c =>
            {
                var text = c.Str("body");
                var created = DateTimeOffset.TryParse(c.Str("created_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : DateTimeOffset.MinValue;
                return new TrackerComment(c["id"]?.ToString() ?? "", c["user"].Str("login"), text, created, TrackerText.IsFactoryComment(text));
            })
            .Where(c => c.CreatedAt > since)
            .OrderBy(c => c.CreatedAt)
            .ToList();
    }

    private WorkItem ToLightItem(JsonNode issue)
    {
        var number = issue.Int("number").ToString(CultureInfo.InvariantCulture);
        return new WorkItem
        {
            Id = number,
            Title = issue.Str("title"),
            Url = issue.Str("html_url"),
            Tags = Labels(issue),
            State = issue.Str("state"),
            CommitReference = $"#{number}",
        };
    }

    private static List<string> Labels(JsonNode issue) =>
        issue["labels"].Items().Select(l => l is JsonValue v ? v.ToString() : l.Str("name")).Where(l => l.Length > 0).ToList();

    private async Task<WorkItemParent?> GetParentAsync(string id, string body, CancellationToken cancellationToken)
    {
        // Sub-issues API first, then a reference in the body.
        var parent = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}/issues/{id}/parent", null, cancellationToken, allowNotFound: true);
        if (parent is null || parent.Int("number") == 0)
        {
            var reference = TrackerText.FindParentReference(body);
            if (reference is null)
            {
                return null;
            }

            parent = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}/issues/{reference}", null, cancellationToken, allowNotFound: true);
            if (parent is null || parent.Int("number") == 0)
            {
                return null;
            }
        }

        return new WorkItemParent(
            parent.Int("number").ToString(CultureInfo.InvariantCulture),
            parent.Str("title"),
            parent.Str("html_url"),
            parent.Str("body"),
            Labels(parent));
    }

    private async Task<IReadOnlyList<PredecessorInfo>> GetPredecessorsAsync(string id, string body, CancellationToken cancellationToken)
    {
        var result = new List<PredecessorInfo>();
        var seen = new HashSet<int>();

        var blockedBy = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}/issues/{id}/dependencies/blocked_by?per_page=100", null, cancellationToken, allowNotFound: true);
        foreach (var issue in blockedBy.Items())
        {
            var number = issue.Int("number");
            if (number > 0 && seen.Add(number))
            {
                result.Add(new PredecessorInfo(number.ToString(CultureInfo.InvariantCulture), issue.Str("title"), issue.Str("state") == "closed"));
            }
        }

        foreach (var number in TrackerText.FindBlockedByReferences(body))
        {
            if (!seen.Add(number))
            {
                continue;
            }

            var issue = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}/issues/{number}", null, cancellationToken, allowNotFound: true);
            if (issue is not null)
            {
                result.Add(new PredecessorInfo(number.ToString(CultureInfo.InvariantCulture), issue.Str("title"), issue.Str("state") == "closed"));
            }
        }

        return result;
    }

    private async Task<string?> FindReadySetterAsync(string id, CancellationToken cancellationToken)
    {
        string? setter = null;
        for (var page = 1; page <= 10; page++)
        {
            var events = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}/issues/{id}/events?per_page=100&page={page}", null, cancellationToken, allowNotFound: true);
            var list = events.Items().ToList();
            foreach (var e in list)
            {
                if (e.Str("event") == "labeled" && string.Equals(e["label"].Str("name"), _signals.Ready, StringComparison.OrdinalIgnoreCase))
                {
                    setter = e["actor"].Str("login");
                }
            }

            if (list.Count < 100)
            {
                break;
            }
        }

        return setter;
    }
}

/// <summary>GitHub as the git host: push target and pull requests.</summary>
public sealed class GitHubHost : IGitHost
{
    private readonly RestClient _rest;
    private readonly ICredentialProvider _credentials;
    private readonly string _apiUrl;
    private readonly string _repoApi;
    private readonly string _ownerRepo;

    public GitHubHost(string ownerRepo, GitHubTrackerOptions options, HttpClient http, ICredentialProvider credentials)
    {
        _ownerRepo = ownerRepo;
        _credentials = credentials;
        _rest = GitHubTracker.CreateClient(http, credentials);
        _apiUrl = options.ApiUrl.TrimEnd('/');
        _repoApi = $"{_apiUrl}/repos/{ownerRepo}";
        PushUrl = $"{options.WebUrl.TrimEnd('/')}/{ownerRepo}.git";
    }

    public string Kind => RepositoryKinds.GitHub;

    public string PushUrl { get; }

    public Task<AccessToken> GetPushTokenAsync(CancellationToken cancellationToken) => _credentials.GetGitHubTokenAsync(cancellationToken);

    public async Task<PullRequestInfo> CreatePullRequestAsync(PullRequestDraft draft, CancellationToken cancellationToken)
    {
        // Reuse an open pull request for the branch, so a resumed run does not open a second one.
        var owner = _ownerRepo.Split('/')[0];
        var existing = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}/pulls?state=open&head={Uri.EscapeDataString(owner + ":" + draft.SourceBranch)}", null, cancellationToken);
        var open = existing.Items().FirstOrDefault();
        if (open is not null)
        {
            return ToInfo(open, draft.SourceBranch);
        }

        var body = new JsonObject
        {
            ["title"] = draft.Title,
            ["head"] = draft.SourceBranch,
            ["base"] = draft.TargetBranch,
            ["body"] = TrackerText.Truncate(draft.Body, 60000),
            ["draft"] = draft.Draft,
        };
        var (status, created, _) = await _rest.SendRawAsync(HttpMethod.Post, $"{_repoApi}/pulls", body, cancellationToken, throwOnError: false);
        if ((int)status == 422 && draft.Draft && (created?.ToJsonString() ?? "").Contains("draft", StringComparison.OrdinalIgnoreCase))
        {
            // Draft pull requests are not available on every plan; fall back to a normal one.
            body["draft"] = false;
            created = await _rest.SendAsync(HttpMethod.Post, $"{_repoApi}/pulls", body, cancellationToken);
        }
        else if ((int)status >= 400)
        {
            throw new TrackerException($"Creating the pull request failed with {(int)status}: {created?.ToJsonString()}");
        }

        return ToInfo(created!, draft.SourceBranch);
    }

    public async Task PublishPullRequestAsync(PullRequestInfo pullRequest, CancellationToken cancellationToken)
    {
        var pr = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}/pulls/{pullRequest.Number}", null, cancellationToken);
        if (!pr.Bool("draft"))
        {
            return;
        }

        var mutation = new JsonObject
        {
            ["query"] = "mutation($id: ID!) { markPullRequestReadyForReview(input: { pullRequestId: $id }) { pullRequest { isDraft } } }",
            ["variables"] = new JsonObject { ["id"] = pr.Str("node_id") },
        };
        var graphQlUrl = _apiUrl.EndsWith("/api/v3", StringComparison.Ordinal) ? _apiUrl[..^3] + "graphql" : _apiUrl + "/graphql";
        var result = await _rest.SendAsync(HttpMethod.Post, graphQlUrl, mutation, cancellationToken);
        if (result?["errors"] is JsonArray errors && errors.Count > 0)
        {
            throw new TrackerException($"Marking pull request #{pullRequest.Number} ready failed: {errors.ToJsonString()}");
        }
    }

    public async Task<PullRequestStatus> GetPullRequestStatusAsync(PullRequestInfo pullRequest, CancellationToken cancellationToken)
    {
        var pr = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}/pulls/{pullRequest.Number}", null, cancellationToken, allowNotFound: true);
        if (pr is null)
        {
            return PullRequestStatus.Unknown;
        }

        if (pr.Bool("merged"))
        {
            return PullRequestStatus.Merged;
        }

        if (pr.Str("state") == "closed")
        {
            return PullRequestStatus.Closed;
        }

        return pr.Bool("draft") ? PullRequestStatus.Draft : PullRequestStatus.Open;
    }

    public async Task CommentOnPullRequestAsync(PullRequestInfo pullRequest, string markdown, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["body"] = $"{TrackerText.HiddenMarker}\n{markdown}" };
        await _rest.SendAsync(HttpMethod.Post, $"{_repoApi}/issues/{pullRequest.Number}/comments", body, cancellationToken);
    }

    private static PullRequestInfo ToInfo(JsonNode pr, string branch) =>
        new(pr["id"]?.ToString() ?? "", pr.Int("number"), pr.Str("html_url"), branch);
}
