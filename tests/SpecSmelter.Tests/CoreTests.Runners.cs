using System.Diagnostics;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Engine;
using SpecSmelter.Core.Infrastructure;
using SpecSmelter.Core.Runners;

namespace SpecSmelter.Tests;

/// <summary>Records what would be started. A process ends when the test says so or when it is stopped.</summary>
internal sealed class FakeProcesses : IProcessRunner
{
    private readonly TaskCompletionSource<ProcessResult> _end = new();

    public List<ProcessSpec> Started { get; } = [];

    public bool Stopped { get; private set; }

    public async Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken = default)
    {
        Started.Add(spec);
        try
        {
            return await _end.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            Stopped = true;
            throw;
        }
    }

    public void End(int exitCode, string stdOut) => _end.SetResult(new ProcessResult(exitCode, stdOut, "", false, TimeSpan.Zero));
}

public sealed class HeadlessRunnerTests
{
    private static readonly HarnessDefinition Claude = HarnessDefinition.BuiltIn("claude")!;
    private static readonly IReadOnlyList<string> Secrets = new CredentialOptions().SecretVariables;

    private static RunnerFollowUp FollowUp(string logs) => new() { Message = "Fix it", Harness = Claude, LogDirectory = logs };

    [Fact]
    public async Task Takes_a_follow_up_after_a_restart()
    {
        using var temp = new TempDirectory();
        var processes = new FakeProcesses();
        var restarted = new HeadlessRunner(processes, new FakeGit(), Secrets);
        var handle = new RunnerHandle("headless", "r1:implement", temp.Path, null);
        Assert.Equal(RunnerActivity.Lost, (await restarted.GetStatusAsync(handle, Factory.Ct)).Activity);

        await restarted.SendAsync(handle, FollowUp(Path.Combine(temp.Path, "logs")), Factory.Ct);

        Assert.Contains("Fix it", Assert.Single(processes.Started).StandardInput, StringComparison.Ordinal);
        Assert.Equal(RunnerActivity.Running, (await restarted.GetStatusAsync(handle, Factory.Ct)).Activity);
        await Assert.ThrowsAsync<RunnerException>(() => restarted.SendAsync(handle, FollowUp(temp.Path), Factory.Ct));
    }

    [Fact]
    public async Task Finds_a_process_that_outlived_the_factory()
    {
        using var temp = new TempDirectory();
        using var self = Process.GetCurrentProcess();
        var alive = ProcessReference.Of(self)!;
        var runner = new HeadlessRunner(new FakeProcesses(), new FakeGit(), Secrets);
        var handle = new RunnerHandle("headless", "r1:implement", temp.Path, null, alive.ToString());
        Assert.Equal(RunnerActivity.Running, (await runner.GetStatusAsync(handle, Factory.Ct)).Activity);

        // The same process id with another start time is another program.
        var reused = handle with { Process = (alive with { StartTicks = alive.StartTicks - TimeSpan.FromHours(1).Ticks }).ToString() };
        Assert.Equal(RunnerActivity.Lost, (await runner.GetStatusAsync(reused, Factory.Ct)).Activity);
    }

    [Fact]
    public async Task A_review_never_starts_in_an_old_worktree()
    {
        using var temp = new TempDirectory();
        var git = new FakeGit();
        var request = new RunnerStartRequest
        {
            RunId = "r1",
            Role = AgentRole.Review,
            Title = "Review",
            Prompt = "Review it",
            RepositoryPath = temp.Path,
            StartPoint = "b",
            Branch = "b-review-1",
            WorktreePath = temp.Path,
            HarnessName = "claude",
            Harness = Claude,
            LogDirectory = Path.Combine(temp.Path, "logs"),
        };
        await new HeadlessRunner(new FakeProcesses(), git, Secrets).StartAsync(request, Factory.Ct);
        Assert.Equal([temp.Path], git.RemovedWorktrees);
    }

    [Fact]
    public async Task Stops_the_agent()
    {
        using var temp = new TempDirectory();
        var processes = new FakeProcesses();
        var runner = new HeadlessRunner(processes, new FakeGit(), Secrets);
        var handle = new RunnerHandle("headless", "r1:implement", temp.Path, null);
        await runner.SendAsync(handle, FollowUp(temp.Path), Factory.Ct);

        Assert.True(await runner.StopAsync(handle, Factory.Ct));
        Assert.True(processes.Stopped);
        Assert.Equal(RunnerActivity.Failed, (await runner.GetStatusAsync(handle, Factory.Ct)).Activity);
    }

