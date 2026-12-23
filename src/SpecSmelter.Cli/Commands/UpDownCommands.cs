using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SpecSmelter.Cli.Daemon;
using SpecSmelter.Core.Configuration;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SpecSmelter.Cli.Commands;

public sealed class UpCommand : AsyncCommand<UpCommand.Settings>
{
    public sealed class Settings : ConfigSettings
    {
        [CommandOption("-f|--foreground")]
        [Description("Run in this terminal instead of the background. Ctrl+C stops it.")]
        public bool Foreground { get; init; }

        [CommandOption("-p|--port <PORT>")]
        [Description("Port for the dashboard and API (overrides server.port).")]
        public int? Port { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        var paths = settings.Paths();
        paths.EnsureDirectories();
        if (settings.Config is null && ConfigLoader.EnsureExists(paths))
        {
            AnsiConsole.MarkupLine($"{Cli.Ok} Created a default config: [link]{Markup.Escape(paths.ConfigFile)}[/]");
        }

        var config = await Cli.LoadWithClonesAsync(paths, cancellationToken);
        if (config is null)
        {
            return 1;
        }

        if (settings.Port is { } port)
        {
            config.Server.Port = port;
        }

        using (var running = await DaemonClient.ConnectAsync(paths, cancellationToken))
        {
            if (running is not null)
            {
                AnsiConsole.MarkupLine($"{Cli.Ok} SpecSmelter is already running at [link]{running.Info.BrowserUrl}[/] (pid {running.Info.Pid}).");
                return 0;
            }
        }

        if (settings.Foreground)
        {
            Cli.Header("foreground");
            AnsiConsole.MarkupLine($"Dashboard: [link]http://{config.Server.Bind}:{config.Server.Port}/[/]  [grey](Ctrl+C stops)[/]");
            return await DaemonHost.RunAsync(paths, config, detached: false, cancellationToken);
        }

        if (!PortFree(config.Server.Bind, config.Server.Port, out var portError))
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} Port {config.Server.Port} on {Markup.Escape(config.Server.Bind)} is not free: {Markup.Escape(portError)}");
            AnsiConsole.MarkupLine("   Choose another one with [bold]--port[/] or [bold]server.port[/] in the config.");
            return 1;
        }

        DaemonClient? client = null;
        await AnsiConsole.Status()
            .Spinner(Spinner.Known.Dots)
            .SpinnerStyle(new Style(Cli.Accent))
            .StartAsync("Heating up the smelter...", async _ =>
            {
                DaemonLauncher.StartDetached(paths, settings.Port);
                var deadline = Stopwatch.StartNew();
                while (deadline.Elapsed < TimeSpan.FromSeconds(30) && !cancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(300, cancellationToken);
                    client = await DaemonClient.ConnectAsync(paths, cancellationToken);
                    if (client is not null)
                    {
                        break;
                    }
                }
            });

        if (client is null)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} SpecSmelter did not come up within 30 seconds. Last lines of the log:");
            foreach (var line in LogsCommand.Tail(paths.LogFile, 15))
            {
                AnsiConsole.MarkupLine($"   [grey]{Markup.Escape(line)}[/]");
            }

            return 1;
        }

        using (client)
        {
            var grid = new Grid().AddColumn(new GridColumn().NoWrap().PadRight(2)).AddColumn();
            grid.AddRow("[grey]Dashboard[/]", $"[bold link]{client.Info.BrowserUrl}[/]");
            grid.AddRow("[grey]Process[/]", $"pid {client.Info.Pid}, version {Markup.Escape(client.Info.Version)}");
            grid.AddRow("[grey]Runner[/]", config.Runner.Kind == RunnerKinds.T3 ? "T3 Code threads" : "headless agent CLI");
            grid.AddRow("[grey]Projects[/]", config.Projects.Count == 0 ? "[yellow]none yet: run[/] [bold]specsmelter init[/] [yellow]in your repository[/]" : string.Join(", ", config.Projects.Select(p => Markup.Escape(p.Name))));
            grid.AddRow("[grey]Config[/]", Markup.Escape(paths.ConfigFile));
            grid.AddRow("[grey]Logs[/]", Markup.Escape(paths.LogFile));
            AnsiConsole.Write(new Panel(grid)
                .Header($"[bold rgb(255,122,26)] SpecSmelter is up [/]")
                .Border(BoxBorder.Rounded)
                .BorderStyle(new Style(Cli.Accent)));
            AnsiConsole.MarkupLine("[grey]Stop it with[/] [bold]specsmelter down[/][grey], watch it with[/] [bold]specsmelter status[/][grey].[/]");
        }

        return 0;
    }

    private static bool PortFree(string bind, int port, out string error)
    {
        error = "";
        try
        {
            var address = bind is "localhost" ? IPAddress.Loopback : IPAddress.TryParse(bind, out var ip) ? ip : IPAddress.Any;
            using var listener = new TcpListener(address, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException ex)
        {
            error = ex.Message;
            return false;
        }
    }
}

