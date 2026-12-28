using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SpecSmelter.Core.Infrastructure;

public interface IGit
{
    Task<ProcessResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken cancellationToken, TimeSpan? timeout = null);

    Task<IReadOnlyList<string>> ChangedFilesAsync(string worktree, string baseRef, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> UncommittedFilesAsync(string worktree, CancellationToken cancellationToken);

    /// <summary>Whether a revision has an ordinary file at exactly this path. A link does not count: its target could be changed unnoticed.</summary>
    Task<bool> HasFileAsync(string repository, string revision, string path, CancellationToken cancellationToken);

    /// <summary>The content of a file on a branch, or null when the branch or the file does not exist.</summary>
    Task<string?> ReadFileAsync(string repository, string revision, string path, CancellationToken cancellationToken);

    Task<int> CommitsAheadAsync(string worktree, string baseRef, CancellationToken cancellationToken);

    /// <summary>Fetches the remote. The token is only offered to the host of <paramref name="hostUrl"/>.</summary>
    Task FetchAsync(string repository, string remote, string? hostUrl, AccessToken? token, CancellationToken cancellationToken);

    Task<string?> RemoteUrlAsync(string repository, string remote, CancellationToken cancellationToken);

    Task PushAsync(string repository, string remoteUrl, string branch, AccessToken? token, CancellationToken cancellationToken);

    Task AddWorktreeAsync(string repository, string path, string branch, string startPoint, CancellationToken cancellationToken);

    Task AddDetachedWorktreeAsync(string repository, string path, string commitish, CancellationToken cancellationToken);

    Task RemoveWorktreeAsync(string repository, string path, CancellationToken cancellationToken);

    /// <summary>Makes sure <c>.specsmelter/</c> is ignored in every worktree of the repository.</summary>
    Task EnsureLocalExcludeAsync(string repository, string pattern, CancellationToken cancellationToken);

    /// <summary>The full commit id of <paramref name="revision"/>.</summary>
    Task<string> CommitAsync(string worktree, string revision, CancellationToken cancellationToken);

    /// <summary>How many commits of <paramref name="baseRef"/> the branch does not have yet.</summary>
    Task<int> CommitsBehindAsync(string worktree, string baseRef, CancellationToken cancellationToken);

    /// <summary>True when <paramref name="commit"/> is part of the history of HEAD.</summary>
    Task<bool> ContainsCommitAsync(string worktree, string commit, CancellationToken cancellationToken);

    /// <summary>The branch's own changes with line counts.</summary>
    Task<IReadOnlyList<DiffEntry>> DiffAsync(string worktree, string baseRef, CancellationToken cancellationToken);

    /// <summary>
    /// Identifies the branch's own change by its content (<c>git patch-id</c>). It stays the same when
    /// the branch only takes in new commits of the base branch.
    /// </summary>
    Task<string> ChangeIdAsync(string worktree, string baseRef, CancellationToken cancellationToken);

    /// <summary>Merges <paramref name="baseRef"/> into the branch. Returns false, with nothing changed, when it conflicts.</summary>
    Task<bool> MergeBaseAsync(string worktree, string baseRef, CancellationToken cancellationToken);
}

/// <summary>One changed file. Binary files count no lines.</summary>
public sealed record DiffEntry(string Path, int Added, int Deleted, bool IsDeleted = false);

