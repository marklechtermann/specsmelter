using System.ComponentModel;
using SpecSmelter.Cli.Daemon;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Engine;
using SpecSmelter.Core.Infrastructure;
using SpecSmelter.Core.Setup;
using SpecSmelter.Core.Storage;
using SpecSmelter.Core.Trackers;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SpecSmelter.Cli.Commands;

/// <summary>
/// Brings a repository into the factory of this machine: checks the access, clones it, and enters it in
/// the machine config. A running factory takes it over at its next poll. It writes nothing into the repository.
/// </summary>
public sealed class AddCommand : AsyncCommand<AddCommand.Settings>
{
    public sealed class Settings : ConfigSettings
    {
        [CommandArgument(0, "[PATH_OR_URL]")]
        [Description("The address of the repository, or a folder inside your clone (default: here).")]
        public string? Target { get; init; }

        [CommandOption("--branch <NAME>")]
        [Description("The branch the factory works on. Default: the default branch of the repository.")]
        public string? Branch { get; init; }

        [CommandOption("--headless")]
        [Description("For the first machine config: run the agent CLIs directly, without T3 Code. You cannot watch or steer them then.")]
        public bool Headless { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        var paths = settings.Paths();
        var git = new Git(ProcessRunner.Instance);
        var files = new GitProjectFiles(git);
        Cli.Header("add");

        if (await RepositorySetup.FindRepositoryAsync(settings.Target ?? ".", git, cancellationToken) is not { } repository)
        {
            return 1;
        }

        var isNew = !File.Exists(paths.ConfigFile);
        var text = isNew ? await RepositorySetup.NewMachineConfigAsync(settings.Headless, cancellationToken) : await File.ReadAllTextAsync(paths.ConfigFile, cancellationToken);
        var config = await ConfigLoader.BuildAsync(text, paths, files, cancellationToken);
        if (settings.Headless && config.Runner.Kind != RunnerKinds.Headless)
        {
            AnsiConsole.MarkupLine($"{Cli.Warn} [bold]--headless[/] has no effect, because there is a machine config already. Set [bold]runner.kind: headless[/] in {Markup.Escape(paths.ConfigFile)}");
        }

        if (config.Projects.FirstOrDefault(p => RepositorySetup.IsSame(p, repository)) is { } known)
        {
            AnsiConsole.MarkupLine($"{Cli.Ok} [bold]{Markup.Escape(known.Name)}[/] is already in the factory. Its clone is in {Markup.Escape(known.Repository.LocalPath)}");
            return 0;
        }

        var localPath = repository.Path is null ? null : SetupFiles.Portable(repository.Path);
        if (SetupFiles.AddProject(text, repository.Remote.CloneUrl, localPath, settings.Branch) is not { } extended)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} The list of projects in {Markup.Escape(paths.ConfigFile)} is written in one line, so SpecSmelter does not change it. Add this entry yourself:");
            Console.Write(SetupFiles.Entry(repository.Remote.CloneUrl, localPath, 2, settings.Branch));
            return 1;
        }

        config = await ConfigLoader.BuildAsync(extended, paths, files, cancellationToken);
        if (!RepositorySetup.ReportProblems(config))
        {
            return 1;
        }

        // 1. The access. The factory cannot work without it, so nothing is changed before it is there.
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var credentials = new CredentialProvider(config.Credentials, ProcessRunner.Instance, TimeProvider.System);
        try
        {
            if (await RepositorySetup.LoginProblemAsync(repository.Remote, credentials, cancellationToken) is { } problem)
            {
                throw new CredentialException(problem);
            }

            await ProjectContext.Create(config.Projects[0], config, http, credentials).Tracker.MissingSignalsAsync(create: false, cancellationToken);
        }
        catch (Exception ex) when (ex is CredentialException or TrackerException or HttpRequestException)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} The factory cannot reach the repository. {Markup.Escape(ex.Message)}");
            AnsiConsole.MarkupLine("  Nothing was changed.");
            return 1;
        }

        // Azure Boards has no labels to ask for, so there only the login is known; the clone shows the rest.
        AnsiConsole.MarkupLine(repository.Remote.TrackerKind == TrackerKinds.GitHub
            ? $"{Cli.Ok} The factory has access to {Markup.Escape(repository.Remote.CloneUrl)}"
            : $"{Cli.Ok} The factory is logged in to Azure DevOps");

        // 2. The clone.
        var clone = config.Projects[0].Repository.LocalPath;
        if (!Directory.Exists(clone))
        {
            await AnsiConsole.Status().Spinner(Spinner.Known.Dots).SpinnerStyle(new Style(Cli.Accent))
                .StartAsync("Cloning ...", _ => MissingClones.CloneAsync(config.Projects[0], git, credentials, cancellationToken));
            AnsiConsole.MarkupLine($"{Cli.Ok} Cloned to {Markup.Escape(clone)}");
        }

        config = await ConfigLoader.BuildAsync(extended, paths, files, cancellationToken);
        if (!RepositorySetup.ReportProblems(config))
        {
            return 1;
        }

        // 3. The entry.
        var project = config.Projects[0];
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(paths.ConfigFile))!);
        await File.WriteAllTextAsync(paths.ConfigFile, extended, cancellationToken);
        AnsiConsole.MarkupLine($"{Cli.Ok} Added [bold]{Markup.Escape(project.Name)}[/] to {Markup.Escape(paths.ConfigFile)}");
        if (isNew)
        {
            AnsiConsole.MarkupLine($"  {config.Agents.Implement.Harness} implements, {config.Agents.Review.Harness} reviews, runner {config.Runner.Kind}");
        }

        if ((project.SettingsError ?? project.SettingsWarning) is { } note)
        {
            AnsiConsole.MarkupLine($"{Cli.Warn} {Markup.Escape(note)}");
        }

        if (!await ProjectList.WakeFactoryAsync(paths, cancellationToken))
        {
            AnsiConsole.MarkupLine("  Check tools and logins with [bold]specsmelter check[/], then start the factory with [bold]specsmelter up[/].");
        }

        return 0;
    }
}

