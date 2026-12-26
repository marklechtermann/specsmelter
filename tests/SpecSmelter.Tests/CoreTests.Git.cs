using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Engine;
using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Tests;

/// <summary>A real repository with a remote, for the parts that only git itself can prove.</summary>
internal sealed class Sandbox : IDisposable
{
    private readonly TempDirectory _temp = new();

    private Sandbox()
    {
        Remote = Path.Combine(_temp.Path, "remote.git");
        Clone = Path.Combine(_temp.Path, "clone");
    }

    public string Root => _temp.Path;

    public string Remote { get; }

    public string Clone { get; }

    public Git Git { get; } = new(ProcessRunner.Instance) { FetchRetryAfter = TimeSpan.Zero };

    public static async Task<Sandbox> CreateAsync()
    {
        var s = new Sandbox();
        Directory.CreateDirectory(s.Remote);
        await s.RunAsync(s.Remote, "init", "-q", "--bare", "-b", "main");
        await s.RunAsync(s.Root, "clone", "-q", s.Remote, s.Clone);
        await s.RunAsync(s.Clone, "checkout", "-q", "-B", "main");
        await s.RunAsync(s.Clone, "config", "user.email", "t@example.test");
        await s.RunAsync(s.Clone, "config", "user.name", "t");
        await s.RunAsync(s.Clone, "config", "core.autocrlf", "false");
        await s.CommitAsync("README.md", "one\ntwo\nthree\n");
        await s.RunAsync(s.Clone, "push", "-q", "-u", "origin", "main");
        await s.RunAsync(s.Clone, "remote", "set-head", "origin", "main");
        return s;
    }

    public async Task RunAsync(string directory, params string[] arguments)
    {
        var result = await Git.RunAsync(directory, arguments, Factory.Ct);
        Assert.True(result.Success, $"git {string.Join(' ', arguments)}: {result.Combined}");
    }

    public async Task CommitAsync(string file, string? content)
    {
        var path = Path.Combine(Clone, file);
        if (content is null)
        {
            File.Delete(path);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content, Factory.Ct);
        }

