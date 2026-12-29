using System.Globalization;
using System.Text.Json.Nodes;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Core.Trackers;

/// <summary>
/// GitHub Issues as the tracker. Signals are labels; the spec is the parent issue, its tickets are the
/// sub-issues. A ticket that a person releases by itself may also name its spec in the body ("Parent: #12").
/// Predecessors come from issue dependencies or "Blocked by #3".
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
        }, asksForChanges: true);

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

        // They do not depend on each other, and a pull request that waits for its merge waits for this answer too.
        var parent = GetParentAsync(id, body, cancellationToken);
        var predecessors = GetPredecessorsAsync(id, body, cancellationToken);
        var ready = FindSignalSetterAsync(id, _signals.Ready, cancellationToken);
        await Task.WhenAll(parent, predecessors, ready);

        return ToLightItem(issue) with
        {
            Description = body,
            Parent = await parent,
            Predecessors = await predecessors,
            ReadySetBy = (await ready)?.By,
            ReadySetAt = (await ready)?.At,
        };
    }

    public async Task<IReadOnlyList<ChildItem>> GetChildrenAsync(string id, CancellationToken cancellationToken)
    {
        // GitHub allows 100 sub-issues per issue. They may belong to other repositories.
        var children = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}/issues/{id}/sub_issues?per_page=100", null, cancellationToken, allowNotFound: true);
        return children.Items()
            .Select(c => new ChildItem(
                c.Int("number").ToString(CultureInfo.InvariantCulture),
                c.Str("title"),
                c.Str("state") == "closed",
                IsTicket: string.Equals(c.Str("repository_url"), _repoApi, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    private const string TextChangesQuery = """
        query($owner: String!, $name: String!, $number: Int!) {
          repository(owner: $owner, name: $name) {
            issue(number: $number) {
              createdAt authorAssociation
              author { __typename login }
              userContentEdits(first: 100) { nodes { editedAt editor { __typename login } } }
              timelineItems(last: 100, itemTypes: [RENAMED_TITLE_EVENT]) { nodes { ... on RenamedTitleEvent { createdAt actor { __typename login } } } }
            }
          }
        }
        """;

    public async Task<IReadOnlyList<TextChange>> GetTextChangesAsync(string id, CancellationToken cancellationToken)
    {
        var variables = new JsonObject { ["owner"] = _options.Owner, ["name"] = _options.Repo, ["number"] = int.Parse(id, CultureInfo.InvariantCulture) };
        var result = await _rest.GraphQlAsync(GitHubBoardMirror.GraphQlUrl(_options.ApiUrl), TextChangesQuery, variables, $"Reading the edits of issue #{id}", cancellationToken);
        var issue = result?["data"]?["repository"]?["issue"] ?? throw new TrackerException($"Issue #{id} not found.");

        // The author may always edit the issue. Everybody else needs rights on the repository for it.
        var author = Login(issue["author"]);
        var authorHasAccess = HasAccess(issue.Str("authorAssociation"));
        return
        [
            Change(author, issue.Time("createdAt")),
            .. (issue["userContentEdits"]?["nodes"]).Items().Select(e => Change(Login(e["editor"]), e.Time("editedAt"))),
            .. (issue["timelineItems"]?["nodes"]).Items().Select(e => Change(Login(e["actor"]), e.Time("createdAt"))),
        ];

        TextChange Change(string by, DateTimeOffset at) =>
            new(by, at, by.Length > 0 && (by != author || authorHasAccess));

        // The REST API, and so authorizedUsers, writes the name of an app with this suffix.
        static string Login(JsonNode? actor) => actor.Str("login") + (actor.Str("__typename") == "Bot" ? "[bot]" : "");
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
                return new TrackerComment(c["id"]?.ToString() ?? "", c["user"].Str("login"), text, created, TrackerText.IsFactoryComment(text), HasAccess(c.Str("author_association")));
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
            IsDone = issue.Str("state") == "closed",
            CommitReference = $"#{number}",
        };
    }

    private static List<string> Labels(JsonNode issue) =>
        issue["labels"].Items().Select(l => l is JsonValue v ? v.ToString() : l.Str("name")).Where(l => l.Length > 0).ToList();

    private async Task<WorkItemParent?> GetParentAsync(string id, string body, CancellationToken cancellationToken)
    {
        // Sub-issues API first, then a reference in the body.
        var parent = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}/issues/{id}/parent", null, cancellationToken, allowNotFound: true);
        var isLinked = parent is not null && parent.Int("number") != 0;
        if (parent is null || !isLinked)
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
            Labels(parent))
        {
            IsLinked = isLinked,
        };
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

    public async Task<IReadOnlyList<string>> MissingSignalsAsync(bool create, CancellationToken cancellationToken)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var page = 1; page <= 10; page++)
        {
            var labels = (await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}/labels?per_page=100&page={page}", null, cancellationToken)).Items().ToList();
            existing.UnionWith(labels.Select(l => l.Str("name")));
            if (labels.Count < 100)
            {
                break;
            }
        }

        var missing = SignalLabels().Where(l => !existing.Contains(l.Name)).ToList();
        if (create)
        {
            foreach (var (name, color, description) in missing)
            {
                var body = new JsonObject { ["name"] = name, ["color"] = color, ["description"] = description };
                await _rest.SendAsync(HttpMethod.Post, $"{_repoApi}/labels", body, cancellationToken);
            }
        }

        return missing.Select(l => l.Name).ToList();
    }

    private (string Name, string Color, string Description)[] SignalLabels() =>
    [
        (_signals.Ready, "0e8a16", "Person: the factory may start this spec with its sub-issues, or this ticket"),
        (_signals.SpecApproved, "0e8a16", "Person: this spec is approved, if the project asks for it"),
        (_signals.AutoMerge, "0e8a16", "Person: may be merged automatically when every rule passes"),
        (_signals.Hold, "b60205", "Person: never merge this automatically"),
        (_signals.AcceptFindings, "0e8a16", "Person: go on although the reviews refused this change"),
        (_signals.Claimed, "c5def5", "SpecSmelter: preparing the run"),
        (_signals.Running, "c5def5", "SpecSmelter: an agent is at work"),
        (_signals.Review, "c5def5", "SpecSmelter: independent review"),
        (_signals.Published, "c5def5", "SpecSmelter: the pull request is ready"),
        (_signals.NeedsInfo, "fbca04", "SpecSmelter: the ticket is not ready, see the comment"),
        (_signals.NeedsHuman, "fbca04", "SpecSmelter: a person is needed, see the comment"),
    ];

    /// <summary>People who belong to the repository or its organization, as opposed to passers-by.</summary>
    internal static bool HasAccess(string association) => association is "OWNER" or "MEMBER" or "COLLABORATOR";

    public async Task<SignalSetter?> FindSignalSetterAsync(string id, string signal, CancellationToken cancellationToken)
    {
        SignalSetter? setter = null;
        for (var page = 1; page <= 10; page++)
        {
            var events = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}/issues/{id}/events?per_page=100&page={page}", null, cancellationToken, allowNotFound: true);
            var list = events.Items().ToList();
            foreach (var e in list)
            {
                if (e.Str("event") == "labeled" && string.Equals(e["label"].Str("name"), signal, StringComparison.OrdinalIgnoreCase))
                {
                    setter = new SignalSetter(e["actor"].Str("login"), e.Time("created_at"));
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
    private readonly string _repoApi;
    private readonly string _userApi;
    private readonly string _graphQlUrl;
    private readonly string _ownerRepo;

    public GitHubHost(string ownerRepo, GitHubTrackerOptions options, HttpClient http, ICredentialProvider credentials)
    {
        _ownerRepo = ownerRepo;
        _credentials = credentials;
        _rest = GitHubTracker.CreateClient(http, credentials);
        _repoApi = $"{options.ApiUrl.TrimEnd('/')}/repos/{ownerRepo}";
        _userApi = $"{options.ApiUrl.TrimEnd('/')}/user";
        _graphQlUrl = GitHubBoardMirror.GraphQlUrl(options.ApiUrl);
        PushUrl = $"{options.WebUrl.TrimEnd('/')}/{ownerRepo}.git";
    }

    public string Kind => RepositoryKinds.GitHub;

    public string PushUrl { get; }

    public bool IsNearLimit(DateTimeOffset now) => _rest.IsNearLimit(now);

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

        await GraphQlAsync(
            "mutation($id: ID!) { markPullRequestReadyForReview(input: { pullRequestId: $id }) { pullRequest { isDraft } } }",
            new JsonObject { ["id"] = pr.Str("node_id") },
            $"Marking pull request #{pullRequest.Number} ready",
            cancellationToken);
    }

    public async Task<PullRequestDetails> GetPullRequestAsync(PullRequestInfo pullRequest, CancellationToken cancellationToken)
    {
        var parts = _ownerRepo.Split('/', 2);
        var result = await GraphQlAsync(
            PullRequestQuery,
            new JsonObject { ["owner"] = parts[0], ["name"] = parts[^1], ["number"] = pullRequest.Number },
            $"Reading pull request #{pullRequest.Number}",
            cancellationToken);
        var details = ParsePullRequest(result?["data"]?["repository"]?["pullRequest"]);
        if (details.Status is not (PullRequestStatus.Open or PullRequestStatus.Draft))
        {
            return details;
        }

        var (checks, problem, _) = await ChecksAsync(details.HeadCommit, cancellationToken);
        var mergeState = (result?["data"]?["repository"]?["pullRequest"]).Str("mergeStateStatus");
        return details with { Checks = WithUnseen(checks, mergeState), ChecksProblem = problem, SummaryPending = mergeState is "UNKNOWN" or "" };
    }

    /// <summary>
    /// Fine-grained tokens cannot read the checks of other apps, but GitHub's own summary of the pull
    /// request covers them. When everything SpecSmelter sees is green and the summary is not, a check is
    /// running or red that it cannot see. A summary that is not there yet says nothing about checks, see
    /// <see cref="PullRequestDetails.SummaryPending"/>. Public for tests.
    /// </summary>
    public static IReadOnlyList<CheckInfo> WithUnseen(IReadOnlyList<CheckInfo> checks, string mergeState) =>
        mergeState != "UNSTABLE" || checks.Any(c => c.State is not (CheckState.Passed or CheckState.Skipped))
            ? checks
            : [.. checks, new CheckInfo("unseen", UnseenCheck, CheckState.Pending)];

    public const string UnseenCheck = "a check that is running or red, but not readable with this token";

    /// <summary>Maps the GraphQL answer. Public for tests.</summary>
    public static PullRequestDetails ParsePullRequest(JsonNode? pr)
    {
        if (pr is null)
        {
            return new PullRequestDetails { Status = PullRequestStatus.Unknown };
        }

        var feedback = new List<PullRequestFeedback>();
        foreach (var review in Nodes(pr, "reviews"))
        {
            var asksForChanges = review.Str("state") == "CHANGES_REQUESTED";
            if (asksForChanges || review.Str("body").Trim().Length > 0)
            {
                Add(review, "submittedAt", asksForChanges ? FeedbackKind.ChangeRequest : FeedbackKind.Comment);
            }
        }

        foreach (var comment in Nodes(pr, "comments"))
        {
            Add(comment, "createdAt", FeedbackKind.Comment);
        }

        var threads = Nodes(pr, "reviewThreads").ToList();
        foreach (var thread in threads.Where(t => !t.Bool("isResolved")))
        {
            foreach (var comment in Nodes(thread, "comments"))
            {
                Add(comment, "createdAt", FeedbackKind.ReviewComment, thread.StrOrNull("path"), thread.Int("line") is > 0 and var line ? line : null);
            }
        }

        // The query reads the newest 100 threads; older ones that it did not see count as open.
        var unseen = Math.Max(0, pr["reviewThreads"].Int("totalCount") - threads.Count);
        return new PullRequestDetails
        {
            Status = pr.Str("state") switch
            {
                "MERGED" => PullRequestStatus.Merged,
                "CLOSED" => PullRequestStatus.Closed,
                "OPEN" => pr.Bool("isDraft") ? PullRequestStatus.Draft : PullRequestStatus.Open,
                _ => PullRequestStatus.Unknown,
            },
            HeadCommit = pr.Str("headRefOid"),
            MergeCommit = pr["mergeCommit"].StrOrNull("oid"),
            HasConflicts = pr.Str("mergeable") switch { "CONFLICTING" => true, "MERGEABLE" => false, _ => null },
            Labels = Nodes(pr, "labels").Select(l => l.Str("name")).ToList(),
            Feedback = feedback.OrderBy(f => f.CreatedAt).ToList(),
            OpenThreads = unseen + threads.Count(t => !t.Bool("isResolved")),
            ChangesRequestedBy = Nodes(pr, "latestOpinionatedReviews").Where(r => r.Str("state") == "CHANGES_REQUESTED").Select(r => r["author"].Str("login")).ToList(),
            ApprovalMissing = pr.Str("reviewDecision") == "REVIEW_REQUIRED",
        };

        void Add(JsonNode node, string time, FeedbackKind kind, string? file = null, int? line = null)
        {
            var text = node.Str("body");
            if (text.Trim().Length == 0)
            {
                text = "(asks for changes; see the comments on the code)";
            }

            if (!TrackerText.IsFactoryComment(text))
            {
                feedback.Add(new PullRequestFeedback(node["author"].Str("login"), text, node.Time(time), kind, file, line, GitHubTracker.HasAccess(node.Str("authorAssociation"))));
            }
        }

        static IEnumerable<JsonNode> Nodes(JsonNode node, string property) => node[property]?["nodes"].Items() ?? [];
    }

    public async Task<IReadOnlyList<CheckInfo>> GetCommitChecksAsync(string branch, string commit, CancellationToken cancellationToken)
    {
        var (checks, problem, _) = await ChecksAsync(commit, cancellationToken);
        return problem is null ? checks : throw new TrackerException(problem);
    }

    /// <summary>Workflows can run for some files only, so one merged pull request may not show all of them.</summary>
    private const int MergedToLookAt = 3;

    public async Task<ExpectedChecks> GetExpectedChecksAsync(string branch, DateTimeOffset mergedBefore, CancellationToken cancellationToken)
    {
        var closed = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}/pulls?state=closed&base={Uri.EscapeDataString(branch)}&sort=updated&direction=desc&per_page=30", null, cancellationToken);
        var merged = closed.Items()
            .Where(p => p.StrOrNull("merged_at") is not null && p.Time("merged_at") < mergedBefore)
            .OrderByDescending(p => p.Time("merged_at"))
            .Take(MergedToLookAt)
            .ToList();
        var required = RequiredChecksAsync(branch, cancellationToken);
        var onHeads = Task.WhenAll(merged.Select(p => NamesAsync(p["head"].Str("sha"))));
        var onMerges = Task.WhenAll(merged.Select(p => NamesAsync(p.Str("merge_commit_sha"))));
        await Task.WhenAll(required, onHeads, onMerges);
        return new ExpectedChecks(await required, Together(await onHeads), Together(await onMerges), merged.Count);

        static List<string> Together(IEnumerable<string>[] names) => names.Aggregate(new List<string>(), (all, next) => ExpectedChecks.Union(all, next));

        async Task<IEnumerable<string>> NamesAsync(string commit) =>
            (await GetCommitChecksAsync(branch, commit, cancellationToken)).Select(c => c.Name);
    }

    /// <summary>
    /// The required checks of rulesets and of classic branch protection. Both need no permission beyond
    /// reading the repository. They name check runs; a token that sees only workflow runs cannot compare
    /// them, and then GitHub alone refuses a merge that is too early.
    /// </summary>
    private async Task<IReadOnlyList<string>> RequiredChecksAsync(string branch, CancellationToken cancellationToken)
    {
        var name = Uri.EscapeDataString(branch);
        var (_, rules, _) = await _rest.SendRawAsync(HttpMethod.Get, $"{_repoApi}/rules/branches/{name}?per_page=100", null, cancellationToken, throwOnError: false);
        var (_, protection, _) = await _rest.SendRawAsync(HttpMethod.Get, $"{_repoApi}/branches/{name}", null, cancellationToken, throwOnError: false);
        var required = (rules as JsonArray).Items()
            .Where(r => r.Str("type") == "required_status_checks")
            .SelectMany(r => (r["parameters"]?["required_status_checks"]).Items().Select(c => c.Str("context")))
            .Concat((protection?["protection"]?["required_status_checks"]?["checks"]).Items().Select(c => c.Str("context")))
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return required.Count > 0 && (await ChecksAsync(name, cancellationToken)).Readable ? required : [];
    }

    /// <summary>
    /// Reads check runs, workflow runs of GitHub Actions and commit statuses. Fine-grained tokens cannot
    /// read check runs; then the workflow runs stand for them. Otherwise only unfinished workflow runs
    /// matter: a job that waits for another job has no check run yet.
    /// </summary>
    private async Task<(IReadOnlyList<CheckInfo> Checks, string? Problem, bool Readable)> ChecksAsync(string commit, CancellationToken cancellationToken)
    {
        var checks = new List<CheckInfo>();
        string? problem = null;

        var askForChecks = _rest.SendRawAsync(HttpMethod.Get, $"{_repoApi}/commits/{commit}/check-runs?filter=latest&per_page=100", null, cancellationToken, throwOnError: false);
        var askForRuns = _rest.SendRawAsync(HttpMethod.Get, $"{_repoApi}/actions/runs?head_sha={commit}&per_page=100", null, cancellationToken, throwOnError: false);
        var askForStatuses = _rest.SendRawAsync(HttpMethod.Get, $"{_repoApi}/commits/{commit}/status?per_page=100", null, cancellationToken, throwOnError: false);
        await Task.WhenAll(askForChecks, askForRuns, askForStatuses);

        var (status, body, _) = await askForChecks;
        if (IsSuccess(status))
        {
            checks.AddRange((body?["check_runs"]).Items().Select(c => new CheckInfo(
                (c["app"].Str("slug") == "github-actions" ? "job:" : "check:") + c["id"],
                c.Str("name"),
                State(c.Str("status"), c.Str("conclusion")),
                c.StrOrNull("html_url"),
                c["output"].StrOrNull("summary") ?? c["output"].StrOrNull("title"))));
            if ((body?["total_count"] is JsonValue total && total.TryGetValue<int>(out var count) ? count : 0) > 100)
            {
                problem = "The commit has more than 100 checks; SpecSmelter reads only the first 100.";
            }
        }
        else if (status is not (System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Unauthorized))
        {
            // No missing permission but an outage or a rate limit: the next poll asks again.
            throw new TrackerException($"GitHub did not return the checks of commit {commit} ({(int)status}).");
        }

        var readable = IsSuccess(status);
        var (runStatus, runs, _) = await askForRuns;
        if (IsSuccess(runStatus))
        {
            checks.AddRange((runs?["workflow_runs"]).Items()
                .GroupBy(r => (r["workflow_id"]?.ToString(), r.Str("event")))
                .Select(g => g.OrderByDescending(r => r.Int("run_number")).First())
                .Select(r => new CheckInfo("run:" + r["id"], r.Str("name"), State(r.Str("status"), r.Str("conclusion")), r.StrOrNull("html_url")))
                .Where(r => !readable || r.State == CheckState.Pending));
        }
        else if (!readable)
        {
            problem = $"SpecSmelter cannot read the CI result ({(int)status}). Give the token 'Actions: read' and 'Commit statuses: read'.";
        }

        var (combinedStatus, combined, _) = await askForStatuses;
        if (IsSuccess(combinedStatus))
        {
            checks.AddRange((combined?["statuses"]).Items().Select(s => new CheckInfo(
                "status:" + s["id"],
                s.Str("context"),
                s.Str("state") switch { "success" => CheckState.Passed, "pending" => CheckState.Pending, _ => CheckState.Failed },
                s.StrOrNull("target_url"),
                s.StrOrNull("description"))));
        }
        else
        {
            problem ??= $"SpecSmelter cannot read the commit statuses ({(int)combinedStatus}). Give the token 'Commit statuses: read'.";
        }

        return (checks, problem, readable);

        static bool IsSuccess(System.Net.HttpStatusCode code) => (int)code is >= 200 and < 300;

        static CheckState State(string status, string conclusion) => status != "completed"
            ? CheckState.Pending
            : conclusion switch
            {
                "success" => CheckState.Passed,
                "neutral" or "skipped" => CheckState.Skipped,
                "cancelled" or "stale" or "action_required" => CheckState.Stopped,
                _ => CheckState.Failed,
            };
    }

    public async Task<string?> GetCheckLogAsync(CheckInfo check, CancellationToken cancellationToken)
    {
        var parts = check.Id.Split(':', 2);
        var job = parts[0] == "job" ? parts[1] : null;
        if (parts[0] == "run")
        {
            var (status, jobs, _) = await _rest.SendRawAsync(HttpMethod.Get, $"{_repoApi}/actions/runs/{parts[1]}/jobs?filter=latest&per_page=100", null, cancellationToken, throwOnError: false);
            job = (int)status < 300 ? (jobs?["jobs"]).Items().FirstOrDefault(j => j.Str("conclusion") == "failure")?["id"]?.ToString() : null;
        }

        return (job is null ? null : await _rest.GetTextAsync($"{_repoApi}/actions/jobs/{job}/logs", cancellationToken)) ?? check.Summary;
    }

    public async Task<MergeOutcome> MergePullRequestAsync(PullRequestInfo pullRequest, string commit, string method, CancellationToken cancellationToken)
    {
        // 'sha' makes GitHub refuse the merge when someone pushed in the meantime.
        var body = new JsonObject { ["sha"] = commit, ["merge_method"] = method };
        var (status, answer, _) = await _rest.SendRawAsync(HttpMethod.Put, $"{_repoApi}/pulls/{pullRequest.Number}/merge", body, cancellationToken, throwOnError: false);
        return (int)status < 300 && answer.Bool("merged")
            ? new MergeOutcome(Merged: true, Accepted: true) { MergeCommit = answer.StrOrNull("sha") }
            : MergeOutcome.Refused((int)status, answer.StrOrNull("message"));
    }

    public async Task<string?> CurrentUserAsync(CancellationToken cancellationToken) =>
        (await _rest.SendAsync(HttpMethod.Get, _userApi, null, cancellationToken)).StrOrNull("login");

    public async Task<string> VerifyAsync(CancellationToken cancellationToken)
    {
        var repo = await _rest.SendAsync(HttpMethod.Get, _repoApi, null, cancellationToken, allowNotFound: true)
            ?? throw new TrackerException($"GitHub does not show {_ownerRepo} to this token. Check the name and the token's repository access.");
        return repo["permissions"] is { } permissions && !permissions.Bool("push")
            ? throw new TrackerException($"The token may read {_ownerRepo} but not push to it.")
            : $"{_ownerRepo} reachable, push allowed";
    }

    private Task<JsonNode?> GraphQlAsync(string query, JsonObject variables, string what, CancellationToken cancellationToken) =>
        _rest.GraphQlAsync(_graphQlUrl, query, variables, what, cancellationToken);

    private const string PullRequestQuery = """
        query($owner: String!, $name: String!, $number: Int!) {
          repository(owner: $owner, name: $name) {
            pullRequest(number: $number) {
              state isDraft mergeable mergeStateStatus reviewDecision headRefOid
              mergeCommit { oid }
              labels(first: 50) { nodes { name } }
              latestOpinionatedReviews(first: 50) { nodes { state author { login } } }
              reviews(last: 50) { nodes { state body submittedAt author { login } authorAssociation } }
              comments(last: 50) { nodes { body createdAt author { login } authorAssociation } }
              reviewThreads(last: 100) {
                totalCount
                nodes { isResolved path line comments(last: 20) { nodes { body createdAt author { login } authorAssociation } } }
              }
            }
          }
        }
        """;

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

    public async Task<string?> CommentOnPullRequestAsync(PullRequestInfo pullRequest, string markdown, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["body"] = $"{TrackerText.HiddenMarker}\n{markdown}" };
        var comment = await _rest.SendAsync(HttpMethod.Post, $"{_repoApi}/issues/{pullRequest.Number}/comments", body, cancellationToken);
        return comment.StrOrNull("html_url");
    }

    private static PullRequestInfo ToInfo(JsonNode pr, string branch) =>
        new(pr["id"]?.ToString() ?? "", pr.Int("number"), pr.Str("html_url"), branch);
}
