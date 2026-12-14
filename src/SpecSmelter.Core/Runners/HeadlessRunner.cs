using System.Collections.Concurrent;
using System.Globalization;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Core.Runners;

/// <summary>
/// Runs the agent CLI (Claude Code, OpenCode, GitHub Copilot CLI, Codex) as a child process in a
/// git worktree that SpecSmelter creates. No live view; the result file is the contract. Follow-ups
/// start a new process in the same worktree.
/// </summary>
public sealed class HeadlessRunner(IProcessRunner processes, IGit git) : IRunner
{
    private readonly ConcurrentDictionary<string, HeadlessRun> _runs = new();

    public string Kind => RunnerKinds.Headless;

    public Task PrepareAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(Path.Combine(repositoryPath, ".git")) && !File.Exists(Path.Combine(repositoryPath, ".git")))
        {
            throw new RunnerException($"'{repositoryPath}' is not a git repository.");
        }

        return Task.CompletedTask;
    }

    public async Task<RunnerHandle> StartAsync(RunnerStartRequest request, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(request.WorktreePath))
        {
            if (request.Role == AgentRole.Review)
            {
                await git.AddDetachedWorktreeAsync(request.RepositoryPath, request.WorktreePath, request.StartPoint, cancellationToken);
            }
            else
            {
                await git.AddWorktreeAsync(request.RepositoryPath, request.WorktreePath, request.Branch, request.StartPoint, cancellationToken);
            }
        }

        var id = $"{request.RunId}:{request.Role.ToString().ToLowerInvariant()}";
        var run = new HeadlessRun(request);
        _runs[id] = run;
        run.Launch(processes, request.Prompt, 1);
        return new RunnerHandle(Kind, id, request.WorktreePath, null);
    }

    public Task<RunnerStatus> GetStatusAsync(RunnerHandle handle, CancellationToken cancellationToken)
    {
        if (_runs.TryGetValue(handle.Id, out var run))
        {
            return Task.FromResult(run.Status(handle.WorktreePath));
        }

        // After a restart the process is gone. The result file decides what happened.
        var worktree = handle.WorktreePath;
        if (worktree is not null && File.Exists(Path.Combine(worktree, handle.Id.EndsWith(":review", StringComparison.Ordinal) ? ReviewResult.RelativePath : AgentResult.RelativePath)))
        {
            return Task.FromResult(new RunnerStatus(RunnerActivity.Finished, worktree));
        }

        return Task.FromResult(new RunnerStatus(RunnerActivity.Failed, worktree, Error: "The headless agent process was lost (SpecSmelter restarted)."));
    }

    public Task SendAsync(RunnerHandle handle, string message, CancellationToken cancellationToken)
    {
        if (!_runs.TryGetValue(handle.Id, out var run))
        {
            throw new RunnerException("The headless run is not known any more; start a new run.");
        }

        var prompt = $"Continue the SpecSmelter run in this worktree. The original brief is in `.specsmelter/brief.md`; read it first.\n\n{message}";
        run.Launch(processes, prompt, run.Round + 1);
        return Task.CompletedTask;
    }

    public async Task CleanupAsync(RunnerHandle handle, string repositoryPath, CancellationToken cancellationToken)
    {
        _runs.TryRemove(handle.Id, out _);
        if (handle.WorktreePath is not null && Directory.Exists(handle.WorktreePath))
        {
            await git.RemoveWorktreeAsync(repositoryPath, handle.WorktreePath, cancellationToken);
        }
    }

    public static (string FileName, IReadOnlyList<string> Arguments, string? StandardInput) BuildCommand(HarnessDefinition harness, string prompt, string? model)
    {
        var command = harness.Command ?? throw new RunnerException("The harness has no command for headless runs.");
        var args = new List<string>();
        var usedPrompt = false;
        foreach (var arg in harness.Args ?? [])
        {
            if (arg.Contains("{prompt}", StringComparison.Ordinal))
            {
                args.Add(arg.Replace("{prompt}", prompt, StringComparison.Ordinal));
                usedPrompt = true;
            }
            else
            {
                args.Add(arg);
            }
        }

        model ??= harness.DefaultModel;
        if (!string.IsNullOrWhiteSpace(model))
        {
            args.AddRange((harness.ModelArgs ?? []).Select(a => a.Replace("{model}", model, StringComparison.Ordinal)));
        }

        return (command, args, usedPrompt ? null : prompt);
    }

    private sealed class HeadlessRun(RunnerStartRequest request)
    {
        private Task<ProcessResult>? _task;

        public int Round { get; private set; }

        public void Launch(IProcessRunner processes, string prompt, int round)
        {
            if (_task is { IsCompleted: false })
            {
                throw new RunnerException("The agent is still running.");
            }

            Round = round;
            var (fileName, args, stdin) = BuildCommand(request.Harness, prompt, request.Model);
            var log = Path.Combine(request.LogDirectory, string.Create(CultureInfo.InvariantCulture, $"{request.Role.ToString().ToLowerInvariant()}-{round}.log"));
            _task = processes.RunAsync(new ProcessSpec
            {
                FileName = ProcessRunner.FindOnPath(fileName) ?? fileName,
                Arguments = args,
                StandardInput = stdin,
                WorkingDirectory = request.WorktreePath,
                Timeout = TimeSpan.FromHours(4),
                LogFile = log,
            });
        }

        public RunnerStatus Status(string? worktree)
        {
            if (_task is null || !_task.IsCompleted)
            {
                return new RunnerStatus(RunnerActivity.Running, worktree);
            }

            if (_task.IsFaulted)
            {
                return new RunnerStatus(RunnerActivity.Failed, worktree, Error: _task.Exception?.GetBaseException().Message);
            }

            var result = _task.Result;
            var tail = result.Combined.Length > 2000 ? result.Combined[^2000..] : result.Combined;
            return result.ExitCode == 127
                ? new RunnerStatus(RunnerActivity.Failed, worktree, tail, result.StdErr)
                : new RunnerStatus(RunnerActivity.Finished, worktree, tail);
        }
    }
}
