using System.ComponentModel;
using SpecSmelter.Cli.Daemon;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Infrastructure;
using SpecSmelter.Core.Setup;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SpecSmelter.Cli.Commands;

public class ConfigSettings : CommandSettings
{
    [CommandOption("-c|--config <PATH>")]
    [Description("Config file to use instead of the one in your user config folder.")]
    public string? Config { get; init; }

    public AppPaths Paths() => AppPaths.Resolve(Config);
}

public class JsonSettings : ConfigSettings
{
    [CommandOption("--json")]
    [Description("Print machine-readable JSON.")]
    public bool Json { get; init; }
}

internal static class Cli
{
    public static readonly Color Accent = new(255, 122, 26);

    public static string Ok => "[green]✔[/]";

    public static string Fail => "[red]✘[/]";

    public static string Warn => "[yellow]![/]";

    public static string Skip => "[grey]–[/]";

    /// <summary>Loads and validates the config; prints the problems and returns null when it is invalid.</summary>
    public static async Task<FactoryConfig?> LoadConfigAsync(AppPaths paths, CancellationToken cancellationToken, bool quiet = false)
    {
        FactoryConfig config;
        try
        {
            config = await ConfigLoader.LoadAsync(paths, new GitProjectFiles(new Git(ProcessRunner.Instance)), cancellationToken);
        }
        catch (ConfigException ex)
        {
            AnsiConsole.MarkupLine($"{Fail} [red]The config file is invalid:[/] {Markup.Escape(ex.Message)}");
            return null;
        }

        var problems = ConfigLoader.Validate(config);
        if (problems.Count > 0)
        {
            if (!quiet)
            {
                AnsiConsole.MarkupLine($"{Fail} [red]The config has {problems.Count} problem(s):[/] [grey]{Markup.Escape(paths.ConfigFile)}[/]");
                foreach (var problem in problems)
                {
                    AnsiConsole.MarkupLine($"   [red]•[/] {Markup.Escape(problem)}");
                }
            }

            return null;
        }

        foreach (var project in quiet ? [] : config.Projects.Where(p => p.SettingsError is not null))
        {
            AnsiConsole.MarkupLine($"{Fail} Project [bold]{Markup.Escape(project.Name)}[/] waits until its settings are repaired; the others go on. {Markup.Escape(project.SettingsError!)}");
        }

        return config;
    }

    /// <summary>
    /// Clones the repositories that the config names by URL and this machine does not have yet, then
    /// reads the config again, because the clones bring their <c>factory.yaml</c>.
    /// </summary>
    public static async Task<FactoryConfig?> LoadWithClonesAsync(AppPaths paths, CancellationToken cancellationToken, bool quiet = false)
    {
        var config = await LoadConfigAsync(paths, cancellationToken, quiet);
        if (config is null || MissingClones.Of(config) is not { Count: > 0 } missing)
        {
            return config;
        }

        var git = new Git(ProcessRunner.Instance);
        var credentials = new CredentialProvider(config.Credentials, ProcessRunner.Instance, TimeProvider.System);
        foreach (var project in missing)
        {
            AnsiConsole.MarkupLine($"{Skip} Cloning {Markup.Escape(project.Repository.Url!)} to {Markup.Escape(project.Repository.LocalPath)} ...");
            await MissingClones.CloneAsync(project, git, credentials, cancellationToken);
        }

        return await LoadConfigAsync(paths, cancellationToken, quiet);
    }

    public static async Task<DaemonClient?> RequireDaemonAsync(AppPaths paths, CancellationToken cancellationToken)
    {
        var client = await DaemonClient.ConnectAsync(paths, cancellationToken);
        if (client is null)
        {
            AnsiConsole.MarkupLine($"{Warn} SpecSmelter is not running. Start it with [bold]specsmelter up[/].");
        }

        return client;
    }

    public static string Ago(DateTimeOffset? at)
    {
        if (at is null)
        {
            return "never";
        }

        var span = DateTimeOffset.UtcNow - at.Value;
        if (span < TimeSpan.Zero)
        {
            return "in " + Duration(-span);
        }

        return Duration(span) + " ago";
    }

    public static string Duration(TimeSpan span) => span.TotalSeconds switch
    {
        < 60 => $"{(int)span.TotalSeconds}s",
        < 3600 => $"{(int)span.TotalMinutes}m {span.Seconds}s",
        < 86400 => $"{(int)span.TotalHours}h {span.Minutes}m",
        _ => $"{(int)span.TotalDays}d {span.Hours}h",
    };

    public static string StateMarkup(string state) => state.ToLowerInvariant() switch
    {
        "ready" => "[blue]ready[/]",
        "claimed" => "[aqua]claimed[/]",
        "running" => "[orange1]running[/]",
        "review" => "[violet]review[/]",
        "published" => "[springgreen3]published[/]",
        "done" => "[green]done[/]",
        "needsinfo" => "[yellow]needs-info[/]",
        "needshuman" => "[red]needs-human[/]",
        "cancelled" => "[grey]cancelled[/]",
        _ => Markup.Escape(state),
    };

    public static void Header(string subtitle)
    {
        AnsiConsole.Write(new Rule($"[bold rgb(255,122,26)]SpecSmelter[/] [grey]{Markup.Escape(subtitle)}[/]").LeftJustified().RuleStyle("grey"));
    }
}
