using System.Diagnostics;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Infrastructure;
using SpecSmelter.Core.Storage;

namespace SpecSmelter.Tests;

/// <summary>The parts below the engine that several runs use at the same time.</summary>
public sealed class ParallelTests
{
    [Fact]
    public async Task A_keyed_lock_lets_one_in_per_key()
    {
        var locks = new KeyedLock();
        var (inside, most) = (0, 0);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
        {
            using (await locks.EnterAsync("a", Factory.Ct))
            {
                most = Math.Max(most, ++inside);
                await Task.Yield();
                inside--;
            }
        }));
        Assert.Equal(1, most);

        // Another key does not wait, and leaving twice does not let two in.
        var a = await locks.EnterAsync("a", Factory.Ct);
        using (await locks.EnterAsync("b", Factory.Ct).WaitAsync(TimeSpan.FromSeconds(10), Factory.Ct))
        {
        }

        a.Dispose();
        a.Dispose();
        using var again = await locks.EnterAsync("a", Factory.Ct);
        Assert.False(locks.EnterAsync("a", Factory.Ct).IsCompleted);
    }

    [Fact]
    public async Task Who_stops_waiting_for_a_lock_leaves_it_usable()
    {
        var locks = new KeyedLock();
        using var stop = new CancellationTokenSource();
        var first = await locks.EnterAsync("a", Factory.Ct);
        var waiting = locks.EnterAsync("a", stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        first.Dispose();
        using var next = await locks.EnterAsync("a", Factory.Ct).WaitAsync(TimeSpan.FromSeconds(10), Factory.Ct);
    }

    [Fact]
    public void The_store_takes_writes_and_reads_at_the_same_time()
    {
        using var temp = new TempDirectory();
        var store = new RunStore(Path.Combine(temp.Path, "runs.db"));
        Parallel.For(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 16 }, i =>
        {
            store.Save(new RunRecord { RunId = $"r{i}", Project = "demo", WorkItemId = $"{i}", State = FactoryState.Running, CreatedAt = DateTimeOffset.UtcNow });
            store.AddEvent($"r{i}", "note", "Something happened.");
            store.SetSetting($"s{i % 10}", $"{i}");
            Assert.NotNull(store.Get($"r{i}"));
            Assert.NotEmpty(store.OpenRuns());
        });
        Assert.Equal(200, store.OpenRuns().Count);
    }

    /// <summary>A build server or a daemon that a command starts keeps the output open. Nobody waits for it.</summary>
    [Fact]
    public async Task A_command_ends_although_something_it_started_goes_on()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses sh.");
        var (result, took) = await RunAsync("sleep 25 & echo done", TimeSpan.FromSeconds(60));
        Assert.Equal((0, "done", false), (result.ExitCode, result.StdOut.Trim(), result.TimedOut));
        Assert.True(took < TimeSpan.FromSeconds(20), $"It took {took}.");
    }

    [Theory]
    [InlineData("sleep 25 & sleep 25", null)]
    [InlineData("sleep 25", 5_000_000)]
    public async Task A_command_that_hangs_ends_with_its_time_limit(string script, int? input)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses sh.");
        var (result, took) = await RunAsync(script, TimeSpan.FromSeconds(1), input is { } length ? new string('x', length) : null);
        Assert.True(result.TimedOut);
        Assert.True(took < TimeSpan.FromSeconds(20), $"It took {took}.");
    }

    private static async Task<(ProcessResult Result, TimeSpan Took)> RunAsync(string script, TimeSpan limit, string? input = null)
    {
        var watch = Stopwatch.StartNew();
        var result = await ProcessRunner.Instance.RunAsync(new ProcessSpec { FileName = "sh", Arguments = ["-c", script], Timeout = limit, StandardInput = input }, Factory.Ct);
        return (result, watch.Elapsed);
    }

    [Theory]
    [InlineData(405, "Base branch was modified. Review and try the merge again.", MergeRefusal.NotNow)]
    [InlineData(405, "Pull Request is not mergeable", MergeRefusal.NotNow)]
    [InlineData(409, "Head branch was modified. Review and try the merge again.", MergeRefusal.NotNow)]
    [InlineData(403, "You have exceeded a secondary rate limit.", MergeRefusal.NotNow)]
    [InlineData(429, null, MergeRefusal.NotNow)]
    [InlineData(502, "Bad Gateway", MergeRefusal.Unknown)]
    [InlineData(405, "At least 1 approving review is required by reviewers with write access.", MergeRefusal.Final)]
    [InlineData(403, "Resource not accessible by personal access token", MergeRefusal.Final)]
    public void A_refused_merge_says_whether_another_try_makes_sense(int status, string? message, MergeRefusal expected) =>
        Assert.Equal((false, false, expected), (MergeOutcome.Refused(status, message).Merged, MergeOutcome.Refused(status, message).Accepted, MergeOutcome.Refused(status, message).Kind));

    [Fact]
    public void Rounds_for_conflicts_must_not_be_negative()
    {
        Assert.Equal(5, new FactoryConfig().Factory.ConflictRounds);
        Assert.Contains(ConfigLoader.Validate(ConfigLoader.Parse("factory:\n  conflictRounds: -1\n")), p => p.Contains("factory.conflictRounds", StringComparison.Ordinal));
    }
}
