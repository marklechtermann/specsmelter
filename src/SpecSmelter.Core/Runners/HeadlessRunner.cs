using System.Collections.Concurrent;
using System.Globalization;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Core.Runners;

/// <summary>
/// Runs the agent CLI (Claude Code, OpenCode, GitHub Copilot CLI, Codex) as a child process in a
/// git worktree that SpecSmelter creates. No live view; the result file is the contract. Follow-ups
/// start a new process in the same worktree, also after SpecSmelter restarted.
/// </summary>
public sealed class HeadlessRunner(IProcessRunner processes, IGit git, IReadOnlyList<string> secretVariables) : IRunner
{
    private readonly ConcurrentDictionary<string, Turn> _turns = new();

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
        if (request.Role == AgentRole.Review && Directory.Exists(request.WorktreePath))
        {
            // Left over from an interrupted start or an older version: another commit, maybe another verdict.
            await git.RemoveWorktreeAsync(request.RepositoryPath, request.WorktreePath, cancellationToken);
        }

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

        var id = $"{request.RunId}:{request.Role.ToString().ToLowerInvariant()}{(request.ReviewName is null ? "" : "-" + request.ReviewName)}";
        var process = Launch(id, request.WorktreePath, request.Prompt, request.Harness, request.Model, request.LogDirectory);
        return new RunnerHandle(Kind, id, request.WorktreePath, null, process);
    }

    public Task<RunnerStatus> GetStatusAsync(RunnerHandle handle, CancellationToken cancellationToken)
    {
        if (_turns.TryGetValue(handle.Id, out var turn))
        {
            return Task.FromResult(turn.Status(handle.WorktreePath));
        }

        // SpecSmelter restarted. The agent may still be at work; otherwise the result file decides.
        var worktree = handle.WorktreePath;
        if (ProcessReference.Parse(handle.Process)?.IsAlive() == true)
        {
            return Task.FromResult(new RunnerStatus(RunnerActivity.Running, worktree));
        }

        return Task.FromResult(worktree is not null && File.Exists(Path.Combine(worktree, IsReview(handle) ? ReviewResult.RelativePath : AgentResult.RelativePath))
            ? new RunnerStatus(RunnerActivity.Finished, worktree)
            : new RunnerStatus(RunnerActivity.Lost, worktree, Error: "The headless agent process was lost (SpecSmelter or the machine restarted)."));
    }

    public Task<RunnerHandle> SendAsync(RunnerHandle handle, RunnerFollowUp followUp, CancellationToken cancellationToken)
    {
        var worktree = handle.WorktreePath;
        if (worktree is null || !Directory.Exists(worktree))
        {
            throw new RunnerException($"The worktree of the run is gone ({worktree ?? "unknown path"}); set the ready signal again for a fresh run.");
        }

        if (_turns.TryGetValue(handle.Id, out var turn) ? turn.IsRunning : ProcessReference.Parse(handle.Process)?.IsAlive() == true)
        {
            throw new RunnerException("The agent is still running.");
        }

        var prompt = $"Continue the SpecSmelter run in this worktree. The original brief is in `.specsmelter/brief.md`; read it first.\n\n{followUp.Message}";
        var process = Launch(handle.Id, worktree, prompt, followUp.Harness, followUp.Model, followUp.LogDirectory);
        return Task.FromResult(handle with { Process = process });
    }

    public async Task<bool> StopAsync(RunnerHandle handle, CancellationToken cancellationToken)
    {
        if (_turns.TryGetValue(handle.Id, out var turn))
        {
            await turn.StopAsync();
            return true;
        }

        return ProcessReference.Parse(handle.Process)?.Kill() ?? true;
    }

    /// <summary>There is no list of agents: an agent that ended is gone.</summary>
    public Task SettleAsync(RunnerHandle handle, CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task CleanupAsync(RunnerHandle handle, string repositoryPath, CancellationToken cancellationToken)
    {
        _turns.TryRemove(handle.Id, out _);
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

    private static bool IsReview(RunnerHandle handle) => RoleOf(handle.Id) is var role && (role == "review" || role.StartsWith("review-", StringComparison.Ordinal));

    /// <summary>"implement", "review", or "review-web-api" for a named review.</summary>
    private static string RoleOf(string id) => id[(id.LastIndexOf(':') + 1)..];

    private string? Launch(string id, string worktree, string prompt, HarnessDefinition harness, string? model, string logDirectory)
    {
        Directory.CreateDirectory(logDirectory);
        var role = RoleOf(id);

        // The log files are the turn counter, so numbering goes on after a restart. "review-web-api-1.log" is none of "review".
        var number = Directory.GetFiles(logDirectory, role + "-*.log")
            .Count(file => Path.GetFileNameWithoutExtension(file)[(role.Length + 1)..].All(char.IsAsciiDigit)) + 1;
        var (fileName, args, stdin) = BuildCommand(harness, prompt, model);
        var turn = new Turn($"{id}#{number.ToString(CultureInfo.InvariantCulture)}");
        turn.Start(processes, new ProcessSpec
        {
            FileName = ProcessRunner.FindOnPath(fileName) ?? fileName,
            Arguments = args,
            StandardInput = stdin,
            WorkingDirectory = worktree,
            Timeout = TimeSpan.FromHours(4),
            LogFile = Path.Combine(logDirectory, string.Create(CultureInfo.InvariantCulture, $"{role}-{number}.log")),
            Environment = secretVariables.ToDictionary(name => name, _ => (string?)null),
            Started = reference => turn.Process = reference.ToString(),
        });
        _turns[id] = turn;
        return turn.Process;
    }

    /// <summary>One agent process: the first brief or one follow-up.</summary>
    private sealed class Turn(string name)
    {
        private readonly CancellationTokenSource _stop = new();
        private Task<ProcessResult>? _task;

        public string? Process { get; set; }

        public bool IsRunning => _task is { IsCompleted: false };

        public void Start(IProcessRunner processes, ProcessSpec spec) => _task = processes.RunAsync(spec, _stop.Token);

        public async Task StopAsync()
        {
            await _stop.CancelAsync();
            try
            {
                if (_task is not null)
                {
                    await _task;
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        public RunnerStatus Status(string? worktree)
        {
            if (_task is null || !_task.IsCompleted)
            {
                return new RunnerStatus(RunnerActivity.Running, worktree);
            }

            if (!_task.IsCompletedSuccessfully)
            {
                return new RunnerStatus(RunnerActivity.Failed, worktree, Error: _task.Exception?.GetBaseException().Message ?? "The agent was stopped.");
            }

            var result = _task.Result;
            var (text, usage) = AgentOutput.Parse(result.StdOut);
            text = string.IsNullOrWhiteSpace(text) ? result.Combined : text;
            var tail = text.Length > 2000 ? text[^2000..] : text;
            var activity = result.ExitCode == 127 ? RunnerActivity.Failed : RunnerActivity.Finished;
            return new RunnerStatus(activity, worktree, tail, activity == RunnerActivity.Failed || !result.Success ? result.StdErr : null) { Usage = usage, Turn = name };
        }
    }
}
