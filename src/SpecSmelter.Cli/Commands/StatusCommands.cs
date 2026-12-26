using System.ComponentModel;
using System.Text.Json;
using SpecSmelter.Cli.Daemon;
using SpecSmelter.Core.Domain;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SpecSmelter.Cli.Commands;

public sealed class StatusCommand : AsyncCommand<JsonSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, JsonSettings settings, CancellationToken cancellationToken)
    {
        var paths = settings.Paths();
        using var client = await DaemonClient.ConnectAsync(paths, cancellationToken);
        if (client is null)
        {
            if (settings.Json)
            {
                Console.WriteLine("{\"running\":false}");
            }
            else
            {
                AnsiConsole.MarkupLine($"{Cli.Skip} SpecSmelter is [bold]not running[/]. Start it with [bold]specsmelter up[/].");
            }

            return 3;
        }

        var status = await client.GetAsync<StatusDto>("api/status", cancellationToken);
        var runs = await client.GetAsync<List<RunRecord>>("api/runs?scope=open", cancellationToken) ?? [];
        if (status is null)
        {
            return 1;
        }

        if (settings.Json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { running = true, status, runs }, DaemonInfo.Json));
            return 0;
        }

        Render(status, runs, client.Info);
        return 0;
    }

    private static void Render(StatusDto status, IReadOnlyList<RunRecord> runs, DaemonInfo info)
    {
        Cli.Header($"v{status.Version}");
        var state = status.Paused ? "[yellow]paused[/]" : status.ShadowMode ? "[aqua]shadow mode[/]" : "[green]running[/]";
        var grid = new Grid().AddColumn(new GridColumn().NoWrap().PadRight(2)).AddColumn();
        grid.AddRow("[grey]Factory[/]", $"{state}, up {Cli.Duration(TimeSpan.FromSeconds(status.UptimeSeconds))}, pid {status.Pid}");
        grid.AddRow("[grey]Dashboard[/]", $"[link]{info.BrowserUrl}[/]");
        grid.AddRow("[grey]Runner[/]", $"{Markup.Escape(status.Runner)}, {status.ActiveRuns} of {status.MaxParallelRuns} slots busy");
        grid.AddRow("[grey]Polling[/]", $"every {status.PollIntervalSeconds}s, last {Cli.Ago(status.LastPollAt)}, next {Cli.Ago(status.NextPollAt)}");
        var counts = string.Join("  ", status.Counts.Where(c => c.Value > 0).Select(c => $"{Cli.StateMarkup(c.Key)} {c.Value}"));
        grid.AddRow("[grey]Runs[/]", counts.Length == 0 ? "[grey]none yet[/]" : counts);
        AnsiConsole.Write(grid);
        AnsiConsole.WriteLine();

        if (status.Projects.Count == 0)
        {
            AnsiConsole.MarkupLine($"{Cli.Warn} No projects yet. Run [bold]specsmelter add[/] in your repository.");
        }
        else
        {
            var projects = new Table().Border(TableBorder.Rounded).BorderStyle(new Style(Color.Grey)).Title("[bold]Projects[/]");
            projects.AddColumns("Project", "Tracker", "Repository", "Agents", "Merge", "Ready", "Health");
            foreach (var p in status.Projects)
            {
                var health = p.LastError is not null ? $"[red]{Markup.Escape(Short(p.LastError, 60))}[/]"
                    : p.SettingsProblem is not null ? $"[yellow]old settings: {Markup.Escape(Short(p.SettingsProblem, 60))}[/]"
                    : p.LanePaused ? "[yellow]lane paused[/]"
                    : !p.Enabled ? "[grey]disabled[/]"
                    : $"[green]ok[/] [grey]{Cli.Ago(p.LastPollAt)}[/]";
                projects.AddRow(
                    $"[bold]{Markup.Escape(p.Name)}[/]",
                    $"{Markup.Escape(p.Tracker)}\n[grey]{Markup.Escape(p.TrackerTarget)}[/]",
                    $"{Markup.Escape(p.Repository)}\n[grey]{Markup.Escape(p.BaseBranch)}[/]",
                    $"{Markup.Escape(p.Implement.Harness)} [grey]→ review[/] {Markup.Escape(p.Review.Harness)}",
                    p.AutoMergeOff is not null ? $"[yellow]switched off[/]\n[grey]{Markup.Escape(Short(p.AutoMergeOff, 60))}[/]" : p.AutoMerge switch { "on" => "automatic", "shadow" => "people [grey](shadow)[/]", _ => "people" },
                    p.ReadyCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    health);
            }

            AnsiConsole.Write(projects);
        }

        if (runs.Count == 0)
        {
            AnsiConsole.MarkupLine("[grey]No open runs.[/]");
            return;
        }

        RunsCommand.RenderRuns(runs, "Open runs");
        foreach (var run in runs.Where(r => r.State is FactoryState.NeedsHuman or FactoryState.NeedsInfo && r.Question is not null))
        {
            AnsiConsole.MarkupLine($"{Cli.Warn} [bold]{Markup.Escape(run.RunId)}[/] {Markup.Escape(Short(run.Question!, 200))}");
        }
    }

    internal static string Short(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}

