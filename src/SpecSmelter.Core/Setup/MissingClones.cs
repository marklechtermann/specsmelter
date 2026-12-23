using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Core.Setup;

/// <summary>
/// Clones what the config names by URL but this machine does not have yet. So the same config file
/// works on a laptop and on a fresh server.
/// </summary>
public static class MissingClones
{
    public static IReadOnlyList<ProjectOptions> Of(FactoryConfig config) =>
        config.Projects.Where(p => p.Enabled && !string.IsNullOrWhiteSpace(p.Repository.Url) && !Directory.Exists(p.Repository.LocalPath)).ToList();

    public static async Task CloneAsync(ProjectOptions project, Git git, ICredentialProvider credentials, CancellationToken cancellationToken)
    {
        var url = project.Repository.Url!;
        AccessToken? token = null;
        try
        {
            // Only hosts that the token belongs to get it; everything else is up to git.
            token = RemoteUrl.Parse(url)?.TrackerKind switch
            {
                TrackerKinds.GitHub => await credentials.GetGitHubTokenAsync(cancellationToken),
                TrackerKinds.AzureDevOps => await credentials.GetAzureDevOpsTokenAsync(cancellationToken),
                _ => null,
            };
        }
        catch (CredentialException)
        {
            // Public repositories and git's own credential helpers work without.
        }

        await git.CloneAsync(url, project.Repository.LocalPath, token, cancellationToken);
    }
}
