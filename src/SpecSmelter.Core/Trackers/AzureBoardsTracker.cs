using System.Globalization;
using System.Text.Json.Nodes;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Core.Trackers;

/// <summary>
/// Azure Boards as the tracker. Ready tickets are found with WIQL (polling is the source of truth),
/// signals are tags, the spec is the parent work item (the PBI), predecessors are Predecessor links.
/// Tag updates replace the whole field, so every write reads, merges and writes with a revision test.
/// </summary>
public sealed class AzureBoardsTracker : ITracker
{
    private const string ApiVersion = "7.1";
    private const string CommentsApiVersion = "7.1-preview.4";
    private const string ParentLink = "System.LinkTypes.Hierarchy-Reverse";
    private const string PredecessorLink = "System.LinkTypes.Dependency-Reverse";

    private readonly AzureBoardsOptions _options;
    private readonly SignalOptions _signals;
    private readonly RestClient _rest;
    private readonly string _projectApi;

    public AzureBoardsTracker(AzureBoardsOptions options, SignalOptions signals, HttpClient http, ICredentialProvider credentials)
    {
        _options = options;
        _signals = signals;
        _rest = new RestClient(http, credentials.GetAzureDevOpsTokenAsync);
        _projectApi = $"{options.OrganizationUrl.TrimEnd('/')}/{Uri.EscapeDataString(options.Project)}/_apis";
    }

    public string Kind => TrackerKinds.AzureDevOps;

    /// <summary>The WIQL query for ready tickets. Public for tests.</summary>
    public static string BuildReadyQuery(AzureBoardsOptions options, SignalOptions signals)
    {
        var doneStates = string.Join(", ", options.DoneStates.Select(Quote));
        var query =
            "SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = @project" +
            $" AND [System.WorkItemType] = {Quote(options.TaskType)}" +
            $" AND [System.Tags] CONTAINS {Quote(signals.Ready)}";
        if (doneStates.Length > 0)
        {
            query += $" AND [System.State] NOT IN ({doneStates})";
        }

        if (!string.IsNullOrWhiteSpace(options.AreaPath))
        {
            query += $" AND [System.AreaPath] UNDER {Quote(options.AreaPath)}";
        }

        return query + " ORDER BY [System.ChangedDate] ASC";

        static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
    }

    public async Task<IReadOnlyList<WorkItem>> FindReadyAsync(CancellationToken cancellationToken)
    {
        var wiql = new JsonObject { ["query"] = BuildReadyQuery(_options, _signals) };
        var result = await _rest.SendAsync(HttpMethod.Post, $"{_projectApi}/wit/wiql?$top=200&api-version={ApiVersion}", wiql, cancellationToken);
        var ids = result?["workItems"].Items().Select(w => w.Int("id")).Where(i => i > 0).ToList() ?? [];
        if (ids.Count == 0)
        {
            return [];
        }

        var items = await GetBatchAsync(ids, ["System.Id", "System.Title", "System.Tags", "System.State"], cancellationToken);
        return items
            .Select(ToLightItem)
            // CONTAINS matches substrings; keep only exact tag matches.
            .Where(i => i.HasTag(_signals.Ready))
            .ToList();
    }

