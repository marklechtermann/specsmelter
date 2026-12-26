using System.Globalization;
using Microsoft.Extensions.Logging;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Core.Engine;

/// <summary>
/// What the factory does, for the log file. Everything the dashboard shows is also in the log, so that
/// people can find out afterwards what happened.
/// </summary>
public sealed partial class FactoryEngine
{
    /// <summary>Adds to the history of a run, and to the log.</summary>
    private void Record(string runId, string kind, string message, FactoryState? from = null, FactoryState? to = null)
    {
        _store.AddEvent(runId, kind, message, from, to);
        var level = kind == "limit" || (to?.WaitsForHuman() ?? false) ? LogLevel.Warning : LogLevel.Information;
        if (from is not null && to is not null)
        {
            var run = _store.Get(runId);
            _logger.Log(level, "{RunId} [{Kind}] {Project} {Ticket}: {From} -> {To}. {Message}", runId, kind, run?.Project, run?.WorkItemId, from, to, LogText.Line(message));
            return;
        }

        _logger.Log(level, "{RunId} [{Kind}] {Message}", runId, kind, LogText.Line(message));
    }

    /// <summary>Tells the dashboard, and the log. Where a run event says the same, only that one is logged.</summary>
    private void Announce(string kind, string message, string? runId = null, string level = "info")
    {
        _bus.Publish(kind, message, runId, level);
        _logger.Log(level switch { "error" => LogLevel.Error, "warn" => LogLevel.Warning, _ => LogLevel.Information }, "[{Kind}] {Message}", kind, LogText.Line(message));
    }

    /// <summary>One line per project and poll: what was found, what runs, and why something waits.</summary>
    private void LogPoll(ProjectContext context, TimeSpan duration)
    {
        var health = context.Health;
        var now = _time.GetUtcNow();
        var open = _store.OpenRuns().Where(r => string.Equals(r.Project, context.Name, StringComparison.OrdinalIgnoreCase))
            .Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.WorkItemId} {r.State}/{r.Phase} since {(now - r.CreatedAt).TotalMinutes:0} min"))
            .ToList();
        var waiting = health.Waiting.Count == 0 ? "" : "; " + string.Join(", ", health.Waiting);
        _logger.Log(health.LastError is null ? LogLevel.Information : LogLevel.Error, "Poll {Project}: {Result}; {Open}{Waiting} ({Duration:0} ms)",
            context.Name,
            health.LastError is null ? string.Create(CultureInfo.InvariantCulture, $"{health.ReadyCount} ready") : "failed: " + LogText.Line(health.LastError),
            open.Count == 0 ? "no open runs" : "open runs: " + string.Join(", ", open),
            LogText.Line(waiting),
            duration.TotalMilliseconds);
    }
}
