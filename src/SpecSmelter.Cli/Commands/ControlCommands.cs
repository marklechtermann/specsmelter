using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using SpecSmelter.Cli.Daemon;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SpecSmelter.Cli.Commands;

internal static class Actions
{
    public static async Task<int> PostAsync(AppPaths paths, string path, CancellationToken cancellationToken)
    {
        using var client = await Cli.RequireDaemonAsync(paths, cancellationToken);
        if (client is null)
        {
            return 3;
        }

        using var response = await client.PostAsync(path, cancellationToken);
        var result = await response.Content.ReadFromJsonAsync<ActionDto>(DaemonInfo.Json, cancellationToken);
        var message = Markup.Escape(result?.Message ?? response.ReasonPhrase ?? "");
        AnsiConsole.MarkupLine(response.IsSuccessStatusCode ? $"{Cli.Ok} {message}" : $"{Cli.Fail} {message}");
        return response.IsSuccessStatusCode ? 0 : 1;
    }
}

public sealed class PauseCommand : AsyncCommand<ConfigSettings>
{
    public override Task<int> ExecuteAsync(CommandContext context, ConfigSettings settings, CancellationToken cancellationToken) =>
        Actions.PostAsync(settings.Paths(), "api/pause", cancellationToken);
}

public sealed class ResumeCommand : AsyncCommand<ResumeCommand.Settings>
{
    public sealed class Settings : ConfigSettings
    {
        [CommandOption("--project <NAME>")]
        [Description("Resume this project: its lane after the circuit breaker, and automatic merging after a red base branch.")]
        public string? Project { get; init; }
    }

    public override Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken) =>
        Actions.PostAsync(settings.Paths(), settings.Project is null ? "api/resume" : $"api/lanes/{Uri.EscapeDataString(settings.Project)}/resume", cancellationToken);
}

public sealed class PollCommand : AsyncCommand<ConfigSettings>
{
    public override Task<int> ExecuteAsync(CommandContext context, ConfigSettings settings, CancellationToken cancellationToken) =>
        Actions.PostAsync(settings.Paths(), "api/poll", cancellationToken);
}

public sealed class CancelCommand : AsyncCommand<CancelCommand.Settings>
{
    public sealed class Settings : ConfigSettings
    {
        [CommandArgument(0, "<RUN>")]
        [Description("The run id, for example r261214-170233-a3f9.")]
        public string RunId { get; init; } = "";

        [CommandOption("--reason <TEXT>")]
        [Description("Why the run is cancelled; written to the ticket.")]
        public string? Reason { get; init; }
    }

    public override Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        var path = $"api/runs/{Uri.EscapeDataString(settings.RunId)}/cancel";
        if (settings.Reason is not null)
        {
            path += "?reason=" + Uri.EscapeDataString(settings.Reason);
        }

        return Actions.PostAsync(settings.Paths(), path, cancellationToken);
    }
}

public sealed class RunsCommand : AsyncCommand<RunsCommand.Settings>
{
    public sealed class Settings : JsonSettings
    {
        [CommandOption("-a|--all")]
        [Description("Show recent runs, not only open ones.")]
        public bool All { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        using var client = await Cli.RequireDaemonAsync(settings.Paths(), cancellationToken);
        if (client is null)
        {
            return 3;
        }

        var runs = await client.GetAsync<List<RunRecord>>(settings.All ? "api/runs?limit=100" : "api/runs?scope=open", cancellationToken) ?? [];
        if (settings.Json)
        {
            Console.WriteLine(JsonSerializer.Serialize(runs, DaemonInfo.Json));
            return 0;
        }

        if (runs.Count == 0)
        {
            AnsiConsole.MarkupLine("[grey]No runs.[/]");
            return 0;
        }

        RenderRuns(runs, settings.All ? "Recent runs" : "Open runs");
        return 0;
    }