public sealed class CheckCommand : AsyncCommand<JsonSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, JsonSettings settings, CancellationToken cancellationToken)
    {
        var paths = settings.Paths();
        Core.Configuration.FactoryConfig config;
        try
        {
            config = await Core.Configuration.ConfigLoader.LoadAsync(paths, new Core.Infrastructure.GitProjectFiles(new Core.Infrastructure.Git(Core.Infrastructure.ProcessRunner.Instance)), cancellationToken);
        }
        catch (Core.Configuration.ConfigException ex)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} [red]The config file is invalid:[/] {Markup.Escape(ex.Message)}");
            return 1;
        }

        var running = await DaemonClient.ConnectAsync(paths, cancellationToken);
        running?.Dispose();
        var processes = Core.Infrastructure.ProcessRunner.Instance;
        var checker = new Core.Checks.PrerequisiteChecker(processes, new Core.Infrastructure.CredentialProvider(config.Credentials, processes, TimeProvider.System));

        IReadOnlyList<Core.Checks.CheckResult> results = [];
        if (settings.Json)
        {
            results = await checker.RunAsync(config, paths, running is not null, cancellationToken);
            Console.WriteLine(JsonSerializer.Serialize(results, DaemonInfo.Json));
            return results.Any(r => r.Blocks) ? 1 : 0;
        }

        Cli.Header("check");
        await AnsiConsole.Status().Spinner(Spinner.Known.Dots).SpinnerStyle(new Style(Cli.Accent))
            .StartAsync("Checking tools, logins and projects...", async _ => results = await checker.RunAsync(config, paths, running is not null, cancellationToken));

        var table = new Table().Border(TableBorder.Rounded).BorderStyle(new Style(Color.Grey));
        table.AddColumn(new TableColumn("").NoWrap());
        table.AddColumn(new TableColumn("Check").NoWrap());
        table.AddColumn("Result");
        foreach (var group in results.GroupBy(r => r.Category))
        {
            table.AddRow(new Markup(""), new Markup($"[bold rgb(255,122,26)]{Markup.Escape(group.Key)}[/]"), new Markup(""));
            foreach (var r in group)
            {
                var icon = r.Status switch
                {
                    Core.Checks.CheckStatus.Ok => Cli.Ok,
                    Core.Checks.CheckStatus.Warn => Cli.Warn,
                    Core.Checks.CheckStatus.Fail => Cli.Fail,
                    _ => Cli.Skip,
                };
                var detail = Markup.Escape(r.Detail);
                if (r.Hint is not null && r.Status != Core.Checks.CheckStatus.Ok)
                {
                    detail += $"\n[grey]→ {Markup.Escape(r.Hint)}[/]";
                }

                table.AddRow(new Markup(icon), new Markup(Markup.Escape(r.Name)), new Markup(detail));
            }
        }

        AnsiConsole.Write(table);
        var failed = results.Count(r => r.Status == Core.Checks.CheckStatus.Fail);
        var warned = results.Count(r => r.Status == Core.Checks.CheckStatus.Warn);
        if (failed == 0)
        {
            AnsiConsole.MarkupLine($"{Cli.Ok} [green]Ready.[/] {warned} warning(s). Start the factory with [bold]specsmelter up[/].");
            return 0;
        }

        AnsiConsole.MarkupLine($"{Cli.Fail} [red]{failed} check(s) failed[/], {warned} warning(s). Fix the failed ones before [bold]specsmelter up[/].");
        return 1;
    }
}

public sealed class LogsCommand : AsyncCommand<LogsCommand.Settings>
{
    public sealed class Settings : ConfigSettings
    {
        [CommandOption("-f|--follow")]
        [Description("Keep printing new lines (Ctrl+C stops).")]
        public bool Follow { get; init; }

        [CommandOption("-n|--lines <N>")]
        [Description("How many lines to show.")]
        [DefaultValue(50)]
        public int Lines { get; init; } = 50;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        var paths = settings.Paths();
        if (!File.Exists(paths.LogFile))
        {
            AnsiConsole.MarkupLine($"{Cli.Skip} No log yet at {Markup.Escape(paths.LogFile)}.");
            return 0;
        }

        foreach (var line in Tail(paths.LogFile, settings.Lines))
        {
            WriteLine(line);
        }

        if (!settings.Follow)
        {
            return 0;
        }

        var reader = Open();
        reader.BaseStream.Seek(0, SeekOrigin.End);
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                // A shorter file under the same name is a new one: the log was rotated.
                if (File.Exists(paths.LogFile) && new FileInfo(paths.LogFile).Length < reader.BaseStream.Position)
                {
                    reader.Dispose();
                    reader = Open();
                    continue;
                }

                try
                {
                    await Task.Delay(500, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            WriteLine(line);
        }

        reader.Dispose();
        return 0;

        StreamReader Open() => new(new FileStream(paths.LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
    }

    private static void WriteLine(string line)
    {
        var escaped = Markup.Escape(line);
        var colored = line.Contains(" ERR ", StringComparison.Ordinal) || line.Contains(" CRT ", StringComparison.Ordinal) ? $"[red]{escaped}[/]"
            : line.Contains(" WRN ", StringComparison.Ordinal) ? $"[yellow]{escaped}[/]"
            : escaped;
        AnsiConsole.MarkupLine(colored);
    }

    public static IReadOnlyList<string> Tail(string path, int lines)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var queue = new Queue<string>();
        while (reader.ReadLine() is { } line)
        {
            queue.Enqueue(line);
            if (queue.Count > lines)
            {
                queue.Dequeue();
            }
        }

        return queue.ToList();
    }
}
