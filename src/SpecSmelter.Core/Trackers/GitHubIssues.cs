using System.Globalization;
using System.Text.Json.Nodes;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Core.Trackers;

public sealed record CreatedIssue(string Number, string Url);

/// <summary>
/// Writes issues for a person who asked for it on the command line, with that person's login. It is
/// not part of <see cref="ITracker"/>, because the engine creates no work and sets no inbound signal.
/// </summary>
public sealed class GitHubIssues(GitHubTrackerOptions options, HttpClient http, ICredentialProvider credentials)
{
    private readonly RestClient _rest = GitHubTracker.CreateClient(http, credentials);
    private readonly string _issues = $"{options.ApiUrl.TrimEnd('/')}/repos/{options.Owner}/{options.Repo}/issues";

    /// <summary>The numbers of open issues with exactly one of these titles, among the 100 newest.</summary>
    public async Task<IReadOnlyList<string>> FindOpenAsync(IReadOnlyCollection<string> titles, CancellationToken cancellationToken)
    {
        var issues = await _rest.SendAsync(HttpMethod.Get, $"{_issues}?state=open&per_page=100", null, cancellationToken);
        return issues.Items()
            .Where(i => i["pull_request"] is null && titles.Contains(i.Str("title"), StringComparer.Ordinal))
            .Select(i => i.Int("number").ToString(CultureInfo.InvariantCulture))
            .ToList();
    }

    public async Task<CreatedIssue> CreateAsync(string title, string body, CancellationToken cancellationToken)
    {
        var issue = await _rest.SendAsync(HttpMethod.Post, _issues, new JsonObject { ["title"] = title, ["body"] = body }, cancellationToken);
        return issue.Int("number") is > 0 and var number
            ? new CreatedIssue(number.ToString(CultureInfo.InvariantCulture), issue.Str("html_url"))
            : throw new TrackerException($"GitHub did not say which issue it created for \"{title}\".");
    }

    public Task AddLabelAsync(CreatedIssue issue, string label, CancellationToken cancellationToken) =>
        _rest.SendAsync(HttpMethod.Post, $"{_issues}/{issue.Number}/labels", new JsonObject { ["labels"] = new JsonArray(JsonValue.Create(label)) }, cancellationToken);
}