public sealed partial class Git(IProcessRunner processes) : IGit
{
    public Task<ProcessResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken cancellationToken, TimeSpan? timeout = null) =>
        RunAsync(workingDirectory, arguments, null, cancellationToken, timeout);

    private async Task<ProcessResult> RunAsync(string? workingDirectory, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string?>? environment, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var all = new Dictionary<string, string?>(environment ?? new Dictionary<string, string?>()) { ["GIT_TERMINAL_PROMPT"] = "0" };
        return await processes.RunAsync(
            new ProcessSpec
            {
                FileName = "git",
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                Timeout = timeout ?? TimeSpan.FromMinutes(5),
                Environment = all,
            },
            cancellationToken);
    }

    public async Task<IReadOnlyList<string>> ChangedFilesAsync(string worktree, string baseRef, CancellationToken cancellationToken)
    {
        // Without --no-renames a moved file shows up only under its new path, and moving a protected
        // file away would go unnoticed. -z keeps git from quoting unusual names.
        var result = await RunChecked(worktree, ["diff", "--name-only", "--no-renames", "-z", $"{baseRef}...HEAD"], cancellationToken);
        return Entries(result.StdOut);
    }

    public async Task<IReadOnlyList<string>> UncommittedFilesAsync(string worktree, CancellationToken cancellationToken)
    {
        var result = await RunChecked(worktree, ["status", "--porcelain", "--untracked-files=all", "--no-renames", "-z"], cancellationToken);
        return Entries(result.StdOut)
            .Where(entry => entry.Length > 3)
            .Select(entry => entry[3..])
            .Where(path => !path.StartsWith(".specsmelter/", StringComparison.Ordinal))
            .ToList();
    }

    public async Task<bool> HasFileAsync(string repository, string revision, string path, CancellationToken cancellationToken)
    {
        var result = await RunChecked(repository, ["ls-tree", "--full-tree", "-z", revision, "--", path], cancellationToken);
        return Entries(result.StdOut).Any(entry => entry.StartsWith("100", StringComparison.Ordinal) && entry.EndsWith("\t" + path, StringComparison.Ordinal));
    }

    public async Task<int> CommitsAheadAsync(string worktree, string baseRef, CancellationToken cancellationToken)
    {
        var result = await RunChecked(worktree, ["rev-list", "--count", $"{baseRef}..HEAD"], cancellationToken);
        return int.TryParse(result.StdOut.Trim(), out var count) ? count : 0;
    }

    /// <summary>How long a failed fetch waits before its only second try.</summary>
    public TimeSpan FetchRetryAfter { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Fetches with the token, and without it if that fails: SSH remotes and git's own credential helpers
    /// need no token. A host refuses a single request now and then, so a quick failure gets one second try.
    /// </summary>
    public async Task FetchAsync(string repository, string remote, string? hostUrl, AccessToken? token, CancellationToken cancellationToken)
    {
        string[] arguments = ["fetch", "--prune", remote];
        var started = Stopwatch.GetTimestamp();
        for (var again = false; ; again = true)
        {
            string? withToken = null;
            if (token is not null && hostUrl is not null)
            {
                var result = await RunAsync(repository, arguments, TokenEnvironment(hostUrl, token), cancellationToken, TimeSpan.FromMinutes(10));
                if (result.Success)
                {
                    return;
                }

                withToken = Redact(result.Combined, token);
            }

            var plain = await RunAsync(repository, arguments, cancellationToken, TimeSpan.FromMinutes(10));
            if (plain.Success)
            {
                return;
            }

            if (again || Stopwatch.GetElapsedTime(started) > TimeSpan.FromMinutes(1))
            {
                throw new GitException($"git {string.Join(' ', arguments)} failed in {repository}: {FetchError(withToken, plain.Combined, token)}");
            }

            await Task.Delay(FetchRetryAfter, cancellationToken);
        }
    }

    /// <summary>
    /// The error with the token is the one that counts. Git asks for a user name when the host refuses the
    /// token, which reads as if none was set. Without the token the same words say nothing at all.
    /// </summary>
    private static string FetchError(string? withToken, string plain, AccessToken? token)
    {
        if (withToken is null)
        {
            return plain;
        }

        var error = AsksForLogin(withToken) ? $"the host did not accept SpecSmelter's token ({token!.Source})." : withToken;
        return AsksForLogin(plain) || Same(plain, withToken) ? error : $"{error}\n(With SpecSmelter's token. Without it: {plain})";
    }

    /// <summary>Git names the time that a connection took, which differs from try to try.</summary>
    private static bool Same(string one, string other) => DurationRegex().Replace(one, "") == DurationRegex().Replace(other, "");

    [GeneratedRegex(@" after \d+ ms")]
    private static partial Regex DurationRegex();

    private static bool AsksForLogin(string error) => error.Contains("could not read Username", StringComparison.Ordinal);

    /// <summary>
    /// Passes the token to one git command through its environment: it is not in the process list,
    /// not in any config file, and git sends it only to the host it belongs to. Hooks are off for that
    /// command: agents can write them, and they would see the environment.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> TokenEnvironment(string hostUrl, AccessToken token)
    {
        if (!Uri.TryCreate(hostUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            return new Dictionary<string, string?>();
        }

        return new Dictionary<string, string?>
        {
            ["GIT_CONFIG_COUNT"] = "3",
            ["GIT_CONFIG_KEY_0"] = "credential.helper",
            ["GIT_CONFIG_VALUE_0"] = "",
            ["GIT_CONFIG_KEY_1"] = $"http.{uri.GetLeftPart(UriPartial.Authority)}/.extraHeader",
            ["GIT_CONFIG_VALUE_1"] = token.GitExtraHeader,
            ["GIT_CONFIG_KEY_2"] = "core.hooksPath",
            ["GIT_CONFIG_VALUE_2"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null",
        };
    }

    public async Task<string?> RemoteUrlAsync(string repository, string remote, CancellationToken cancellationToken)
    {
        var result = await RunAsync(repository, ["remote", "get-url", remote], cancellationToken);
        return result.Success ? result.StdOut.Trim() : null;
    }

    public async Task PushAsync(string repository, string remoteUrl, string branch, AccessToken? token, CancellationToken cancellationToken)
    {
        var environment = token is null ? null : TokenEnvironment(remoteUrl, token);
        if (environment is { Count: > 0 } && await UsesLfsAsync(repository, branch, cancellationToken))
        {
            // Normally the pre-push hook of Git LFS does this.
            var lfs = await RunAsync(repository, ["lfs", "push", remoteUrl, branch], environment, cancellationToken, TimeSpan.FromMinutes(30));
            if (!lfs.Success)
            {
                throw new GitException($"git lfs push of {branch} failed: {Redact(lfs.Combined, token)}");
            }
        }

        var result = await RunAsync(repository, ["push", remoteUrl, $"refs/heads/{branch}:refs/heads/{branch}"], environment, cancellationToken, TimeSpan.FromMinutes(10));
        if (!result.Success)
        {
            throw new GitException($"git push of {branch} failed: {Redact(result.Combined, token)}");
        }
    }

    private async Task<bool> UsesLfsAsync(string repository, string branch, CancellationToken cancellationToken) =>
        (await RunAsync(repository, ["grep", "-q", "filter=lfs", $"refs/heads/{branch}", "--", ":(glob)**/.gitattributes"], cancellationToken)).Success;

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

    public async Task<string> CommitAsync(string worktree, string revision, CancellationToken cancellationToken)
    {
        var result = await RunChecked(worktree, ["rev-parse", "--verify", "--quiet", $"{revision}^{{commit}}"], cancellationToken);
        return result.StdOut.Trim();
    }

    public async Task<int> CommitsBehindAsync(string worktree, string baseRef, CancellationToken cancellationToken)
    {
        var result = await RunChecked(worktree, ["rev-list", "--count", $"HEAD..{baseRef}"], cancellationToken);
        return int.Parse(result.StdOut.Trim(), CultureInfo.InvariantCulture);
    }

    public async Task<bool> ContainsCommitAsync(string worktree, string commit, CancellationToken cancellationToken)
    {
        var result = await RunAsync(worktree, ["merge-base", "--is-ancestor", commit, "HEAD"], cancellationToken);
        return result.Success;
    }

    public async Task<IReadOnlyList<DiffEntry>> DiffAsync(string worktree, string baseRef, CancellationToken cancellationToken)
    {
        var numbers = await RunChecked(worktree, ["diff", "--numstat", "--no-renames", "-z", $"{baseRef}...HEAD"], cancellationToken);
        var deleted = await RunChecked(worktree, ["diff", "--name-only", "--diff-filter=D", "--no-renames", "-z", $"{baseRef}...HEAD"], cancellationToken);
        return ParseNumstat(numbers.StdOut, Entries(deleted.StdOut));
    }

    /// <summary>Reads <c>git diff --numstat -z</c>: "added TAB deleted TAB path NUL", with "-" for binary files.</summary>
    public static IReadOnlyList<DiffEntry> ParseNumstat(string output, IReadOnlyCollection<string> deleted)
    {
        var result = new List<DiffEntry>();
        foreach (var entry in Entries(output))
        {
            var parts = entry.Split('\t', 3);
            if (parts.Length == 3)
            {
                result.Add(new DiffEntry(parts[2], Count(parts[0]), Count(parts[1]), deleted.Contains(parts[2])));
            }
        }

        return result;

        static int Count(string text) => int.TryParse(text, CultureInfo.InvariantCulture, out var n) ? n : 0;
    }

    public async Task<string> ChangeIdAsync(string worktree, string baseRef, CancellationToken cancellationToken)
    {
        var diff = await RunChecked(worktree, ["diff", "--no-renames", "--no-ext-diff", "--no-textconv", "--no-color", "--binary", $"{baseRef}...HEAD"], cancellationToken);
        return ChangeId(diff.StdOut);
    }

    /// <summary>
    /// A hash of the changed lines and their context, without the line numbers and blob ids that change
    /// with the base branch. Unlike <c>git patch-id</c> it also sees changed whitespace.
    /// </summary>
    public static string ChangeId(string diff)
    {
        var lines = diff.Split('\n')
            .Where(l => !l.StartsWith("index ", StringComparison.Ordinal))
            .Select(l => l.StartsWith("@@ ", StringComparison.Ordinal) ? "@@" : l);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    }

    public async Task<bool> MergeBaseAsync(string worktree, string baseRef, CancellationToken cancellationToken)
    {
        // The identity is set here because a server account often has none.
        var result = await RunAsync(
            worktree,
            ["-c", "user.name=SpecSmelter", "-c", "user.email=specsmelter@localhost", "-c", "commit.gpgSign=false", "merge", "--no-edit", "--no-ff", baseRef],
            cancellationToken);
        if (result.Success)
        {
            return true;
        }

        var unmerged = await RunAsync(worktree, ["diff", "--name-only", "--diff-filter=U", "-z"], cancellationToken);
        await RunAsync(worktree, ["merge", "--abort"], cancellationToken);
        return unmerged.Success && Entries(unmerged.StdOut).Count > 0
            ? false
            : throw new GitException($"git merge {baseRef} failed in {worktree}: {result.Combined}");
    }

    public async Task<string?> ReadFileAsync(string repository, string revision, string path, CancellationToken cancellationToken)
    {
        var result = await RunAsync(repository, ["show", $"{revision}:{path}"], cancellationToken);
        return result.Success ? result.StdOut : null;
    }

    /// <summary>
    /// True when the file in the working copy has changes, committed or not, that the remote branch does not have.
    /// A file that git does not track here is only a draft, for example from <c>init</c>, and does not count.
    /// </summary>
    public async Task<bool> HasOwnChangesAsync(string repository, string remoteRef, string path, CancellationToken cancellationToken)
    {
        var status = await RunAsync(repository, ["status", "--porcelain", "--untracked-files=no", "--", path], cancellationToken);
        var commits = await RunAsync(repository, ["rev-list", "--max-count=1", $"{remoteRef}..HEAD", "--", path], cancellationToken);
        return (status.Success && status.StdOut.Trim().Length > 0) || (commits.Success && commits.StdOut.Trim().Length > 0);
    }

    /// <summary>The remote's default branch as the clone knows it, or null.</summary>
    public async Task<string?> DefaultBranchAsync(string repository, string remote, CancellationToken cancellationToken)
    {
        var head = await RunAsync(repository, ["symbolic-ref", "--quiet", "--short", $"refs/remotes/{remote}/HEAD"], cancellationToken);
        if (head.Success && head.StdOut.Trim() is { Length: > 0 } name && name.StartsWith(remote + "/", StringComparison.Ordinal))
        {
            return name[(remote.Length + 1)..];
        }

        foreach (var candidate in new[] { "main", "master" })
        {
            var branch = await RunAsync(repository, ["rev-parse", "--verify", "--quiet", $"refs/remotes/{remote}/{candidate}"], cancellationToken);
            if (branch.Success)
            {
                return candidate;
            }
        }

        return null;
    }

    public async Task<string?> TopLevelAsync(string directory, CancellationToken cancellationToken)
    {
        var result = await RunAsync(directory, ["rev-parse", "--show-toplevel"], cancellationToken);
        return result.Success ? Path.GetFullPath(result.StdOut.Trim()) : null;
    }

    public async Task CloneAsync(string url, string path, AccessToken? token, CancellationToken cancellationToken)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(parent);
        var environment = token is null ? null : TokenEnvironment(url, token);
        var result = await RunAsync(parent, ["clone", "--", url, path], environment, cancellationToken, TimeSpan.FromMinutes(30));
        if (!result.Success)
        {
            throw new GitException($"git clone of {url} failed: {Redact(result.Combined, token)}");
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

    /// <summary>Splits the output of <c>-z</c>: names end with NUL, so they may contain anything else.</summary>
    private static List<string> Entries(string text) =>
        text.Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(e => e.Trim().Length > 0).ToList();

    private static string Redact(string text, AccessToken? token) =>
        token is null ? text : text.Replace(token.Value, "***", StringComparison.Ordinal);
}

public sealed class GitException(string message) : Exception(message);
