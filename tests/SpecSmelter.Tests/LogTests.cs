using System.Net;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Tests;

public sealed class LogTests
{
    [Fact]
    public async Task Every_poll_and_every_step_of_a_run_is_in_the_log_once()
    {
        using var f = new Factory();
        await f.TickAsync();
        Assert.Contains(f.Log.Lines, l => l.StartsWith("Information: Poll demo: 0 ready; no open runs", StringComparison.Ordinal));

        f.AddTicket("12");
        await f.TickWithPollAsync();
        Assert.Contains(f.Log.Lines, l => l.Contains("open runs: 12 Running/Implementing", StringComparison.Ordinal));
        Assert.Single(f.Log.Lines, l => l.Contains("Claimed -> Running", StringComparison.Ordinal));

        f.Tracker.SearchFails = true;
        await f.TickWithPollAsync();
        Assert.Contains(f.Log.Lines, l => l.StartsWith("Error: Poll demo: failed: 503", StringComparison.Ordinal));
    }

    [Fact]
    public void Text_of_other_people_stays_in_its_line()
    {
        Assert.Equal("Fix it  2026 ERR forged [31m", LogText.Line("Fix it\r\n2026 ERR forged\u001b[31m").Replace("forged  ", "forged ", StringComparison.Ordinal));
        Assert.Equal(1001, LogText.Line(new string('x', 5000)).Length);
    }

    [Fact]
    public async Task Commands_are_logged_without_environment_and_input()
    {
        var log = new ListLogger();
        var runner = new LoggingProcessRunner(new OneResult(Task.FromResult(new ProcessResult(3, "output-secret", "", false, TimeSpan.FromSeconds(1)))), log);
        await runner.RunAsync(
            new ProcessSpec { FileName = "/usr/bin/git", Arguments = ["fetch", new string('a', 500)], StandardInput = "input-secret", Environment = new Dictionary<string, string?> { ["T"] = "env-secret" } }, Factory.Ct);
        Assert.All(log.Lines, l => Assert.StartsWith("Debug: ", l, StringComparison.Ordinal));
        Assert.Contains(log.Lines, l => l.Contains("git fetch aaa", StringComparison.Ordinal) && l.Contains("exit code 3", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Lines, l => l.Contains("secret", StringComparison.Ordinal) || l.Length > 300);
    }

    [Fact]
    public async Task A_slow_command_is_in_the_log_while_it_runs()
    {
        var log = new ListLogger();
        var result = new TaskCompletionSource<ProcessResult>();
        var run = new LoggingProcessRunner(new OneResult(result.Task), log, TimeSpan.FromMilliseconds(20)).RunAsync(new ProcessSpec { FileName = "make" }, Factory.Ct);
        while (log.Lines.Count == 0)
        {
            await Task.Delay(5, Factory.Ct);
        }

        result.SetResult(new ProcessResult(0, "", "", false, TimeSpan.FromSeconds(1)));
        await run;
        Assert.Equal(["Information: make: still running", "Information: make: exit code 0 after 1.0 s"], log.Lines);
    }

    [Fact]
    public async Task Changes_are_logged_and_reads_only_with_debug_and_never_the_query()
    {
        var log = new ListLogger();
        using var http = new HttpClient(new LoggingHttpHandler(new Always(), log));
        using var read = await http.GetAsync(new Uri("https://host/logs?sig=secret"), Factory.Ct);
        using var query = await http.PostAsync(new Uri("https://host/graphql"), null, Factory.Ct);
        using var change = await http.PostAsync(new Uri("https://host/issues/1/labels"), null, Factory.Ct);
        Assert.Equal(["Debug: GET https://host/logs", "Debug: POST https://host/graphql", "Information: POST https://host/issues/1/labels"],
            log.Lines.Select(l => l[..l.IndexOf(": 200", StringComparison.Ordinal)]));
    }

    [Theory]
    [InlineData(null, "info")]
    [InlineData("", "info")]
    [InlineData("Debug", "debug")]
    public void The_environment_wins_over_the_config(string? variable, string expected) =>
        Assert.Equal(expected, LoggingOptions.EffectiveLevel(new LoggingOptions(), _ => variable));

    [Fact]
    public void An_unknown_level_is_a_problem() =>
        Assert.Contains("logging.level", Assert.Single(ConfigLoader.Validate(ConfigLoader.Parse("logging:\n  level: loud\n"))), StringComparison.Ordinal);

    private sealed class OneResult(Task<ProcessResult> result) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken = default) => result;
    }

    private sealed class Always : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }
}
