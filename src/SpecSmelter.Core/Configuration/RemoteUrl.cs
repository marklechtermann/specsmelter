using System.Text.RegularExpressions;

namespace SpecSmelter.Core.Configuration;

/// <summary>What a git remote URL says about the host: GitHub owner and repository, or Azure DevOps organization, project and repository.</summary>
public sealed partial record RemoteUrl(string TrackerKind, string Owner, string Project, string Repository)
{
    /// <summary>A short name for the project, from the repository.</summary>
    public string Name => NameRegex().Replace(Repository, "-").Trim('-');

    public string OrganizationUrl => $"https://dev.azure.com/{Owner}";

    /// <summary>The HTTPS address to clone from.</summary>
    public string CloneUrl => TrackerKind == TrackerKinds.GitHub
        ? $"https://github.com/{Owner}/{Repository}.git"
        : $"{OrganizationUrl}/{Uri.EscapeDataString(Project)}/_git/{Uri.EscapeDataString(Repository)}";

    /// <summary>True when the project works on this repository, however its entry is written.</summary>
    public bool IsRepositoryOf(ProjectOptions project) =>
        SameAs(Parse(project.Repository.Url))
        || (TrackerKind == TrackerKinds.GitHub
            ? project.Repository.Kind == RepositoryKinds.GitHub && Same(project.Repository.Name, $"{Owner}/{Repository}") && Same(project.Tracker.GitHub.WebUrl.TrimEnd('/'), "https://github.com")
            : project.Repository.Kind == RepositoryKinds.AzureRepos && Same(project.Repository.Name, Repository)
                && Same(project.Tracker.AzureDevOps.OrganizationUrl.TrimEnd('/'), OrganizationUrl) && Same(project.Tracker.AzureDevOps.Project, Project));

    private bool SameAs(RemoteUrl? other) =>
        other is not null && TrackerKind == other.TrackerKind && Same(Owner, other.Owner) && Same(Project, other.Project) && Same(Repository, other.Repository);

    /// <summary>Both hosts ignore the case of names.</summary>
    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>A URL for messages, without the login that some remotes carry.</summary>
    public static string WithoutLogin(string url) => LoginRegex().Replace(url, "$1");

    /// <summary>Understands HTTPS and SSH URLs of github.com and Azure DevOps. Null for every other host.</summary>
    public static RemoteUrl? Parse(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        url = url.Trim();
        var match = GitHubRegex().Match(url);
        if (match.Success)
        {
            return new RemoteUrl(TrackerKinds.GitHub, match.Groups["owner"].Value, "", match.Groups["repo"].Value);
        }

        match = AzureRegex().Match(url);
        if (!match.Success)
        {
            match = AzureSshRegex().Match(url);
        }

        if (!match.Success)
        {
            match = VisualStudioRegex().Match(url);
        }

        if (!match.Success)
        {
            return null;
        }

        var repository = Uri.UnescapeDataString(match.Groups["repo"].Value);
        var project = match.Groups["project"].Success ? Uri.UnescapeDataString(match.Groups["project"].Value) : repository;
        return new RemoteUrl(TrackerKinds.AzureDevOps, match.Groups["org"].Value, project, repository);
    }

    [GeneratedRegex(@"^(?:https://(?:[^@/]+@)?github\.com/|(?:ssh://)?git@github\.com[:/])(?<owner>[A-Za-z0-9-]+)/(?<repo>[A-Za-z0-9._-]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubRegex();

    [GeneratedRegex(@"^https://(?:[^@/]+@)?dev\.azure\.com/(?<org>[^/]+)/(?:(?<project>[^/]+)/)?_git/(?<repo>[^/?]+?)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex AzureRegex();

    [GeneratedRegex(@"^(?:ssh://)?git@ssh\.dev\.azure\.com[:/]v3/(?<org>[^/]+)/(?<project>[^/]+)/(?<repo>[^/]+?)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex AzureSshRegex();

    [GeneratedRegex(@"^https://(?:[^@/]+@)?(?<org>[A-Za-z0-9-]+)\.visualstudio\.com/(?:DefaultCollection/)?(?:(?<project>[^/]+)/)?_git/(?<repo>[^/?]+?)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex VisualStudioRegex();

    [GeneratedRegex(@"^(https?://)[^@/]+@", RegexOptions.IgnoreCase)]
    private static partial Regex LoginRegex();

    [GeneratedRegex("[^A-Za-z0-9._-]+")]
    private static partial Regex NameRegex();
}
