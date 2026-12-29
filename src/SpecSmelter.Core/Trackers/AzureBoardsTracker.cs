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
    private const string ChildLink = "System.LinkTypes.Hierarchy-Forward";
    private static readonly string[] TextFields = ["System.Title", "System.Description", "Microsoft.VSTS.Common.AcceptanceCriteria"];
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
            $" AND ([System.WorkItemType] = {Quote(options.TaskType)} OR [System.WorkItemType] IN GROUP 'Microsoft.RequirementCategory')" +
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

        var ready = await FindSignalSetterAsync(id, _signals.Ready, cancellationToken);
        return ToLightItem(item) with
        {
            Description = description,
            Parent = parent,
            Predecessors = predecessors,
            ReadySetBy = ready?.By,
            ReadySetAt = ready?.At,
        };
    }

    public async Task<IReadOnlyList<ChildItem>> GetChildrenAsync(string id, CancellationToken cancellationToken)
    {
        var item = await _rest.SendAsync(HttpMethod.Get, $"{_projectApi}/wit/workitems/{id}?$expand=relations&api-version={ApiVersion}", null, cancellationToken)
            ?? throw new TrackerException($"Work item {id} not found.");
        var ids = item["relations"].Items().Where(r => r.Str("rel") == ChildLink).Select(r => IdFromUrl(r.Str("url"))).Where(i => i > 0).ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        return (await GetBatchAsync(ids, ["System.Id", "System.Title", "System.State", "System.WorkItemType"], cancellationToken))
            .Select(ToLightItem)
            .Select(c => new ChildItem(c.Id, c.Title, c.IsDone, IsTicket: string.Equals(c.Type, _options.TaskType, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    public async Task<IReadOnlyList<TextChange>> GetTextChangesAsync(string id, CancellationToken cancellationToken) =>
        (await GetUpdatesAsync(id, cancellationToken))
            .Where(u => TextFields.Any(f => u["fields"]?[f] is not null))
            .Select(u => new TextChange(Author(u), ChangedAt(u)))
            .ToList();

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
        // The configured state is one of the ticket type; a backlog item has others.
        if (state == FactoryState.Claimed && !string.IsNullOrWhiteSpace(_options.InProgressState)
            && string.Equals(item["fields"].Str("System.WorkItemType"), _options.TaskType, StringComparison.OrdinalIgnoreCase)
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

    /// <summary>Azure Boards creates tags when they are used; nothing has to exist before.</summary>
    public Task<IReadOnlyList<string>> MissingSignalsAsync(bool create, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>([]);

    public async Task<SignalSetter?> FindSignalSetterAsync(string id, string signal, CancellationToken cancellationToken)
    {
        SignalSetter? setter = null;
        foreach (var update in await GetUpdatesAsync(id, cancellationToken))
        {
            if (update["fields"]?["System.Tags"] is not { } tags)
            {
                continue;
            }

            var before = TrackerText.SplitAzureTags(tags.Str("oldValue"));
            var after = TrackerText.SplitAzureTags(tags.Str("newValue"));
            if (after.Contains(signal, StringComparer.OrdinalIgnoreCase) && !before.Contains(signal, StringComparer.OrdinalIgnoreCase))
            {
                setter = new SignalSetter(Author(update), ChangedAt(update));
            }
        }

        return setter;
    }

    /// <summary>The history of a work item, oldest first. Azure Boards keeps at most 10,000 updates.</summary>
    private async Task<List<JsonNode>> GetUpdatesAsync(string id, CancellationToken cancellationToken)
    {
        const int PageSize = 200;
        var all = new List<JsonNode>();
        for (var page = 0; page < 50; page++)
        {
            var result = await _rest.SendAsync(HttpMethod.Get, $"{_projectApi}/wit/workItems/{id}/updates?$top={PageSize}&$skip={page * PageSize}&api-version={ApiVersion}", null, cancellationToken, allowNotFound: true);
            var updates = (result?["value"]).Items().ToList();
            all.AddRange(updates);
            if (updates.Count < PageSize)
            {
                break;
            }
        }

        return all;
    }

    private static string Author(JsonNode update) =>
        update["revisedBy"].Str("uniqueName") is { Length: > 0 } unique ? unique : update["revisedBy"].Str("displayName");

    /// <summary>The newest update has the year 9999 as its <c>revisedDate</c>, so the changed date comes first.</summary>
    private static DateTimeOffset ChangedAt(JsonNode update) =>
        (update["fields"]?["System.ChangedDate"]).Time("newValue") is var at && at > DateTimeOffset.MinValue ? at : update.Time("revisedDate");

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
            Type = fields.Str("System.WorkItemType"),
            IsDone = _options.DoneStates.Contains(fields.Str("System.State"), StringComparer.OrdinalIgnoreCase),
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
    private const string PolicyApiVersion = "7.1-preview.1";

    // Fixed ids of the built-in branch policies.
    private const string BuildPolicy = "0609b952-1397-4640-95ec-e00a01b2c241";
    private const string StatusPolicy = "cbdc66da-9728-4af8-aada-9a5a32e4a226";
    private const string ReviewerCountPolicy = "fa4e907d-c16b-4a4c-9dfa-4906e5d171dd";
    private const string RequiredReviewersPolicy = "fd2167ab-b0be-447a-8ec8-39368250530e";

    private readonly RestClient _rest;
    private readonly ICredentialProvider _credentials;
    private readonly string _projectApi;
    private readonly string _repoApi;
    private readonly string _webBase;
    private readonly string _organization;

    public AzureReposHost(string repository, AzureBoardsOptions options, HttpClient http, ICredentialProvider credentials)
    {
        _credentials = credentials;
        _rest = new RestClient(http, credentials.GetAzureDevOpsTokenAsync);
        var org = options.OrganizationUrl.TrimEnd('/');
        var project = Uri.EscapeDataString(options.Project);
        var repo = Uri.EscapeDataString(repository);
        _organization = org;
        _projectApi = $"{org}/{project}/_apis";
        _repoApi = $"{_projectApi}/git/repositories/{repo}";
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

    public async Task<string?> CommentOnPullRequestAsync(PullRequestInfo pullRequest, string markdown, CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["comments"] = new JsonArray { new JsonObject { ["parentCommentId"] = 0, ["content"] = markdown, ["commentType"] = 1 } },
            ["status"] = 1,
        };
        var thread = await _rest.SendAsync(HttpMethod.Post, $"{_repoApi}/pullrequests/{pullRequest.Number}/threads?api-version={ApiVersion}", body, cancellationToken);
        return thread.Int("id") is > 0 and var id ? string.Create(CultureInfo.InvariantCulture, $"{_webBase}/pullrequest/{pullRequest.Number}?discussionId={id}") : null;
    }

    public async Task<PullRequestDetails> GetPullRequestAsync(PullRequestInfo pullRequest, CancellationToken cancellationToken)
    {
        var prApi = $"{_repoApi}/pullrequests/{pullRequest.Number}";
        var pr = await _rest.SendAsync(HttpMethod.Get, $"{prApi}?api-version={ApiVersion}", null, cancellationToken, allowNotFound: true);
        var details = ParsePullRequest(pr);
        if (details.Status is not (PullRequestStatus.Open or PullRequestStatus.Draft))
        {
            return details;
        }

        var labels = await _rest.SendAsync(HttpMethod.Get, $"{prApi}/labels?api-version={ApiVersion}", null, cancellationToken, allowNotFound: true);
        var threads = await _rest.SendAsync(HttpMethod.Get, $"{prApi}/threads?api-version={ApiVersion}", null, cancellationToken);
        var statuses = await _rest.SendAsync(HttpMethod.Get, $"{prApi}/statuses?api-version={ApiVersion}", null, cancellationToken, allowNotFound: true);
        var iterations = await _rest.SendAsync(HttpMethod.Get, $"{prApi}/iterations?api-version={ApiVersion}", null, cancellationToken, allowNotFound: true);
        var artifact = $"vstfs:///CodeReview/CodeReviewId/{pr?["repository"]?["project"].Str("id")}/{pullRequest.Number}";
        var policies = await _rest.SendAsync(HttpMethod.Get, $"{_projectApi}/policy/evaluations?artifactId={Uri.EscapeDataString(artifact)}&api-version={PolicyApiVersion}", null, cancellationToken);

        var (feedback, open) = ParseThreads(threads);
        var (checks, approvalMissing) = ParsePolicies(policies);
        checks.AddRange(ParseStatuses(statuses, iterations, details.HeadCommit));
        return details with
        {
            Labels = (labels?["value"]).Items().Where(l => l["active"] is null || l.Bool("active")).Select(l => l.Str("name")).ToList(),
            Feedback = feedback,
            OpenThreads = open,
            Checks = checks,
            ApprovalMissing = approvalMissing,
        };
    }

    /// <summary>Status, commits, conflicts and votes. Public for tests, like the other parsers here.</summary>
    public static PullRequestDetails ParsePullRequest(JsonNode? pr) => pr is null
        ? new PullRequestDetails { Status = PullRequestStatus.Unknown }
        : new PullRequestDetails
        {
            Status = pr.Str("status") switch
            {
                "completed" => PullRequestStatus.Merged,
                "abandoned" => PullRequestStatus.Closed,
                "active" => pr.Bool("isDraft") ? PullRequestStatus.Draft : PullRequestStatus.Open,
                _ => PullRequestStatus.Unknown,
            },
            HeadCommit = pr["lastMergeSourceCommit"].Str("commitId"),
            MergeCommit = pr["lastMergeCommit"].StrOrNull("commitId"),
            HasConflicts = pr.Str("mergeStatus") switch { "conflicts" => true, "succeeded" => false, _ => null },

            // -5 is "waiting for the author", -10 is "rejected".
            ChangesRequestedBy = pr["reviewers"].Items().Where(r => r.Int("vote") < 0).Select(Person).ToList(),
        };

    public static (List<PullRequestFeedback> Feedback, int Open) ParseThreads(JsonNode? threads)
    {
        var feedback = new List<PullRequestFeedback>();
        var open = 0;
        foreach (var thread in (threads?["value"]).Items().Where(t => !t.Bool("isDeleted")))
        {
            var comments = thread["comments"].Items()
                .Where(c => c.Str("commentType") != "system" && !c.Bool("isDeleted") && !TrackerText.IsFactoryComment(c.Str("content")))
                .ToList();
            if (comments.Count == 0 || thread.Str("status") is not ("active" or "pending"))
            {
                continue;
            }

            open++;
            var file = thread["threadContext"].StrOrNull("filePath")?.TrimStart('/');
            var line = thread["threadContext"]?["rightFileStart"].Int("line");
            feedback.AddRange(comments.Select(c => new PullRequestFeedback(
                Person(c["author"]),
                TrackerText.HtmlToText(c.Str("content")),
                c.Time("publishedDate"),
                file is null ? FeedbackKind.Comment : FeedbackKind.ReviewComment,
                file,
                line is > 0 ? line : null)));
        }

        return (feedback.OrderBy(f => f.CreatedAt).ToList(), open);
    }

    /// <summary>Build and status policies are the CI checks; a reviewer policy says whether an approval is missing.</summary>
    public static (List<CheckInfo> Checks, bool ApprovalMissing) ParsePolicies(JsonNode? evaluations)
    {
        var checks = new List<CheckInfo>();
        var approvalMissing = false;
        foreach (var policy in (evaluations?["value"]).Items())
        {
            var configuration = policy["configuration"];
            if (configuration.Bool("isDeleted") || !configuration.Bool("isEnabled") || policy.Str("status") == "notApplicable")
            {
                continue;
            }

            var type = configuration?["type"].Str("id") ?? "";
            if (type is BuildPolicy or StatusPolicy || configuration?["type"].Str("displayName") == "Status")
            {
                var settings = configuration?["settings"];
                var name = settings.StrOrNull("displayName") ?? settings.StrOrNull("defaultDisplayName") ?? settings.StrOrNull("statusName") ?? configuration?["type"].Str("displayName") ?? "policy";
                var build = policy["context"].Int("buildId");
                checks.Add(new CheckInfo(build > 0 ? $"build:{build}" : "policy:" + policy.Str("evaluationId"), name, policy.Str("status") switch
                {
                    "approved" => CheckState.Passed,
                    "rejected" => CheckState.Failed,
                    "broken" => CheckState.Stopped,
                    _ => CheckState.Pending,
                }));
            }
            else if (type is ReviewerCountPolicy or RequiredReviewersPolicy)
            {
                approvalMissing |= configuration.Bool("isBlocking") && policy.Str("status") != "approved";
            }
        }

        return (checks, approvalMissing);
    }

    /// <summary>
    /// The newest status per name counts, and only if it is about the newest commit. An older one says
    /// that the check exists and has to report again, so it is pending.
    /// </summary>
    public static IReadOnlyList<CheckInfo> ParseStatuses(JsonNode? statuses, JsonNode? iterations, string headCommit)
    {
        var current = (iterations?["value"]).Items().LastOrDefault(i => string.Equals(i["sourceRefCommit"].Str("commitId"), headCommit, StringComparison.OrdinalIgnoreCase));
        return (statuses?["value"]).Items()
            .GroupBy(s => $"{s["context"].Str("genre")}/{s["context"].Str("name")}".TrimStart('/'))
            .Select(g => (Name: g.Key, Latest: g.OrderByDescending(s => s.Int("id")).First()))
            .Where(s => s.Latest.Str("state") is not ("notApplicable" or "notSet"))
            .Select(s => new CheckInfo($"status:{s.Latest.Int("id")}", s.Name, !IsCurrent(s.Latest) ? CheckState.Pending : s.Latest.Str("state") switch
            {
                "succeeded" or "partiallySucceeded" => CheckState.Passed,
                "failed" or "error" => CheckState.Failed,
                _ => CheckState.Pending,
            }, s.Latest.StrOrNull("targetUrl"), s.Latest.StrOrNull("description")))
            .ToList();

        // A status without an iteration belongs to the whole pull request; then its time decides.
        bool IsCurrent(JsonNode status) => current is not null
            && (status.Int("iterationId") is > 0 and var iteration ? iteration == current.Int("id") : status.Time("creationDate") >= current.Time("createdDate"));
    }

    /// <summary>Not read here: SpecSmelter waits as long as for a repository it does not know.</summary>
    public Task<ExpectedChecks> GetExpectedChecksAsync(string branch, DateTimeOffset mergedBefore, CancellationToken cancellationToken) => Task.FromResult(ExpectedChecks.None);

    public async Task<IReadOnlyList<CheckInfo>> GetCommitChecksAsync(string branch, string commit, CancellationToken cancellationToken)
    {
        var repo = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}?api-version={ApiVersion}", null, cancellationToken);
        var url = $"{_projectApi}/build/builds?repositoryId={repo.Str("id")}&repositoryType=TfsGit&branchName={Uri.EscapeDataString("refs/heads/" + branch)}&queryOrder=queueTimeDescending&$top=100&api-version={ApiVersion}";
        var builds = await _rest.SendAsync(HttpMethod.Get, url, null, cancellationToken);
        return (builds?["value"]).Items()
            .Where(b => string.Equals(b.Str("sourceVersion"), commit, StringComparison.OrdinalIgnoreCase))
            .GroupBy(b => b["definition"].Int("id"))
            .Select(g => g.OrderByDescending(b => b.Int("id")).First())
            .Select(b => new CheckInfo(
                $"build:{b.Int("id")}",
                b["definition"].Str("name"),
                b.Str("status") != "completed" ? CheckState.Pending : b.Str("result") switch
                {
                    "succeeded" => CheckState.Passed,
                    "canceled" => CheckState.Stopped,
                    _ => CheckState.Failed,
                },
                b["_links"]?["web"].StrOrNull("href")))
            .ToList();
    }

    public async Task<string?> GetCheckLogAsync(CheckInfo check, CancellationToken cancellationToken)
    {
        var parts = check.Id.Split(':', 2);
        if (parts[0] != "build")
        {
            return check.Summary;
        }

        var timeline = await _rest.SendAsync(HttpMethod.Get, $"{_projectApi}/build/builds/{parts[1]}/timeline?api-version={ApiVersion}", null, cancellationToken, allowNotFound: true);
        var failed = (timeline?["records"]).Items().FirstOrDefault(r => r.Str("type") == "Task" && r.Str("result") == "failed" && r["log"].Int("id") > 0);
        if (failed is null)
        {
            return check.Summary;
        }

        var log = await _rest.SendAsync(HttpMethod.Get, $"{_projectApi}/build/builds/{parts[1]}/logs/{failed["log"].Int("id")}?api-version={ApiVersion}", null, cancellationToken, allowNotFound: true);
        var lines = (log?["value"]).Items().Select(l => l.ToString());
        return $"{failed.Str("name")}\n{string.Join('\n', lines)}";
    }

    public async Task<MergeOutcome> MergePullRequestAsync(PullRequestInfo pullRequest, string commit, string method, CancellationToken cancellationToken)
    {
        // Azure Repos refuses the completion when lastMergeSourceCommit is not the newest commit.
        // bypassPolicy stays false: the branch policies decide.
        var body = new JsonObject
        {
            ["status"] = "completed",
            ["lastMergeSourceCommit"] = new JsonObject { ["commitId"] = commit },
            ["completionOptions"] = new JsonObject
            {
                ["mergeStrategy"] = method switch { "merge" => "noFastForward", "rebase" => "rebase", _ => "squash" },
                ["bypassPolicy"] = false,
                ["deleteSourceBranch"] = false,
                ["transitionWorkItems"] = true,
            },
        };
        var (status, answer, _) = await _rest.SendRawAsync(new HttpMethod("PATCH"), $"{_repoApi}/pullrequests/{pullRequest.Number}?api-version={ApiVersion}", body, cancellationToken, throwOnError: false);
        if ((int)status >= 300)
        {
            return MergeOutcome.Refused((int)status, answer.StrOrNull("message"));
        }

        // The server completes in the background; the next poll sees the result.
        return new MergeOutcome(Merged: answer.Str("status") == "completed", Accepted: true);
    }

    public async Task<string?> CurrentUserAsync(CancellationToken cancellationToken)
    {
        var data = await _rest.SendAsync(HttpMethod.Get, $"{_organization}/_apis/connectionData?api-version=7.1-preview.1", null, cancellationToken);
        return data?["authenticatedUser"]?["properties"]?["Account"].StrOrNull("$value");
    }

    public async Task<string> VerifyAsync(CancellationToken cancellationToken)
    {
        var repo = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}?api-version={ApiVersion}", null, cancellationToken, allowNotFound: true);
        return repo.Str("id").Length > 0
            ? $"{repo.Str("name")} reachable"
            : throw new TrackerException($"Azure Repos does not show {_webBase} to this token. Check the name and the token's 'Code' permission.");
    }

    private static string Person(JsonNode? identity) =>
        identity.Str("uniqueName") is { Length: > 0 } unique ? unique : identity.Str("displayName");

    private PullRequestInfo ToInfo(JsonNode pr, string branch)
    {
        var id = pr.Int("pullRequestId");
        return new PullRequestInfo(id.ToString(CultureInfo.InvariantCulture), id, $"{_webBase}/pullrequest/{id}", branch);
    }
}