    public async Task<WorkItem> GetAsync(string id, CancellationToken cancellationToken)
    {
        var item = await _rest.SendAsync(HttpMethod.Get, $"{_projectApi}/wit/workitems/{id}?$expand=relations&api-version={ApiVersion}", null, cancellationToken)
            ?? throw new TrackerException($"Work item {id} not found.");
        var fields = item["fields"];

        var description = TrackerText.HtmlToText(fields.Str("System.Description"));
        var acceptance = TrackerText.HtmlToText(fields.Str("Microsoft.VSTS.Common.AcceptanceCriteria"));
        if (acceptance.Length > 0)
        {
            description += "\n\n## Acceptance criteria\n\n" + acceptance;
        }

        var relations = item["relations"].Items().ToList();
        var parentId = relations.Where(r => r.Str("rel") == ParentLink).Select(r => IdFromUrl(r.Str("url"))).FirstOrDefault(i => i > 0);
        var predecessorIds = relations.Where(r => r.Str("rel") == PredecessorLink).Select(r => IdFromUrl(r.Str("url"))).Where(i => i > 0).ToList();

        WorkItemParent? parent = null;
        if (parentId > 0)
        {
            var p = await _rest.SendAsync(HttpMethod.Get, $"{_projectApi}/wit/workitems/{parentId}?api-version={ApiVersion}", null, cancellationToken, allowNotFound: true);
            if (p is not null)
            {
                var pf = p["fields"];
                var spec = TrackerText.HtmlToText(pf.Str("System.Description"));
                var specAcceptance = TrackerText.HtmlToText(pf.Str("Microsoft.VSTS.Common.AcceptanceCriteria"));
                if (specAcceptance.Length > 0)
                {
                    spec += "\n\n## Acceptance criteria\n\n" + specAcceptance;
                }

                parent = new WorkItemParent(
                    parentId.ToString(CultureInfo.InvariantCulture),
                    pf.Str("System.Title"),
                    HtmlUrl(p, parentId),
                    spec,
                    TrackerText.SplitAzureTags(pf.Str("System.Tags")));
            }
        }

        var predecessors = new List<PredecessorInfo>();
        if (predecessorIds.Count > 0)
        {
            foreach (var p in await GetBatchAsync(predecessorIds, ["System.Id", "System.Title", "System.State"], cancellationToken))
            {
                var state = p["fields"].Str("System.State");
                predecessors.Add(new PredecessorInfo(
                    p.Int("id").ToString(CultureInfo.InvariantCulture),
                    p["fields"].Str("System.Title"),
                    _options.DoneStates.Contains(state, StringComparer.OrdinalIgnoreCase)));
            }
        }

        return ToLightItem(item) with
        {
            Description = description,
            Parent = parent,
            Predecessors = predecessors,
            ReadySetBy = await FindReadySetterAsync(id, cancellationToken),
        };
    }

    public async Task SetStateAsync(string id, FactoryState state, CancellationToken cancellationToken)
    {
        var item = await _rest.SendAsync(HttpMethod.Get, $"{_projectApi}/wit/workitems/{id}?api-version={ApiVersion}", null, cancellationToken)
            ?? throw new TrackerException($"Work item {id} not found.");
        var tags = TrackerText.SplitAzureTags(item["fields"].Str("System.Tags"));
        var merged = TrackerText.MergeSignals(tags, _signals, state);

        var patch = new JsonArray
        {
            new JsonObject { ["op"] = "test", ["path"] = "/rev", ["value"] = item.Int("rev") },
            new JsonObject { ["op"] = "add", ["path"] = "/fields/System.Tags", ["value"] = TrackerText.JoinAzureTags(merged) },
        };

        // States only move through the configured process mapping; tags carry the factory signal.
        if (state == FactoryState.Claimed && !string.IsNullOrWhiteSpace(_options.InProgressState)
            && !string.Equals(item["fields"].Str("System.State"), _options.InProgressState, StringComparison.OrdinalIgnoreCase))
        {
            patch.Add(new JsonObject { ["op"] = "add", ["path"] = "/fields/System.State", ["value"] = _options.InProgressState });
        }

        await _rest.SendAsync(new HttpMethod("PATCH"), $"{_projectApi}/wit/workitems/{id}?api-version={ApiVersion}", patch, cancellationToken, "application/json-patch+json");
    }

