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
    private const int PageSize = 100;

    /// <summary>The newest issues come first, so a demo that still runs is found long before this.</summary>
    private const int MaxPages = 20;

    private readonly RestClient _rest = GitHubTracker.CreateClient(http, credentials);
    private readonly string _issues = $"{options.ApiUrl.TrimEnd('/')}/repos/{options.Owner}/{options.Repo}/issues";

    /// <summary>The titles of all open issues, without pull requests.</summary>
    public async Task<IReadOnlyList<string>> OpenTitlesAsync(CancellationToken cancellationToken)
    {
        var titles = new List<string>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var issues = (await _rest.SendAsync(HttpMethod.Get, string.Create(CultureInfo.InvariantCulture, $"{_issues}?state=open&per_page={PageSize}&page={page}"), null, cancellationToken)).Items().ToList();
            titles.AddRange(issues.Where(i => i["pull_request"] is null).Select(i => i.Str("title")));
            if (issues.Count < PageSize)
            {
                break;
            }
        }

        return titles;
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
