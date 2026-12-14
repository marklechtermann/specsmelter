namespace SpecSmelter.Core.Infrastructure;

public interface IGit
{
    Task<ProcessResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken cancellationToken, TimeSpan? timeout = null);

    Task<IReadOnlyList<string>> ChangedFilesAsync(string worktree, string baseRef, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> UncommittedFilesAsync(string worktree, CancellationToken cancellationToken);

    Task<int> CommitsAheadAsync(string worktree, string baseRef, CancellationToken cancellationToken);

    Task FetchAsync(string repository, string remote, CancellationToken cancellationToken);

    Task<string?> RemoteUrlAsync(string repository, string remote, CancellationToken cancellationToken);

    Task PushAsync(string repository, string remoteUrl, string branch, AccessToken? token, CancellationToken cancellationToken);

    Task AddWorktreeAsync(string repository, string path, string branch, string startPoint, CancellationToken cancellationToken);

    Task AddDetachedWorktreeAsync(string repository, string path, string commitish, CancellationToken cancellationToken);

    Task RemoveWorktreeAsync(string repository, string path, CancellationToken cancellationToken);

    /// <summary>Makes sure <c>.specsmelter/</c> is ignored in every worktree of the repository.</summary>
    Task EnsureLocalExcludeAsync(string repository, string pattern, CancellationToken cancellationToken);
}

public sealed class Git(IProcessRunner processes) : IGit
{
    public async Task<ProcessResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        return await processes.RunAsync(
            new ProcessSpec
            {
                FileName = "git",
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                Timeout = timeout ?? TimeSpan.FromMinutes(5),
                Environment = new Dictionary<string, string?> { ["GIT_TERMINAL_PROMPT"] = "0" },
            },
            cancellationToken);
    }

    public async Task<IReadOnlyList<string>> ChangedFilesAsync(string worktree, string baseRef, CancellationToken cancellationToken)
    {
        var result = await RunChecked(worktree, ["diff", "--name-only", $"{baseRef}...HEAD"], cancellationToken);
        return Lines(result.StdOut);
    }

    public async Task<IReadOnlyList<string>> UncommittedFilesAsync(string worktree, CancellationToken cancellationToken)
    {
        var result = await RunChecked(worktree, ["status", "--porcelain", "--untracked-files=all"], cancellationToken);
        return result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r'))
            .Where(line => line.Length > 3)
            .Select(line => line[3..].Trim('"'))
            .Where(path => !path.StartsWith(".specsmelter", StringComparison.Ordinal))
            .ToList();
    }

    public async Task<int> CommitsAheadAsync(string worktree, string baseRef, CancellationToken cancellationToken)
    {
        var result = await RunChecked(worktree, ["rev-list", "--count", $"{baseRef}..HEAD"], cancellationToken);
        return int.TryParse(result.StdOut.Trim(), out var count) ? count : 0;
    }

    public async Task FetchAsync(string repository, string remote, CancellationToken cancellationToken)
    {
        await RunChecked(repository, ["fetch", "--prune", remote], cancellationToken, TimeSpan.FromMinutes(10));
    }

    public async Task<string?> RemoteUrlAsync(string repository, string remote, CancellationToken cancellationToken)
    {
        var result = await RunAsync(repository, ["remote", "get-url", remote], cancellationToken);
        return result.Success ? result.StdOut.Trim() : null;
    }

    public async Task PushAsync(string repository, string remoteUrl, string branch, AccessToken? token, CancellationToken cancellationToken)
    {
        var args = new List<string>();
        if (token is not null)
        {
            // Credentials stay with SpecSmelter: the header is passed per command and never written to a config file.
            args.AddRange(["-c", "credential.helper=", "-c", $"http.extraHeader={token.GitExtraHeader}"]);
        }

        args.AddRange(["push", remoteUrl, $"refs/heads/{branch}:refs/heads/{branch}"]);
        var result = await RunAsync(repository, args, cancellationToken, TimeSpan.FromMinutes(10));
        if (!result.Success)
        {
            throw new GitException($"git push of {branch} failed: {Redact(result.Combined, token)}");
        }
    }

    public async Task AddWorktreeAsync(string repository, string path, string branch, string startPoint, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await RunChecked(repository, ["worktree", "add", "-B", branch, path, startPoint], cancellationToken);
    }

    public async Task AddDetachedWorktreeAsync(string repository, string path, string commitish, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await RunChecked(repository, ["worktree", "add", "--detach", path, commitish], cancellationToken);
    }

    public async Task RemoveWorktreeAsync(string repository, string path, CancellationToken cancellationToken)
    {
        await RunAsync(repository, ["worktree", "remove", "--force", path], cancellationToken);
        await RunAsync(repository, ["worktree", "prune"], cancellationToken);
    }

    public async Task EnsureLocalExcludeAsync(string repository, string pattern, CancellationToken cancellationToken)
    {
        var result = await RunAsync(repository, ["rev-parse", "--git-common-dir"], cancellationToken);
        if (!result.Success)
        {
            return;
        }

        var commonDir = result.StdOut.Trim();
        if (!Path.IsPathRooted(commonDir))
        {
            commonDir = Path.GetFullPath(Path.Combine(repository, commonDir));
        }

        var exclude = Path.Combine(commonDir, "info", "exclude");
        Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
        var existing = File.Exists(exclude) ? await File.ReadAllLinesAsync(exclude, cancellationToken) : [];
        if (!existing.Contains(pattern))
        {
            await File.AppendAllTextAsync(exclude, (existing.Length > 0 && existing[^1].Length > 0 ? "\n" : "") + pattern + "\n", cancellationToken);
        }
    }

    private async Task<ProcessResult> RunChecked(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var result = await RunAsync(workingDirectory, arguments, cancellationToken, timeout);
        if (!result.Success)
        {
            throw new GitException($"git {string.Join(' ', arguments)} failed in {workingDirectory}: {result.Combined}");
        }

        return result;
    }

    private static List<string> Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static string Redact(string text, AccessToken? token) =>
        token is null ? text : text.Replace(token.Value, "***", StringComparison.Ordinal);
}

public sealed class GitException(string message) : Exception(message);
