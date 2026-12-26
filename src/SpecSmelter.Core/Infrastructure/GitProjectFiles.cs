using SpecSmelter.Core.Configuration;

namespace SpecSmelter.Core.Infrastructure;

/// <summary>
/// Reads <c>factory.yaml</c> from the base branch on the remote, never from the branch of an agent.
/// Until the file is pushed, the copy in the clone's own folder is used, so a first try works at once.
/// </summary>
public sealed class GitProjectFiles(Git git) : IProjectFiles
{
    public async Task<RepositorySettings?> ReadAsync(string localPath, string remote, string? baseBranch, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(localPath))
        {
            return null;
        }

        var url = await git.RemoteUrlAsync(localPath, remote, cancellationToken);
        var branch = baseBranch ?? await git.DefaultBranchAsync(localPath, remote, cancellationToken);
        var found = await ReadFromAsync(localPath, remote, branch, url, cancellationToken);
        if (baseBranch is not null || NamedBranch(found.Yaml) is not { } named || named == branch)
        {
            return found;
        }

        // The file says that the factory works on another branch. Then that branch has the valid copy.
        var there = await ReadFromAsync(localPath, remote, named, url, cancellationToken);
        return there.Yaml is null ? found
            : NamedBranch(there.Yaml) is { } other && other != named
                ? there with { Yaml = found.Yaml, Source = found.Source, Warning = $"{ProjectFile.FileName} on {remote}/{named} names yet another base branch ({other}); the one from {found.Source} is used." }
                : there;
    }

    private async Task<RepositorySettings> ReadFromAsync(string localPath, string remote, string? branch, string? url, CancellationToken cancellationToken)
    {
        var reference = $"{remote}/{branch ?? "main"}";
        var pushed = await git.ReadFileAsync(localPath, $"refs/remotes/{reference}", ProjectFile.FileName, cancellationToken);
        var file = Path.Combine(localPath, ProjectFile.FileName);
        var local = File.Exists(file) ? await File.ReadAllTextAsync(file, cancellationToken) : null;

        if (pushed is not null)
        {
            // A clone that is only behind is no reason for a warning; the factory never updates its working copy.
            var changed = local is not null && Normalize(local) != Normalize(pushed)
                && await git.HasOwnChangesAsync(localPath, $"refs/remotes/{reference}", ProjectFile.FileName, cancellationToken);
            return new RepositorySettings(pushed, $"{ProjectFile.FileName} on {reference}",
                changed ? $"The copy in {localPath} has changes that are not on {reference}. Commit and push them; until then the factory does not use them." : null, url, branch);
        }

        return local is null
            ? new RepositorySettings(null, null, null, url, branch)
            : new RepositorySettings(local, $"{ProjectFile.FileName} in the working copy",
                $"{ProjectFile.FileName} is not on {reference} yet. Run 'specsmelter init' in your own clone of the repository, read the file, then commit and push it. Until then the factory uses the draft in {localPath}.", url, branch);
    }

    private static string? NamedBranch(string? yaml)
    {
        try
        {
            return yaml is null ? null : ProjectFile.Text(ProjectFile.ParseMapping(yaml, ProjectFile.FileName), ["repository", "baseBranch"]);
        }
        catch (ConfigException)
        {
            // Reported by whoever uses the settings.
            return null;
        }
    }

    private static string Normalize(string text) => text.ReplaceLineEndings("\n").Trim();
}
