using SpecSmelter.Cli.Commands;
using SpecSmelter.Cli.Daemon;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SpecSmelter.Cli;

public static class Program
{
    public static readonly DateTimeOffset StartedAt = DateTimeOffset.UtcNow;

    public static async Task<int> Main(string[] args)
    {
        var app = new CommandApp();
        app.Configure(config =>
        {
            config.SetApplicationName("specsmelter");
            config.SetApplicationVersion(AppVersion.Short);
            config.UseStrictParsing();
            config.SetExceptionHandler((ex, _) =>
            {
                AnsiConsole.MarkupLine($"[red]✘[/] {Markup.Escape(ex.Message)}");
                return ex is CommandAppException ? 2 : 1;
            });

            config.AddCommand<InitCommand>("init")
                .WithDescription("Prepare a repository for a factory: factory.yaml and labels. Run it in your clone.")
                .WithExample("init");
            config.AddCommand<AddCommand>("add")
                .WithDescription("Bring a repository into the factory on this machine.")
                .WithExample("add")
                .WithExample("add", "https://github.com/you/shop");
            config.AddCommand<RemoveCommand>("remove")
                .WithDescription("Take a repository out of the factory on this machine.")
                .WithExample("remove", "shop");
            config.AddCommand<DemoCommand>("demo")
                .WithDescription("Try the factory: create tiny, independent tickets and release them. Run it in your clone.")
                .WithExample("demo")
                .WithExample("demo", "--count", "6")
                .WithExample("demo", "--failing", "1");
            config.AddCommand<UpCommand>("up")
                .WithDescription("Start the factory in the background and serve the dashboard.")
                .WithExample("up")
                .WithExample("up", "--port", "8080")
                .WithExample("up", "--foreground");
            config.AddCommand<DownCommand>("down")
                .WithDescription("Stop the factory. Running agent threads keep their state and resume on the next up.");
            config.AddCommand<StatusCommand>("status")
                .WithDescription("Show the factory, its projects and open runs.");
            config.AddCommand<CheckCommand>("check")
                .WithDescription("Check that every tool, login and project the factory needs is in place.");
            config.AddCommand<OpenCommand>("open")
                .WithAlias("dashboard")
                .WithDescription("Open the dashboard in the browser.");
            config.AddCommand<RunsCommand>("runs")
                .WithDescription("List open runs (or recent ones with --all).");
            config.AddCommand<StatsCommand>("stats")
                .WithDescription("Show how well the factory works: merge rate, reviews, times, cost.");
            config.AddCommand<ShowCommand>("show")
                .WithDescription("Show one run with its event history.")
                .WithExample("show", "r261214-170233-a3f9");
            config.AddCommand<PollCommand>("poll")
                .WithDescription("Poll the trackers now instead of waiting for the next interval.");
            config.AddCommand<PauseCommand>("pause")
                .WithDescription("Stop taking new tickets. Runs in flight continue.");
            config.AddCommand<ResumeCommand>("resume")
                .WithDescription("Take new tickets again, or resume one project after the circuit breaker or after automatic merging switched itself off.");
            config.AddCommand<CancelCommand>("cancel")
                .WithDescription("Cancel a run and clear its factory labels.");
            config.AddCommand<LogsCommand>("logs")
                .WithDescription("Show the factory log.");
            config.AddBranch("config", branch =>
            {
                branch.SetDescription("Create, show and validate the config file.");
                branch.AddCommand<ConfigInitCommand>("init").WithDescription("Write the default config file.");
                branch.AddCommand<ConfigPathCommand>("path").WithDescription("Show where config, state and logs live.");
                branch.AddCommand<ConfigShowCommand>("show").WithDescription("Print the effective config with defaults filled in.");
                branch.AddCommand<ConfigEditCommand>("edit").WithDescription("Open the config in $EDITOR and validate it afterwards.");
                branch.AddCommand<ConfigValidateCommand>("validate").WithDescription("Validate the config file.");
            });
            config.AddCommand<VersionCommand>("version")
                .WithDescription("Show version, runtime and folders.");
            config.AddCommand<ServeCommand>("serve")
                .WithDescription("Run the factory in this process (used by up).")
                .IsHidden();
        });

        return await app.RunAsync(args);
    }
}