/// <summary>Takes a repository out of the factory of this machine. The clone, the repository and its labels stay.</summary>
public sealed class RemoveCommand : AsyncCommand<RemoveCommand.Settings>
{
    public sealed class Settings : ConfigSettings
    {
        [CommandArgument(0, "<NAME>")]
        [Description("The name of the project, as 'specsmelter status' shows it.")]
        public string Name { get; init; } = "";
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        var paths = settings.Paths();
        if (!File.Exists(paths.ConfigFile))
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} There is no config at {Markup.Escape(paths.ConfigFile)}, so the factory has no projects.");
            return 1;
        }

        var text = await File.ReadAllTextAsync(paths.ConfigFile, cancellationToken);
        var config = await ConfigLoader.BuildAsync(text, paths, new GitProjectFiles(new Git(ProcessRunner.Instance)), cancellationToken);
        if (config.Projects.FirstOrDefault(p => string.Equals(p.Name, settings.Name, StringComparison.OrdinalIgnoreCase)) is not { } project)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} There is no project {Markup.Escape(settings.Name)}. "
                + (config.Projects.Count == 0 ? "The factory has none." : $"The factory has: {Markup.Escape(string.Join(", ", config.Projects.Select(p => p.Name)))}"));
            return 1;
        }

        var open = File.Exists(paths.DatabaseFile)
            ? new RunStore(paths.DatabaseFile).OpenRuns().Where(r => string.Equals(r.Project, project.Name, StringComparison.OrdinalIgnoreCase)).ToList()
            : [];
        if (open.Count > 0)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} {Markup.Escape(project.Name)} still has {open.Count} open run(s). Nothing was changed.");
            foreach (var run in open)
            {
                AnsiConsole.MarkupLine($"  {Markup.Escape(run.RunId)}  {Markup.Escape(run.WorkItemId)} {Markup.Escape(run.WorkItemTitle)}");
            }

            AnsiConsole.MarkupLine("  Wait until they are done, or stop them with [bold]specsmelter cancel <run>[/].");
            return 1;
        }

        if (SetupFiles.RemoveProject(text, project.Position) is not { } shortened)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} The entry cannot be taken out safely. Remove it yourself in {Markup.Escape(paths.ConfigFile)}");
            return 1;
        }

        await File.WriteAllTextAsync(paths.ConfigFile, shortened, cancellationToken);
        AnsiConsole.MarkupLine($"{Cli.Ok} Removed [bold]{Markup.Escape(project.Name)}[/] from {Markup.Escape(paths.ConfigFile)}");
        AnsiConsole.MarkupLine($"  The clone stays in {Markup.Escape(project.Repository.LocalPath)}");
        await ProjectList.WakeFactoryAsync(paths, cancellationToken);
        return 0;
    }
}

internal static class ProjectList
{
    /// <summary>Lets a running factory poll now, which also reads the list of projects. Without this it happens at the next poll.</summary>
    public static async Task<bool> WakeFactoryAsync(AppPaths paths, CancellationToken cancellationToken)
    {
        using var running = await DaemonClient.ConnectAsync(paths, cancellationToken);
        if (running is null)
        {
            return false;
        }

        using var response = await running.PostAsync("api/poll", cancellationToken);
        AnsiConsole.MarkupLine($"{Cli.Ok} The running factory takes the change over {(response.IsSuccessStatusCode ? "now" : "at its next poll")}; no restart is needed.");
        return true;
    }
}