    public async Task CommentAsync(string id, string markdown, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["text"] = markdown };
        await _rest.SendAsync(HttpMethod.Post, $"{_projectApi}/wit/workItems/{id}/comments?format=markdown&api-version={CommentsApiVersion}", body, cancellationToken);
    }

    public async Task<IReadOnlyList<TrackerComment>> GetCommentsAsync(string id, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var result = await _rest.SendAsync(HttpMethod.Get, $"{_projectApi}/wit/workItems/{id}/comments?$top=200&order=desc&api-version={CommentsApiVersion}", null, cancellationToken);
        return result?["comments"].Items()
            .Select(c =>
            {
                var text = TrackerText.HtmlToText(c.Str("text"));
                var created = DateTimeOffset.TryParse(c.Str("createdDate"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : DateTimeOffset.MinValue;
                var author = c["createdBy"].Str("uniqueName");
                return new TrackerComment(c.Int("id").ToString(CultureInfo.InvariantCulture), author.Length > 0 ? author : c["createdBy"].Str("displayName"), text, created, TrackerText.IsFactoryComment(text));
            })
            .Where(c => c.CreatedAt > since)
            .OrderBy(c => c.CreatedAt)
            .ToList() ?? [];
    }

    private async Task<List<JsonNode>> GetBatchAsync(IReadOnlyList<int> ids, string[] fields, CancellationToken cancellationToken)
    {
        var all = new List<JsonNode>();
        foreach (var chunk in ids.Chunk(200))
        {
            var url = $"{_projectApi}/wit/workitems?ids={string.Join(',', chunk)}&fields={string.Join(',', fields)}&errorPolicy=omit&api-version={ApiVersion}";
            var result = await _rest.SendAsync(HttpMethod.Get, url, null, cancellationToken);
            all.AddRange(result?["value"].Items() ?? []);
        }

        return all;
    }

    private async Task<string?> FindReadySetterAsync(string id, CancellationToken cancellationToken)
    {
        var result = await _rest.SendAsync(HttpMethod.Get, $"{_projectApi}/wit/workItems/{id}/updates?$top=200&api-version={ApiVersion}", null, cancellationToken, allowNotFound: true);
        string? setter = null;
        foreach (var update in result?["value"].Items() ?? [])
        {
            var tags = update["fields"]?["System.Tags"];
            if (tags is null)
            {
                continue;
            }

            var before = TrackerText.SplitAzureTags(tags.Str("oldValue"));
            var after = TrackerText.SplitAzureTags(tags.Str("newValue"));
            var added = after.Any(t => string.Equals(t, _signals.Ready, StringComparison.OrdinalIgnoreCase))
                && !before.Any(t => string.Equals(t, _signals.Ready, StringComparison.OrdinalIgnoreCase));
            if (added)
            {
                var by = update["revisedBy"];
                setter = by.Str("uniqueName") is { Length: > 0 } unique ? unique : by.Str("displayName");
            }
        }

        return setter;
    }

    private WorkItem ToLightItem(JsonNode item)
    {
        var id = item.Int("id");
        var fields = item["fields"];
        return new WorkItem
        {
            Id = id.ToString(CultureInfo.InvariantCulture),
            Title = fields.Str("System.Title"),
            Url = HtmlUrl(item, id),
            Tags = TrackerText.SplitAzureTags(fields.Str("System.Tags")),
            State = fields.Str("System.State"),
            CommitReference = $"AB#{id}",
        };
    }

    private string HtmlUrl(JsonNode item, int id) =>
        item["_links"]?["html"].Str("href") is { Length: > 0 } href
            ? href
            : $"{_options.OrganizationUrl.TrimEnd('/')}/{Uri.EscapeDataString(_options.Project)}/_workitems/edit/{id}";

    private static int IdFromUrl(string url)
    {
        var last = url.TrimEnd('/').Split('/').LastOrDefault();
        return int.TryParse(last, CultureInfo.InvariantCulture, out var id) ? id : 0;
    }
}

/// <summary>Azure Repos as the git host. Pull requests are linked to the Task through workItemRefs.</summary>
public sealed class AzureReposHost : IGitHost
{
    private const string ApiVersion = "7.1";
    private readonly RestClient _rest;
    private readonly ICredentialProvider _credentials;
    private readonly string _repoApi;
    private readonly string _webBase;

    public AzureReposHost(string repository, AzureBoardsOptions options, HttpClient http, ICredentialProvider credentials)
    {
        _credentials = credentials;
        _rest = new RestClient(http, credentials.GetAzureDevOpsTokenAsync);
        var org = options.OrganizationUrl.TrimEnd('/');
        var project = Uri.EscapeDataString(options.Project);
        var repo = Uri.EscapeDataString(repository);
        _repoApi = $"{org}/{project}/_apis/git/repositories/{repo}";
        _webBase = $"{org}/{project}/_git/{repo}";
        PushUrl = _webBase;
    }

    public string Kind => RepositoryKinds.AzureRepos;

    public string PushUrl { get; }

    public Task<AccessToken> GetPushTokenAsync(CancellationToken cancellationToken) => _credentials.GetAzureDevOpsTokenAsync(cancellationToken);

    public async Task<PullRequestInfo> CreatePullRequestAsync(PullRequestDraft draft, CancellationToken cancellationToken)
    {
        var source = $"refs/heads/{draft.SourceBranch}";
        var existing = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}/pullrequests?searchCriteria.status=active&searchCriteria.sourceRefName={Uri.EscapeDataString(source)}&api-version={ApiVersion}", null, cancellationToken);
        var open = existing?["value"].Items().FirstOrDefault();
        if (open is not null)
        {
            return ToInfo(open, draft.SourceBranch);
        }

        var body = new JsonObject
        {
            ["sourceRefName"] = source,
            ["targetRefName"] = $"refs/heads/{draft.TargetBranch}",
            ["title"] = draft.Title,
            // Azure Repos limits the description to 4000 characters.
            ["description"] = TrackerText.Truncate(draft.Body, 4000),
            ["isDraft"] = draft.Draft,
            ["workItemRefs"] = new JsonArray { new JsonObject { ["id"] = draft.WorkItemId } },
        };
        var created = await _rest.SendAsync(HttpMethod.Post, $"{_repoApi}/pullrequests?api-version={ApiVersion}", body, cancellationToken)
            ?? throw new TrackerException("Azure Repos returned no pull request.");
        return ToInfo(created, draft.SourceBranch);
    }

    public async Task PublishPullRequestAsync(PullRequestInfo pullRequest, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["isDraft"] = false };
        await _rest.SendAsync(new HttpMethod("PATCH"), $"{_repoApi}/pullrequests/{pullRequest.Number}?api-version={ApiVersion}", body, cancellationToken);
    }

    public async Task<PullRequestStatus> GetPullRequestStatusAsync(PullRequestInfo pullRequest, CancellationToken cancellationToken)
    {
        var pr = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}/pullrequests/{pullRequest.Number}?api-version={ApiVersion}", null, cancellationToken, allowNotFound: true);
        if (pr is null)
        {
            return PullRequestStatus.Unknown;
        }

        return pr.Str("status") switch
        {
            "completed" => PullRequestStatus.Merged,
            "abandoned" => PullRequestStatus.Closed,
            _ => pr.Bool("isDraft") ? PullRequestStatus.Draft : PullRequestStatus.Open,
        };
    }

    public async Task CommentOnPullRequestAsync(PullRequestInfo pullRequest, string markdown, CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["comments"] = new JsonArray { new JsonObject { ["parentCommentId"] = 0, ["content"] = markdown, ["commentType"] = 1 } },
            ["status"] = 1,
        };
        await _rest.SendAsync(HttpMethod.Post, $"{_repoApi}/pullrequests/{pullRequest.Number}/threads?api-version={ApiVersion}", body, cancellationToken);
    }

    private PullRequestInfo ToInfo(JsonNode pr, string branch)
    {
        var id = pr.Int("pullRequestId");
        return new PullRequestInfo(id.ToString(CultureInfo.InvariantCulture), id, $"{_webBase}/pullrequest/{id}", branch);
    }
}