    [Fact]
    public async Task Reports_the_last_message_and_the_usage()
    {
        using var temp = new TempDirectory();
        var processes = new FakeProcesses();
        var runner = new HeadlessRunner(processes, new FakeGit(), Secrets);
        var handle = new RunnerHandle("headless", "r1:implement", temp.Path, null);
        await runner.SendAsync(handle, FollowUp(temp.Path), Factory.Ct);
        processes.End(0, """{"type":"result","subtype":"success","result":"All done.","total_cost_usd":0.42,"usage":{"input_tokens":10,"cache_creation_input_tokens":5,"cache_read_input_tokens":100,"output_tokens":7}}""");
        RunnerStatus status;
        do
        {
            await Task.Yield();
            status = await runner.GetStatusAsync(handle, Factory.Ct);
        }
        while (status.Activity == RunnerActivity.Running);

        Assert.Equal((RunnerActivity.Finished, "All done."), (status.Activity, status.LastMessage));
        Assert.Equal(new AgentUsage(15, 100, 7, 0.42m), status.Usage);
        Assert.NotNull(status.Turn);
    }

    [Fact]
    public async Task Agents_and_gates_never_see_the_tokens_of_the_factory()
    {
        using var temp = new TempDirectory();
        var processes = new FakeProcesses();
        await new HeadlessRunner(processes, new FakeGit(), Secrets).SendAsync(new RunnerHandle("headless", "r1:implement", temp.Path, null), FollowUp(temp.Path), Factory.Ct);
        processes.End(0, "");
        await new ScriptGate(processes, new FactoryOptions(), Secrets).RunAsync(temp.Path, new ProjectOptions { Gates = [new GateOptions { Name = "test", Run = "make test" }] }, temp.Path, 0, Factory.Ct);

        Assert.Equal(2, processes.Started.Count);
        Assert.All(processes.Started, spec => Assert.All(
            ["SPECSMELTER_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN", "SPECSMELTER_AZDO_PAT", "AZURE_DEVOPS_EXT_PAT"],
            name => Assert.True(spec.Environment!.TryGetValue(name, out var value) && value is null, name)));
    }

    [Fact]
    public async Task A_removed_variable_is_really_gone()
    {
        const string name = "SPECSMELTER_TEST_SECRET";
        Environment.SetEnvironmentVariable(name, "visible");
        var (shell, arguments) = ProcessRunner.Shell(OperatingSystem.IsWindows() ? "set" : "env");
        var result = await ProcessRunner.Instance.RunAsync(new ProcessSpec { FileName = shell, Arguments = arguments, Environment = new Dictionary<string, string?> { [name] = null } }, Factory.Ct);

        Assert.True(result.Success, result.Combined);
        Assert.DoesNotContain(name, result.StdOut, StringComparison.Ordinal);
    }
}

public sealed class AgentOutputTests
{
    [Theory]
    [InlineData("Claude AI usage limit reached|1765700000", true)]
    [InlineData("You've hit your session limit · resets 3pm", true)]
    [InlineData("Error: 429 Too Many Requests", true)]
    [InlineData("API Error: 529 overloaded_error", true)]
    [InlineData("You exceeded your current quota, please check your plan", true)]
    [InlineData("The tests fail because port 4290 is in use.", false)]
    [InlineData("I could not find the file.", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Knows_a_usage_limit(string? text, bool expected) => Assert.Equal(expected, AgentOutput.IsUsageLimit(text));

    [Fact]
    public void Other_output_stays_as_it_is()
    {
        Assert.Equal(("Done.\n{ not json \"result\"", null), AgentOutput.Parse("Done.\n{ not json \"result\""));
        Assert.Equal(("plain", null), AgentOutput.Parse("plain"));
    }
}

public sealed class ResultFileTests
{
    [Theory]
    [InlineData("approve", null, true)]
    [InlineData("changes", "nit", true)]
    [InlineData("changes", "minor", true)]
    [InlineData("changes", "major", false)]
    [InlineData("changes", "whatever", false)]
    [InlineData("approve", "critical", false)]
    [InlineData("changes", null, false)]
    public void Only_real_findings_block(string verdict, string? severity, bool approves)
    {
        var review = new ReviewResult { Verdict = verdict, Findings = severity is null ? [] : [new ReviewFinding { Severity = severity, Message = "x" }] };
        Assert.Equal(approves, review.Approves);
    }
}
