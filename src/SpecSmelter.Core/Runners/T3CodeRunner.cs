using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Core.Runners;

/// <summary>
/// Runs every agent as a T3 Code thread in its own worktree, through the host CLI <c>t3 thread</c>.
/// The factory owner watches and steers each run in T3 Code; SpecSmelter keeps all factory state.
/// T3 Code holds no factory state and never gets tracker credentials from SpecSmelter.
/// </summary>
public sealed partial class T3CodeRunner(T3Options options, IProcessRunner processes, ServerOptions? server = null) : IRunner
{
    /// <summary>The page of SpecSmelter that signs a browser in to T3 Code and sends it there.</summary>
    public const string SignInPath = "/t3";

    private readonly ServerOptions _server = server ?? new ServerOptions();

    public string Kind => RunnerKinds.T3;

    public async Task PrepareAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        var list = await T3Async(["thread", "list", "--project", repositoryPath, "--json"], null, cancellationToken);
        if (list.Success)
        {
            return;
        }

        if (!options.AutoAddProjects)
        {
            throw new RunnerException($"'{repositoryPath}' is not a T3 Code project. Add it with 't3 project add {repositoryPath}'. ({list.Combined})");
        }

        var add = await T3Async(["project", "add", repositoryPath], null, cancellationToken);
        if (!add.Success)
        {
            throw new RunnerException($"Cannot add '{repositoryPath}' to T3 Code: {add.Combined}");
        }
    }

    public async Task<RunnerHandle> StartAsync(RunnerStartRequest request, CancellationToken cancellationToken)
    {
        var args = BuildStartArguments(request);
        var result = await T3Async(args, request.Prompt, cancellationToken);
        if (!result.Success)
        {
            throw new RunnerException($"t3 thread start failed ({result.ExitCode}): {result.Combined}");
        }

        var threadId = ParseThreadId(result.StdOut)
            ?? throw new RunnerException($"t3 thread start printed no thread id: {result.StdOut}");
        return new RunnerHandle(Kind, threadId, null, null);
    }

    public IReadOnlyList<string> BuildStartArguments(RunnerStartRequest request)
    {
        var args = new List<string>
        {
            "thread", "start", request.RepositoryPath, "-",
            "--title", request.Title,
            "--worktree", request.StartPoint,
            "--branch", request.Branch,
            "--json",
        };

        // T3 Code takes --provider only together with --model.
        var model = request.Model ?? request.Harness.DefaultModel;
        if (!string.IsNullOrWhiteSpace(model) && !string.IsNullOrWhiteSpace(request.Harness.T3Provider))
        {
            args.AddRange(["--provider", request.Harness.T3Provider, "--model", model]);
        }

        return args;
    }

    public async Task<RunnerStatus> GetStatusAsync(RunnerHandle handle, CancellationToken cancellationToken)
    {
        var result = await T3Async(["thread", "show", handle.Id, "--json", "--messages", "1"], null, cancellationToken);
        if (!result.Success)
        {
            return new RunnerStatus(RunnerActivity.Unknown, Error: result.Combined);
        }

        var status = ParseStatus(result.StdOut);
        return status with { Link = LocalLink(status.Link) };
    }

    /// <summary>
    /// T3 Code links to its hosted web app. SpecSmelter leads to the T3 Code of this machine instead,
    /// through its own page, which signs the browser in.
    /// </summary>
    public string? LocalLink(string? link)
    {
        if (link is null)
        {
            return null;
        }

        var match = Uri.TryCreate(link, UriKind.Absolute, out var uri) ? ThreadPathRegex().Match(uri.AbsolutePath) : Match.Empty;
        return _server.PublicUrl(_server.Port) + SignInPath + (match.Success ? match.Value : "");
    }

    /// <summary>
    /// A link into the T3 Code of this machine that signs one browser in, once. The token is in the
    /// fragment, which browsers do not send to servers.
    /// </summary>
    /// <param name="path">The page in T3 Code, starting with a slash.</param>
    public async Task<string> SignInLinkAsync(string path, CancellationToken cancellationToken)
    {
        List<string> args = ["auth", "pairing", "create", "--ttl", "2m", "--label", "SpecSmelter", "--json"];
        if (!string.IsNullOrWhiteSpace(options.BaseDir))
        {
            args.AddRange(["--base-dir", AppPaths.ExpandHome(options.BaseDir)]);
        }

        var result = await RunAsync(args, null, cancellationToken);
        if (!result.Success)
        {
            throw new RunnerException($"t3 auth pairing create failed ({result.ExitCode}): {result.StdErr.Trim()}");
        }

        string? token = null;
        try
        {
            token = Text(JsonNode.Parse(result.StdOut)?["credential"]);
        }
        catch (JsonException)
        {
        }

        // The output is not part of the message: it may hold the token in another shape.
        return token is null
            ? throw new RunnerException("t3 auth pairing create printed no token that SpecSmelter can read.")
            : $"{_server.PublicUrl(options.Port)}{path}#token={Uri.EscapeDataString(token)}";
    }

    public async Task<RunnerHandle> SendAsync(RunnerHandle handle, RunnerFollowUp followUp, CancellationToken cancellationToken)
    {
        var result = await T3Async(["thread", "send", handle.Id, "-"], followUp.Message, cancellationToken);
        if (!result.Success)
        {
            throw new RunnerException($"t3 thread send failed ({result.ExitCode}): {result.Combined}");
        }

        return handle;
    }

    /// <summary>
    /// The t3 command line has no way to interrupt a thread: a message only queues behind the current
    /// turn. The engine keeps the run slot taken until the thread ends.
    /// </summary>
    public Task<bool> StopAsync(RunnerHandle handle, CancellationToken cancellationToken) => Task.FromResult(false);

    public async Task SettleAsync(RunnerHandle handle, CancellationToken cancellationToken)
    {
        var result = await T3Async(["thread", "settle", handle.Id], null, cancellationToken);
        if (!result.Success)
        {
            throw new RunnerException($"t3 thread settle failed ({result.ExitCode}): {result.Combined}");
        }
    }

    public Task CleanupAsync(RunnerHandle handle, string repositoryPath, CancellationToken cancellationToken)
    {
        // T3 Code owns its threads and worktrees; the thread stays as the record of the run.
        return Task.CompletedTask;
    }

    /// <summary>Reads the thread id from <c>t3 thread start --json</c>, tolerant to the exact shape.</summary>
    public static string? ParseThreadId(string output)
    {
        var text = output.Trim();
        if (text.Length == 0)
        {
            return null;
        }

        try
        {
            var node = JsonNode.Parse(text);
            var id = node?["threadId"]?.GetValue<string>()
                ?? node?["thread"]?["threadId"]?.GetValue<string>()
                ?? node?["id"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(id))
            {
                return id;
            }
        }
        catch (JsonException)
        {
        }
        catch (InvalidOperationException)
        {
        }

        var match = GuidRegex().Match(text);
        return match.Success ? match.Value : null;
    }

    /// <summary>Maps <c>t3 thread show --json</c> to a runner status.</summary>
    public static RunnerStatus ParseStatus(string json)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            return new RunnerStatus(RunnerActivity.Unknown, Error: "Unreadable t3 output: " + ex.Message);
        }

        var thread = root?["thread"] ?? root;
        var status = Text(thread?["status"])?.ToLowerInvariant() ?? "";
        var worktree = Text(thread?["worktreePath"]);
        var link = Text(thread?["link"]);
        var pending = Number(thread?["pendingRequestCount"]);
        var waiting = thread?["waitingForInput"] is JsonValue w && w.TryGetValue<bool>(out var b) && b;
        var activeRun = Text(thread?["activeRunId"]);
        var error = root?["error"] is JsonNode e && e.GetValueKind() != JsonValueKind.Null ? Text(e) ?? e.ToJsonString() : null;
        var lastMessage = root?["messages"] is JsonArray messages && messages.Count > 0
            ? Text(messages[^1]?["text"])
            : null;

        RunnerActivity activity;
        if (pending > 0 || waiting || status is "waiting" or "needs-input" or "needs_input" or "awaiting-input")
        {
            activity = RunnerActivity.WaitingForInput;
        }
        else if (status is "running" or "starting" or "queued" or "pending" or "busy" || !string.IsNullOrEmpty(activeRun))
        {
            activity = RunnerActivity.Running;
        }
        else if (error is not null || status is "failed" or "error" or "stopped" or "interrupted" or "cancelled")
        {
            activity = RunnerActivity.Failed;
        }
        else
        {
            activity = RunnerActivity.Finished;
        }

        return new RunnerStatus(activity, worktree, lastMessage, error, link);
    }

    private async Task<ProcessResult> T3Async(IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken)
    {
        var all = new List<string>(args);
        if (!string.IsNullOrWhiteSpace(options.BaseDir))
        {
            all.InsertRange(2, ["--base-dir", AppPaths.ExpandHome(options.BaseDir)]);
        }

        return await RunAsync(all, stdin, cancellationToken);
    }

    private Task<ProcessResult> RunAsync(IReadOnlyList<string> args, string? stdin, CancellationToken cancellationToken) =>
        processes.RunAsync(
            new ProcessSpec
            {
                FileName = ProcessRunner.FindOnPath(options.Executable) ?? options.Executable,
                Arguments = args,
                StandardInput = stdin,
                Timeout = TimeSpan.FromMinutes(2),
            },
            cancellationToken);

    private static string? Text(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    private static int Number(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidRegex();

    [GeneratedRegex("/threads/[^/]+/[^/]+$")]
    private static partial Regex ThreadPathRegex();
}