public sealed class DownCommand : AsyncCommand<DownCommand.Settings>
{
    public sealed class Settings : ConfigSettings
    {
        [CommandOption("--force")]
        [Description("Kill the process if it does not stop within the timeout.")]
        public bool Force { get; init; }

        [CommandOption("--timeout <SECONDS>")]
        [Description("How long to wait for a graceful stop.")]
        [DefaultValue(20)]
        public int Timeout { get; init; } = 20;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        var paths = settings.Paths();
        var info = DaemonInfo.Read(paths);
        if (info is null || !info.ProcessAlive())
        {
            DaemonInfo.Delete(paths);
            AnsiConsole.MarkupLine($"{Cli.Skip} SpecSmelter is not running.");
            return 0;
        }

        var stopped = false;
        await AnsiConsole.Status()
            .Spinner(Spinner.Known.Dots)
            .SpinnerStyle(new Style(Cli.Accent))
            .StartAsync("Cooling down...", async _ =>
            {
                using var client = new DaemonClient(info);
                try
                {
                    using var response = await client.PostAsync("api/shutdown", cancellationToken, TimeSpan.FromSeconds(5));
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    // Fall through to waiting and, if asked, killing.
                }

                var watch = Stopwatch.StartNew();
                while (watch.Elapsed < TimeSpan.FromSeconds(settings.Timeout))
                {
                    if (!info.ProcessAlive())
                    {
                        stopped = true;
                        break;
                    }

                    await Task.Delay(250, cancellationToken);
                }
            });

        if (!stopped)
        {
            if (!settings.Force)
            {
                AnsiConsole.MarkupLine($"{Cli.Warn} SpecSmelter (pid {info.Pid}) did not stop within {settings.Timeout}s. Use [bold]--force[/] to kill it.");
                return 1;
            }

            try
            {
                using var process = Process.GetProcessById(info.Pid);
                process.Kill(entireProcessTree: false);
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (ArgumentException)
            {
            }
        }

        DaemonInfo.Delete(paths);
        AnsiConsole.MarkupLine($"{Cli.Ok} SpecSmelter stopped. Open runs continue from their run records on the next [bold]specsmelter up[/].");
        return 0;
    }
}

public sealed class ServeCommand : AsyncCommand<ServeCommand.Settings>
{
    public sealed class Settings : ConfigSettings
    {
        [CommandOption("--detached")]
        [Description("Started by 'up': log only to the log file.")]
        public bool Detached { get; init; }

        [CommandOption("-p|--port <PORT>")]
        public int? Port { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        var paths = settings.Paths();
        var config = await Cli.LoadWithClonesAsync(paths, cancellationToken, quiet: settings.Detached);
        if (config is null)
        {
            if (settings.Detached)
            {
                paths.EnsureDirectories();
                await File.AppendAllTextAsync(paths.LogFile, $"{DateTimeOffset.Now:O} ERR serve: the config is invalid; run 'specsmelter config validate'.\n", cancellationToken);
            }

            return 1;
        }

        if (settings.Port is { } port)
        {
            config.Server.Port = port;
        }

        return await DaemonHost.RunAsync(paths, config, settings.Detached, cancellationToken);
    }
}
