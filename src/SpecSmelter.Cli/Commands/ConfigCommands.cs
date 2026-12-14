using System.ComponentModel;
using System.Diagnostics;
using SpecSmelter.Core.Configuration;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SpecSmelter.Cli.Commands;

public sealed class ConfigInitCommand : Command<ConfigInitCommand.Settings>
{
    public sealed class Settings : ConfigSettings
    {
        [CommandOption("--force")]
        [Description("Overwrite an existing config file (a backup is kept next to it).")]
        public bool Force { get; init; }
    }

    public override int Execute(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        var paths = settings.Paths();
        if (File.Exists(paths.ConfigFile))
        {
            if (!settings.Force)
            {
                AnsiConsole.MarkupLine($"{Cli.Warn} A config already exists at [bold]{Markup.Escape(paths.ConfigFile)}[/]. Use [bold]--force[/] to replace it.");
                return 1;
            }

            var backup = $"{paths.ConfigFile}.{DateTime.Now:yyyyMMdd-HHmmss}.bak";
            File.Copy(paths.ConfigFile, backup);
            AnsiConsole.MarkupLine($"{Cli.Skip} Saved the old config as {Markup.Escape(backup)}");
            File.Delete(paths.ConfigFile);
        }

        ConfigLoader.EnsureExists(paths);
        AnsiConsole.MarkupLine($"{Cli.Ok} Wrote [bold]{Markup.Escape(paths.ConfigFile)}[/]");
        AnsiConsole.MarkupLine("   Add your projects, then run [bold]specsmelter check[/].");
        return 0;
    }
}

public sealed class ConfigPathCommand : Command<ConfigSettings>
{
    public override int Execute(CommandContext context, ConfigSettings settings, CancellationToken cancellationToken)
    {
        var paths = settings.Paths();
        if (Console.IsOutputRedirected)
        {
            Console.WriteLine(paths.ConfigFile);
            return 0;
        }

        var grid = new Grid().AddColumn(new GridColumn().NoWrap().PadRight(2)).AddColumn();
        grid.AddRow("[grey]Config file[/]", Markup.Escape(paths.ConfigFile) + (File.Exists(paths.ConfigFile) ? "" : " [yellow](missing)[/]"));
        grid.AddRow("[grey]Config folder[/]", Markup.Escape(paths.ConfigDirectory));
        grid.AddRow("[grey]State folder[/]", Markup.Escape(paths.StateDirectory));
        grid.AddRow("[grey]Database[/]", Markup.Escape(paths.DatabaseFile));
        grid.AddRow("[grey]Run logs[/]", Markup.Escape(paths.RunsDirectory));
        grid.AddRow("[grey]Worktrees[/]", Markup.Escape(paths.WorktreeDirectory));
        grid.AddRow("[grey]Daemon log[/]", Markup.Escape(paths.LogFile));
        AnsiConsole.Write(grid);
        return 0;
    }
}

public sealed class ConfigShowCommand : Command<ConfigSettings>
{
    public override int Execute(CommandContext context, ConfigSettings settings, CancellationToken cancellationToken)
    {
        var paths = settings.Paths();
        if (!File.Exists(paths.ConfigFile))
        {
            AnsiConsole.MarkupLine($"{Cli.Warn} No config at {Markup.Escape(paths.ConfigFile)}. Create one with [bold]specsmelter config init[/].");
            return 1;
        }

        try
        {
            var config = ConfigLoader.Load(paths.ConfigFile);
            Console.Write(ConfigLoader.Serialize(config));
            return 0;
        }
        catch (ConfigException ex)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} {Markup.Escape(ex.Message)}");
            return 1;
        }
    }
}

public sealed class ConfigValidateCommand : Command<ConfigSettings>
{
    public override int Execute(CommandContext context, ConfigSettings settings, CancellationToken cancellationToken)
    {
        var paths = settings.Paths();
        if (!File.Exists(paths.ConfigFile))
        {
            AnsiConsole.MarkupLine($"{Cli.Warn} No config at {Markup.Escape(paths.ConfigFile)}.");
            return 1;
        }

        var config = Cli.LoadConfig(paths);
        if (config is null)
        {
            return 1;
        }

        AnsiConsole.MarkupLine($"{Cli.Ok} [green]Valid.[/] {config.Projects.Count} project(s), runner [bold]{Markup.Escape(config.Runner.Kind)}[/].");
        return 0;
    }
}

public sealed class ConfigEditCommand : Command<ConfigSettings>
{
    public override int Execute(CommandContext context, ConfigSettings settings, CancellationToken cancellationToken)
    {
        var paths = settings.Paths();
        ConfigLoader.EnsureExists(paths);
        var editor = Environment.GetEnvironmentVariable("VISUAL") ?? Environment.GetEnvironmentVariable("EDITOR")
            ?? (OperatingSystem.IsWindows() ? "notepad" : "nano");
        try
        {
            using var process = Process.Start(new ProcessStartInfo(editor) { ArgumentList = { paths.ConfigFile }, UseShellExecute = false });
            process?.WaitForExit();
        }
        catch (Win32Exception)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} Could not start the editor [bold]{Markup.Escape(editor)}[/]. Set $EDITOR or open {Markup.Escape(paths.ConfigFile)} yourself.");
            return 1;
        }

        var config = Cli.LoadConfig(paths);
        if (config is null)
        {
            return 1;
        }

        AnsiConsole.MarkupLine($"{Cli.Ok} Config is valid. A running factory picks up changes after [bold]specsmelter down[/] and [bold]up[/].");
        return 0;
    }
}