    internal static void RenderRuns(IReadOnlyList<RunRecord> runs, string title)
    {
        var table = new Table().Border(TableBorder.Rounded).BorderStyle(new Style(Color.Grey)).Title($"[bold]{title}[/]");
        table.AddColumns("Run", "Ticket", "State", "Rounds", "Agent", "Age", "Links");
        foreach (var run in runs)
        {
            var links = new List<string>();
            if (run.ThreadLink is not null)
            {
                links.Add($"[link={run.ThreadLink}]thread[/]");
            }

            if (run.PullRequestUrl is not null)
            {
                links.Add($"[link={run.PullRequestUrl}]PR #{run.PullRequestNumber}[/]");
            }

            if (!string.IsNullOrEmpty(run.WorkItemUrl))
            {
                links.Add($"[link={run.WorkItemUrl}]ticket[/]");
            }

            var phase = run.Phase is RunPhase.None or RunPhase.Finished ? "" : $"\n[grey]{run.Phase}[/]";
            table.AddRow(
                $"[bold]{Markup.Escape(run.RunId)}[/]\n[grey]{Markup.Escape(run.Project)}[/]",
                $"{Markup.Escape(run.WorkItemId)} {Markup.Escape(StatusCommand.Short(run.WorkItemTitle, 48))}",
                Cli.StateMarkup(run.State.ToString()) + phase,
                $"repair {run.RepairRound}\nreview {run.ReviewRound}" + (run.PullRequestRound > 0 ? $"\nfollow-up {run.PullRequestRound}" : "") + (run.ConflictRound > 0 ? $"\nconflicts {run.ConflictRound}" : ""),
                Markup.Escape(run.Harness ?? "-"),
                Cli.Ago(run.CreatedAt),
                links.Count == 0 ? "-" : string.Join(" ", links));
        }

        AnsiConsole.Write(table);
    }
}

public sealed class ShowCommand : AsyncCommand<ShowCommand.Settings>
{
    public sealed class Settings : JsonSettings
    {
        [CommandArgument(0, "<RUN>")]
        [Description("The run id.")]
        public string RunId { get; init; } = "";
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        using var client = await Cli.RequireDaemonAsync(settings.Paths(), cancellationToken);
        if (client is null)
        {
            return 3;
        }

        RunDetailDto? detail;
        try
        {
            detail = await client.GetAsync<RunDetailDto>($"api/runs/{Uri.EscapeDataString(settings.RunId)}", cancellationToken);
        }
        catch (HttpRequestException)
        {
            detail = null;
        }

        if (detail is null)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} Run {Markup.Escape(settings.RunId)} not found.");
            return 1;
        }

        if (settings.Json)
        {
            Console.WriteLine(JsonSerializer.Serialize(detail, DaemonInfo.Json));
            return 0;
        }

        var run = detail.Run;
        Cli.Header(run.RunId);
        var grid = new Grid().AddColumn(new GridColumn().NoWrap().PadRight(2)).AddColumn();
        grid.AddRow("[grey]Ticket[/]", $"{Markup.Escape(run.Project)} {Markup.Escape(run.WorkItemId)}: {Markup.Escape(run.WorkItemTitle)}");
        grid.AddRow("[grey]State[/]", $"{Cli.StateMarkup(run.State.ToString())} [grey]({run.Phase})[/]");
        grid.AddRow("[grey]Branch[/]", Markup.Escape(run.Branch ?? "-"));
        grid.AddRow("[grey]Agent[/]", $"{Markup.Escape(run.Harness ?? "-")} {Markup.Escape(run.Model ?? "")} [grey]review:[/] {Markup.Escape(run.ReviewHarness ?? "-")}");
        grid.AddRow("[grey]Gate[/]", Markup.Escape(run.GateSummary ?? "-"));
        if (run.ThreadLink is not null)
        {
            grid.AddRow("[grey]Thread[/]", $"[link]{Markup.Escape(run.ThreadLink)}[/]");
        }

        foreach (var review in run.CurrentReviews)
        {
            var state = Markup.Escape(ReviewState(review));
            grid.AddRow("[grey]Review[/]", $"{review.Number} {Markup.Escape(review.Name)}: {state}" + (review.ThreadLink is null ? "" : $" [link]{Markup.Escape(review.ThreadLink)}[/]"));
        }

        if (run.PullRequestUrl is not null)
        {
            grid.AddRow("[grey]Pull request[/]", $"[link]{Markup.Escape(run.PullRequestUrl)}[/]");
        }