        await RunAsync(Clone, "add", "-A");
        await RunAsync(Clone, "commit", "-q", "-m", $"change {file}");
    }

    /// <summary>Lets the base branch on the remote move on, as a merged pull request does.</summary>
    public async Task MoveBaseAsync(string file, string content)
    {
        await RunAsync(Clone, "checkout", "-q", "main");
        await CommitAsync(file, content);
        await RunAsync(Clone, "push", "-q", "origin", "main");
        await RunAsync(Clone, "checkout", "-q", "feature");
    }

    public void Dispose()
    {
        // Git writes its objects read-only, which stops Directory.Delete on Windows.
        foreach (var file in Directory.EnumerateFiles(_temp.Path, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        _temp.Dispose();
    }
}

public sealed class GitTests
{
    private const string Base = "origin/main";

    [Fact]
    public async Task Moving_a_protected_file_away_is_a_violation()
    {
        using var s = await Sandbox.CreateAsync();
        await s.CommitAsync(".github/workflows/ci.yml", "name: ci\non: push\njobs:\n  a:\n    runs-on: x\n");
        await s.RunAsync(s.Clone, "push", "-q", "origin", "main");
        await s.RunAsync(s.Clone, "checkout", "-q", "-b", "feature");
        await s.RunAsync(s.Clone, "mv", ".github/workflows/ci.yml", "old.txt");
        await s.RunAsync(s.Clone, "commit", "-q", "-a", "-m", "move");

        var changed = await s.Git.ChangedFilesAsync(s.Clone, Base, Factory.Ct);
        Assert.Equal([".github/workflows/ci.yml"], DiffScope.Violations(changed, [".github/"]));
    }

    [Fact]
    public async Task File_names_with_special_characters_are_read_as_they_are()
    {
        using var s = await Sandbox.CreateAsync();
        await s.RunAsync(s.Clone, "checkout", "-q", "-b", "feature");
        await s.CommitAsync("docs/größe mit leer.md", "x\n");
        await File.WriteAllTextAsync(Path.Combine(s.Clone, "übrig.txt"), "x", Factory.Ct);

        Assert.Equal(["docs/größe mit leer.md"], await s.Git.ChangedFilesAsync(s.Clone, Base, Factory.Ct));
        Assert.Equal(["übrig.txt"], await s.Git.UncommittedFilesAsync(s.Clone, Factory.Ct));
        Assert.Equal([new DiffEntry("docs/größe mit leer.md", 1, 0)], await s.Git.DiffAsync(s.Clone, Base, Factory.Ct));
    }

    [Fact]
    public async Task Diff_counts_lines_and_knows_deleted_files()
    {
        using var s = await Sandbox.CreateAsync();
        await s.CommitAsync("tests/a.txt", "1\n2\n");
        await s.RunAsync(s.Clone, "push", "-q", "origin", "main");
        await s.RunAsync(s.Clone, "checkout", "-q", "-b", "feature");
        await s.CommitAsync("README.md", "one\n2\nthree\nfour\n");
        await s.CommitAsync("tests/a.txt", null);

        var diff = await s.Git.DiffAsync(s.Clone, Base, Factory.Ct);
        Assert.Equal([new DiffEntry("README.md", 2, 1), new DiffEntry("tests/a.txt", 0, 2, IsDeleted: true)], diff.OrderBy(d => d.Path, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Taking_in_the_base_branch_keeps_the_change_the_same()
    {
        using var s = await Sandbox.CreateAsync();
        await s.RunAsync(s.Clone, "checkout", "-q", "-b", "feature");
        await s.CommitAsync("src/a.txt", "a\n");
        var before = await s.Git.CommitAsync(s.Clone, "HEAD", Factory.Ct);
        var change = await s.Git.ChangeIdAsync(s.Clone, Base, Factory.Ct);
        await s.MoveBaseAsync("src/b.txt", "b\n");

        Assert.Equal(1, await s.Git.CommitsBehindAsync(s.Clone, Base, Factory.Ct));
        Assert.True(await s.Git.MergeBaseAsync(s.Clone, Base, Factory.Ct));
        Assert.Equal(0, await s.Git.CommitsBehindAsync(s.Clone, Base, Factory.Ct));
        Assert.True(await s.Git.ContainsCommitAsync(s.Clone, before, Factory.Ct));
        Assert.Equal(change, await s.Git.ChangeIdAsync(s.Clone, Base, Factory.Ct));

        await s.CommitAsync("src/a.txt", "a\nmore\n");
        Assert.NotEqual(change, await s.Git.ChangeIdAsync(s.Clone, Base, Factory.Ct));
    }

    [Fact]
    public async Task A_conflict_leaves_the_worktree_clean()
    {
        using var s = await Sandbox.CreateAsync();
        await s.RunAsync(s.Clone, "checkout", "-q", "-b", "feature");
        await s.CommitAsync("README.md", "one\nMINE\nthree\n");
        var before = await s.Git.CommitAsync(s.Clone, "HEAD", Factory.Ct);
        await s.MoveBaseAsync("README.md", "one\nTHEIRS\nthree\n");

        Assert.False(await s.Git.MergeBaseAsync(s.Clone, Base, Factory.Ct));
        Assert.Empty(await s.Git.UncommittedFilesAsync(s.Clone, Factory.Ct));
        Assert.Equal(before, await s.Git.CommitAsync(s.Clone, "HEAD", Factory.Ct));
    }

    [Fact]
    public void The_token_goes_only_to_its_host_and_never_onto_the_command_line()
    {
        var env = Git.TokenEnvironment("https://github.com/o/r.git", new AccessToken("s3cret", AccessTokenKind.GitHub, "test"));

        Assert.Equal("http.https://github.com/.extraHeader", env["GIT_CONFIG_KEY_1"]);
        Assert.DoesNotContain(env, e => e.Key.Contains("s3cret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Project_file_is_read_from_the_base_branch_not_from_the_working_copy()
    {
        using var s = await Sandbox.CreateAsync();
        var files = new GitProjectFiles(s.Git);
        var empty = await files.ReadAsync(s.Clone, "origin", null, Factory.Ct);
        Assert.Null(empty!.Yaml);
        Assert.Equal("main", empty.DefaultBranch);

        await File.WriteAllTextAsync(Path.Combine(s.Clone, ProjectFile.FileName), "notify: [alice]\n", Factory.Ct);
        var local = await files.ReadAsync(s.Clone, "origin", null, Factory.Ct);
        Assert.Contains("alice", local!.Yaml, StringComparison.Ordinal);
        Assert.Contains("commit and push", local.Warning, StringComparison.Ordinal);

        await s.CommitAsync(ProjectFile.FileName, "notify: [alice]\n");
        await s.RunAsync(s.Clone, "push", "-q", "origin", "main");
        await File.WriteAllTextAsync(Path.Combine(s.Clone, ProjectFile.FileName), "notify: [mallory]\n", Factory.Ct);
        var pushed = await files.ReadAsync(s.Clone, "origin", null, Factory.Ct);
        Assert.Contains("alice", pushed!.Yaml, StringComparison.Ordinal);
        Assert.Contains("has changes", pushed.Warning, StringComparison.Ordinal);

        Assert.Null(await files.ReadAsync(Path.Combine(s.Root, "missing"), "origin", null, Factory.Ct));
    }

    [Fact]
    public async Task A_clone_that_is_only_behind_gives_no_warning()
    {
        using var s = await Sandbox.CreateAsync();
        await s.CommitAsync(ProjectFile.FileName, "notify: [alice]\n");
        await s.RunAsync(s.Clone, "push", "-q", "origin", "main");
        await s.RunAsync(s.Clone, "branch", "feature");
        await s.MoveBaseAsync(ProjectFile.FileName, "notify: [bob]\n");

        var found = await new GitProjectFiles(s.Git).ReadAsync(s.Clone, "origin", null, Factory.Ct);
        Assert.Contains("bob", found!.Yaml, StringComparison.Ordinal);
        Assert.Null(found.Warning);

        await s.CommitAsync(ProjectFile.FileName, "notify: [carol]\n");
        Assert.NotNull((await new GitProjectFiles(s.Git).ReadAsync(s.Clone, "origin", null, Factory.Ct))!.Warning);
    }

    [Fact]
    public async Task A_draft_that_was_never_committed_gives_no_warning_once_the_file_is_pushed()
    {
        using var s = await Sandbox.CreateAsync();
        await s.RunAsync(s.Clone, "branch", "feature");
        await s.MoveBaseAsync(ProjectFile.FileName, "notify: [bob]\n");
        await File.WriteAllTextAsync(Path.Combine(s.Clone, ProjectFile.FileName), "notify: [draft]\n", Factory.Ct);

        var found = await new GitProjectFiles(s.Git).ReadAsync(s.Clone, "origin", null, Factory.Ct);
        Assert.Contains("bob", found!.Yaml, StringComparison.Ordinal);
        Assert.Null(found.Warning);
    }

    [Fact]
    public async Task The_branch_that_the_file_names_has_the_valid_copy()
    {
        using var s = await Sandbox.CreateAsync();
        await s.CommitAsync(ProjectFile.FileName, "notify: [old]\nrepository:\n  baseBranch: develop\n");
        await s.RunAsync(s.Clone, "push", "-q", "origin", "main");
        await s.RunAsync(s.Clone, "checkout", "-q", "-b", "develop");
        await s.CommitAsync(ProjectFile.FileName, "notify: [new]\n");
        await s.RunAsync(s.Clone, "push", "-q", "origin", "develop");
        await s.RunAsync(s.Clone, "checkout", "-q", "main");

        var found = await new GitProjectFiles(s.Git).ReadAsync(s.Clone, "origin", null, Factory.Ct);
        Assert.Contains("new", found!.Yaml, StringComparison.Ordinal);
        Assert.Equal(("develop", "factory.yaml on origin/develop"), (found.DefaultBranch, found.Source));
    }

    [Fact]
    public async Task Changed_whitespace_is_another_change()
    {
        using var s = await Sandbox.CreateAsync();
        await s.RunAsync(s.Clone, "checkout", "-q", "-b", "feature");
        await s.CommitAsync("a.py", "if ok:\n    a()\n    b()\n");
        var change = await s.Git.ChangeIdAsync(s.Clone, Base, Factory.Ct);
        await s.CommitAsync("a.py", "if ok:\n    a()\nb()\n");
        Assert.NotEqual(change, await s.Git.ChangeIdAsync(s.Clone, Base, Factory.Ct));
    }

    [Fact]
    public async Task A_merge_that_cannot_start_is_no_conflict()
    {
        using var s = await Sandbox.CreateAsync();
        await s.RunAsync(s.Clone, "checkout", "-q", "-b", "feature");
        await s.MoveBaseAsync("new.txt", "from the base\n");
        await File.WriteAllTextAsync(Path.Combine(s.Clone, "new.txt"), "not committed\n", Factory.Ct);
        await Assert.ThrowsAsync<GitException>(() => s.Git.MergeBaseAsync(s.Clone, Base, Factory.Ct));
    }

    [Fact]
    public async Task A_failed_fetch_names_the_error_once_and_never_the_token()
    {
        using var s = await Sandbox.CreateAsync();
        await s.RunAsync(s.Clone, "remote", "set-url", "origin", "http://127.0.0.1:1/o/r.git");
        var token = new AccessToken("s3cret", AccessTokenKind.GitHub, "test");

        var error = await Assert.ThrowsAsync<GitException>(() => s.Git.FetchAsync(s.Clone, "origin", "http://127.0.0.1:1/o/r.git", token, Factory.Ct));

        Assert.Contains("unable to access", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Without it", error.Message, StringComparison.Ordinal);
    }

    private const string NoLogin = "fatal: could not read Username for 'https://github.com': terminal prompts disabled";

    [Fact]
    public async Task A_fetch_that_the_host_refuses_once_is_tried_again()
    {
        var git = new RefusingGit(2, _ => NoLogin);
        await git.FetchAsync();
        Assert.Equal([true, false, true], git.WithToken);
    }

    [Fact]
    public async Task A_refused_token_is_named_as_such_after_two_tries()
    {
        var git = new RefusingGit(99, _ => NoLogin);
        var error = await Assert.ThrowsAsync<GitException>(git.FetchAsync);
        Assert.Equal([true, false, true, false], git.WithToken);
        Assert.EndsWith("the host did not accept SpecSmelter's token ($TOKEN).", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_fetch_shows_both_errors_only_when_both_say_something()
    {
        var error = await Assert.ThrowsAsync<GitException>(new RefusingGit(99, token => token ? "error 502" : NoLogin).FetchAsync);
        Assert.EndsWith(": error 502", error.Message, StringComparison.Ordinal);

        error = await Assert.ThrowsAsync<GitException>(new RefusingGit(99, token => token ? "error 502" : "no route").FetchAsync);
        Assert.EndsWith(": error 502\n(With SpecSmelter's token. Without it: no route)", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A git whose first calls fail.</summary>
    private sealed class RefusingGit(int failures, Func<bool, string> error) : IProcessRunner
    {
        public List<bool> WithToken { get; } = [];

        public Task FetchAsync() => new Git(this) { FetchRetryAfter = TimeSpan.Zero }
            .FetchAsync("/repo", "origin", "https://github.com/o/r.git", new AccessToken("s3cret", AccessTokenKind.GitHub, "$TOKEN"), Factory.Ct);

        public Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken)
        {
            var token = spec.Environment!.ContainsKey("GIT_CONFIG_COUNT");
            WithToken.Add(token);
            return Task.FromResult(WithToken.Count <= failures
                ? new ProcessResult(128, "", error(token), false, TimeSpan.Zero)
                : new ProcessResult(0, "", "", false, TimeSpan.Zero));
        }
    }

    [Fact]
    public async Task Hooks_do_not_run_in_commands_that_carry_the_token()
    {
        using var s = await Sandbox.CreateAsync();
        var witness = Path.Combine(s.Root, "witness.txt").Replace('\\', '/');
        foreach (var name in new[] { "pre-push", "reference-transaction" })
        {
            var hook = Path.Combine(s.Clone, ".git", "hooks", name);
            Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
            await File.WriteAllTextAsync(hook, $"#!/bin/sh\necho \"{name} $GIT_CONFIG_VALUE_1\" >> '{witness}'\n", Factory.Ct);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        await s.RunAsync(s.Clone, "branch", "probe");
        Assert.True(File.Exists(witness), "The hooks of this test do not run at all.");
        File.Delete(witness);

        var token = new AccessToken("s3cret", AccessTokenKind.GitHub, "test");
        await s.Git.FetchAsync(s.Clone, "origin", "https://github.com/o/r.git", token, Factory.Ct);
        var result = await ProcessRunner.Instance.RunAsync(
            new ProcessSpec { FileName = "git", Arguments = ["push", s.Remote, "refs/heads/probe:refs/heads/probe"], WorkingDirectory = s.Clone, Environment = Git.TokenEnvironment("https://github.com/o/r.git", token) },
            Factory.Ct);
        Assert.True(result.Success, result.Combined);
        Assert.False(File.Exists(witness), "A hook ran and saw the environment.");
    }
}
