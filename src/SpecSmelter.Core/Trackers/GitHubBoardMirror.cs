using System.Text.Json.Nodes;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Core.Trackers;

/// <summary>
/// Mirrors the factory state onto a GitHub Projects board: adds the issue to the board and sets
/// the status column. Uses the GraphQL API (Projects v2 has no REST API for this).
/// </summary>
public sealed class GitHubBoardMirror : IBoardMirror
{
    private const string BoardQuery = """
        query($owner: String!, $number: Int!, $field: String!) {
          repositoryOwner(login: $owner) {
            ... on User { projectV2(number: $number) { ...board } }
            ... on Organization { projectV2(number: $number) { ...board } }
          }
        }
        fragment board on ProjectV2 {
          id
          title
          url
          field(name: $field) {
            ... on ProjectV2SingleSelectField { id options { id name } }
          }
        }
        """;

    private const string AddItem = """
        mutation($project: ID!, $content: ID!) {
          addProjectV2ItemById(input: { projectId: $project, contentId: $content }) { item { id } }
        }
        """;

    private const string SetColumn = """
        mutation($project: ID!, $item: ID!, $field: ID!, $option: String!) {
          updateProjectV2ItemFieldValue(input: { projectId: $project, itemId: $item, fieldId: $field, value: { singleSelectOptionId: $option } }) {
            projectV2Item { id }
          }
        }
        """;

    private readonly GitHubBoardOptions _board;
    private readonly string _owner;
    private readonly RestClient _rest;
    private readonly string _repoApi;
    private readonly string _graphQlUrl;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private BoardInfo? _info;

    public GitHubBoardMirror(GitHubTrackerOptions tracker, HttpClient http, ICredentialProvider credentials)
    {
        _board = tracker.Board ?? throw new ArgumentException("The tracker has no board configured.", nameof(tracker));
        _owner = string.IsNullOrWhiteSpace(_board.Owner) ? tracker.Owner : _board.Owner;
        _rest = GitHubTracker.CreateClient(http, credentials);
        var apiUrl = tracker.ApiUrl.TrimEnd('/');
        _repoApi = $"{apiUrl}/repos/{tracker.Owner}/{tracker.Repo}";
        _graphQlUrl = GraphQlUrl(apiUrl);
    }

    public string Name => $"{_owner} project #{_board.Project}";

    /// <summary>GitHub.com uses api.github.com/graphql; GitHub Enterprise Server uses /api/graphql next to /api/v3.</summary>
    public static string GraphQlUrl(string apiUrl)
    {
        var url = apiUrl.TrimEnd('/');
        return url.EndsWith("/api/v3", StringComparison.Ordinal) ? url[..^2] + "graphql" : url + "/graphql";
    }

    public async Task SyncAsync(string workItemId, FactoryState state, CancellationToken cancellationToken)
    {
        var column = _board.ColumnFor(state);
        if (column is null)
        {
            return;
        }

        var info = await LoadAsync(force: false, cancellationToken);
        var optionId = info.OptionId(column)
            ?? throw new TrackerException($"The board '{info.Title}' has no column '{column}' in field '{_board.StatusField}'. It has: {string.Join(", ", info.Options.Keys)}.");

        var issue = await _rest.SendAsync(HttpMethod.Get, $"{_repoApi}/issues/{workItemId}", null, cancellationToken);
        var contentId = issue.Str("node_id");
        if (contentId.Length == 0)
        {
            throw new TrackerException($"Issue {workItemId} has no node id.");
        }

        // Adding is idempotent: for an issue already on the board, GitHub returns the existing item.
        var added = await GraphQlAsync(AddItem, new JsonObject { ["project"] = info.ProjectId, ["content"] = contentId }, cancellationToken);
        var itemId = added?["addProjectV2ItemById"]?["item"]?["id"]?.GetValue<string>()
            ?? throw new TrackerException($"Adding issue {workItemId} to the board returned no item.");

        await GraphQlAsync(
            SetColumn,
            new JsonObject { ["project"] = info.ProjectId, ["item"] = itemId, ["field"] = info.FieldId, ["option"] = optionId },
            cancellationToken);
    }

    public async Task<string> VerifyAsync(CancellationToken cancellationToken)
    {
        var info = await LoadAsync(force: true, cancellationToken);
        var missing = _board.Columns.Values
            .Where(c => !string.IsNullOrWhiteSpace(c) && info.OptionId(c) is null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (missing.Count > 0)
        {
            throw new TrackerException(
                $"The board '{info.Title}' has no column {string.Join(", ", missing.Select(m => $"'{m}'"))} in field '{_board.StatusField}'. It has: {string.Join(", ", info.Options.Keys)}.");
        }

        return $"'{info.Title}' ({info.Url}), field '{_board.StatusField}': {string.Join(", ", info.Options.Keys)}";
    }

    private async Task<BoardInfo> LoadAsync(bool force, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (_info is not null && !force)
            {
                return _info;
            }

            var data = await GraphQlAsync(
                BoardQuery,
                new JsonObject { ["owner"] = _owner, ["number"] = _board.Project, ["field"] = _board.StatusField },
                cancellationToken);
            _info = ParseBoard(data, _owner, _board);
            return _info;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Reads the board query result. Public for tests.</summary>
    public static BoardInfo ParseBoard(JsonNode? data, string owner, GitHubBoardOptions board)
    {
        var project = data?["repositoryOwner"]?["projectV2"]
            ?? throw new TrackerException($"Board #{board.Project} of '{owner}' not found, or the token cannot read it.");
        var field = project["field"];
        var fieldId = field?["id"]?.GetValue<string>()
            ?? throw new TrackerException($"The board has no single-select field '{board.StatusField}'.");
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var option in field!["options"].Items())
        {
            options[option.Str("name")] = option.Str("id");
        }

        return new BoardInfo(project.Str("id"), project.Str("title"), project.Str("url"), fieldId, options);
    }

    private async Task<JsonNode?> GraphQlAsync(string query, JsonObject variables, CancellationToken cancellationToken)
    {
        var result = await _rest.SendAsync(HttpMethod.Post, _graphQlUrl, new JsonObject { ["query"] = query, ["variables"] = variables }, cancellationToken);
        if (result?["errors"] is JsonArray { Count: > 0 } errors)
        {
            var messages = string.Join(" ", errors.Select(e => e?["message"]?.GetValue<string>()).Where(m => m is not null));
            var hint = messages.Contains("not accessible", StringComparison.OrdinalIgnoreCase) || messages.Contains("scope", StringComparison.OrdinalIgnoreCase)
                ? " The token needs access to Projects (see README: GitHub Projects board)."
                : "";
            throw new TrackerException($"GitHub Projects: {messages}{hint}");
        }

        return result?["data"];
    }

    public sealed record BoardInfo(string ProjectId, string Title, string Url, string FieldId, IReadOnlyDictionary<string, string> Options)
    {
        public string? OptionId(string column) => Options.TryGetValue(column.Trim(), out var id) ? id : null;
    }
}