        if (run.PullRequestNote is not null)
        {
            grid.AddRow("[grey]Note[/]", Markup.Escape(run.PullRequestNote));
        }

        if (run.AutoMerge is { } merge)
        {
            var verdict = merge.Merged ? "merged by SpecSmelter" : merge.Verdict switch
            {
                AutoMergeVerdict.Passed => "every rule passed",
                AutoMergeVerdict.Waiting => "waits: ",
                _ => "a person merges: ",
            } + string.Join(" ", merge.Reasons);
            grid.AddRow("[grey]Automatic merge[/]", Markup.Escape(verdict));
        }

        if (run.Usage is { } usage)
        {
            grid.AddRow("[grey]Usage[/]", StatsCommand.Describe(usage));
        }

        if (run.Question is not null)
        {
            grid.AddRow("[yellow]Needs[/]", Markup.Escape(run.Question));
        }

        if (run.LastError is not null)
        {
            grid.AddRow("[red]Error[/]", Markup.Escape(run.LastError));
        }

        AnsiConsole.Write(grid);
        AnsiConsole.WriteLine();
        var table = new Table().Border(TableBorder.Simple).BorderStyle(new Style(Color.Grey)).Title("[bold]Events[/]");
        table.AddColumns("Time", "Kind", "Transition", "Message");
        foreach (var e in detail.Events)
        {
            var transition = e.From is null ? "" : $"{Cli.StateMarkup(e.From.ToString()!)} → {Cli.StateMarkup(e.To.ToString()!)}";
            table.AddRow(e.At.ToLocalTime().ToString("MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture), Markup.Escape(e.Kind), transition, Markup.Escape(e.Message));
        }

        AnsiConsole.Write(table);
        if (detail.Logs.Count > 0)
        {
            AnsiConsole.MarkupLine($"[grey]Files:[/] {Markup.Escape(string.Join(", ", detail.Logs))}");
        }

        return 0;
    }

    private static string ReviewState(ReviewRun review) =>
        review.Result is { } result ? $"{result.Verdict}, {result.Findings.Count} finding(s)"
        : review.RetryAt is not null ? "waits for the usage limit"
        : review.IsAtWork ? "at work"
        : "waits to start";
}

public sealed class OpenCommand : AsyncCommand<OpenCommand.Settings>
{
    public sealed class Settings : ConfigSettings
    {
        [CommandOption("--no-browser")]
        [Description("Only print the URL.")]
        public bool NoBrowser { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        using var client = await Cli.RequireDaemonAsync(settings.Paths(), cancellationToken);
        if (client is null)
        {
            return 3;
        }

        var url = client.Info.BrowserUrl;
        AnsiConsole.MarkupLine($"Dashboard: [bold link]{url}[/]");
        if (!settings.NoBrowser)
        {
            TryOpenBrowser(url);
        }

        return 0;
    }

    private static void TryOpenBrowser(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start("open", url)?.Dispose();
            }
            else if (Environment.GetEnvironmentVariable("DISPLAY") is not null || Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is not null)
            {
                Process.Start("xdg-open", url)?.Dispose();
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // No browser here (headless machine); the URL is printed above.
        }
    }
}

public sealed class VersionCommand : Command<ConfigSettings>
{
    public override int Execute(CommandContext context, ConfigSettings settings, CancellationToken cancellationToken)
    {
        var paths = settings.Paths();
        var grid = new Grid().AddColumn(new GridColumn().NoWrap().PadRight(2)).AddColumn();
        grid.AddRow("[grey]Version[/]", $"[bold]{Markup.Escape(AppVersion.Short)}[/] [grey]({Markup.Escape(AppVersion.Full)})[/]");
        grid.AddRow("[grey]Runtime[/]", Markup.Escape($"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} on {System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}"));
        grid.AddRow("[grey]Config[/]", Markup.Escape(paths.ConfigFile));
        grid.AddRow("[grey]State[/]", Markup.Escape(paths.StateDirectory));
        AnsiConsole.Write(grid);
        return 0;
    }
}
