using System.ComponentModel;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Engine;
using SpecSmelter.Core.Infrastructure;
using SpecSmelter.Core.Setup;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SpecSmelter.Cli.Commands;

/// <summary>
/// Prepares a repository for a factory: <c>factory.yaml</c> and the labels. It works in the person's own
/// clone, never touches the machine config, and can be run again at any time. <see cref="AddCommand"/>
/// then brings the repository into the factory, on this or on another machine.
/// </summary>
public sealed class InitCommand : AsyncCommand<InitCommand.Settings>
{
    public sealed class Settings : ConfigSettings
    {
        [CommandArgument(0, "[PATH]")]
        [Description("A folder inside your clone (default: here).")]
        public string? Target { get; init; }

        [CommandOption("--user <LOGIN>")]
        [Description("Who may start the factory. Default: the login of your token, if there is one.")]
        public string? User { get; init; }

        [CommandOption("--branch <NAME>")]
        [Description("The branch the factory works on. Default: the default branch of the repository.")]
        public string? Branch { get; init; }

        [CommandOption("-y|--yes")]
        [Description("Do not ask: create missing labels, and keep a factory.yaml that is already there.")]
        public bool Yes { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        var paths = settings.Paths();
        var git = new Git(ProcessRunner.Instance);
        var files = new GitProjectFiles(git);
        Cli.Header("init");

        if (await RepositorySetup.FindRepositoryAsync(settings.Target ?? ".", git, cancellationToken) is not { } repository)
        {
            return 1;
        }

        if (repository.Path is not { } root)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} [bold]init[/] prepares a repository in your own clone, because you commit {ProjectFile.FileName} there.");
            AnsiConsole.MarkupLine($"  To bring a repository into the factory on this machine: [bold]specsmelter add {Markup.Escape(settings.Target!)}[/]");
            return 1;
        }

        // The machine config is only read: it can name other labels and another place for the login.
        var text = File.Exists(paths.ConfigFile) ? await File.ReadAllTextAsync(paths.ConfigFile, cancellationToken) : ConfigLoader.Template();
        var machine = ConfigLoader.Parse(text, paths.ConfigFile, paths.RepositoriesDirectory);
        var isAdded = machine.Projects.Any(p => RepositorySetup.IsSame(p, repository));
        var config = new FactoryConfig { Signals = machine.Signals, Credentials = machine.Credentials };
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var credentials = new CredentialProvider(config.Credentials, ProcessRunner.Instance, TimeProvider.System);
        var loginProblem = await RepositorySetup.LoginProblemAsync(repository.Remote, credentials, cancellationToken);

        // 1. The settings in the repository.
        AnsiConsole.MarkupLine("[bold]1. Project settings[/]");
        var found = await files.ReadAsync(root, "origin", settings.Branch, cancellationToken);
        var file = Path.Combine(root, ProjectFile.FileName);
        if (found?.Yaml is null || (!settings.Yes && File.Exists(file) && AskOverwrite()))
        {
            // Who may start the factory is optional and can be added later, so nobody is asked.
            var user = settings.User ?? (loginProblem is null ? await CurrentUserAsync(await ProjectAsync(readFile: false), cancellationToken) : null);
            var gates = GateDetector.Detect(root);
            var hasCi = GateDetector.HasCi(root);
            await File.WriteAllTextAsync(file,
                SetupFiles.FactoryYaml(gates, user, repository.Remote.TrackerKind == TrackerKinds.AzureDevOps, settings.Branch, hasCi), cancellationToken);
            AnsiConsole.MarkupLine($"  {Cli.Ok} Created {ProjectFile.FileName}");
            AnsiConsole.MarkupLine(hasCi
                ? $"  {Cli.Ok} CI found; it checks the pull requests of the agents, so [bold]gates[/] stays empty"
                : gates.Count == 0
                ? $"  {Cli.Warn} No CI and no build or test commands found. Add a CI workflow, or commands under [bold]gates[/]; until then only the review checks the agent."
                : $"  {Cli.Ok} Gates: {Markup.Escape(string.Join(", ", gates.Select(g => g.Run)))}");
        }
        else
        {
            AnsiConsole.MarkupLine($"  {Cli.Ok} Kept {Markup.Escape(found.Source ?? ProjectFile.FileName)}");
        }

        var project = await ProjectAsync(readFile: true);
        if (project.Options.SettingsError is not null)
        {
            AnsiConsole.MarkupLine($"  {Cli.Fail} {Markup.Escape(project.Options.SettingsError)}");
            AnsiConsole.MarkupLine($"    Repair {ProjectFile.FileName}, then run [bold]specsmelter init[/] again.");
            return 1;
        }

        // 2. The labels on the tracker.
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[bold]2. Labels[/]");
        await CreateLabelsAsync(project, settings.Yes, loginProblem, cancellationToken);

        // Only a note: the factory may run on another machine, and 'add' asks there.
        if (!RepositorySetup.HasT3Code(machine))
        {
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("[bold]3. T3 Code[/]");
            RepositorySetup.RecommendT3Code();
            AnsiConsole.MarkupLine("  Only the machine where the factory runs needs it.");
        }

        PrintNextSteps(project.Options.SettingsWarning is null ? null : file, project.Options, config, isAdded);
        return 0;

        // The project as a factory would see it, with this clone.
        async Task<ProjectContext> ProjectAsync(bool readFile)
        {
            var entry = SetupFiles.AddProject("projects: []\n", repository.Remote.CloneUrl, root, settings.Branch)!;
            var alone = await ConfigLoader.BuildAsync(entry, paths, readFile ? files : new NoFiles(), cancellationToken);
            return ProjectContext.Create(alone.Projects[0], config, http, credentials);
        }
    }

    /// <summary>For the time before there is a usable <c>factory.yaml</c>.</summary>
    private sealed class NoFiles : IProjectFiles
    {
        public Task<RepositorySettings?> ReadAsync(string localPath, string remote, string? baseBranch, CancellationToken cancellationToken) =>
            Task.FromResult<RepositorySettings?>(null);
    }

    private static async Task<string?> CurrentUserAsync(ProjectContext project, CancellationToken cancellationToken)
    {
        try
        {
            return await project.GitHost.CurrentUserAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is CredentialException or Core.Trackers.TrackerException or HttpRequestException)
        {
            return null;
        }
    }

    /// <summary>Without a person to ask, the file stays.</summary>
    private static bool AskOverwrite()
    {
        if (!RepositorySetup.CanAsk)
        {
            return false;
        }

        AnsiConsole.MarkupLine($"  {Cli.Warn} {ProjectFile.FileName} already exists");
        return AnsiConsole.Confirm("Overwrite it? Your changes in it are lost.", defaultValue: false);
    }

    private static async Task CreateLabelsAsync(ProjectContext project, bool yes, string? loginProblem, CancellationToken cancellationToken)
    {
        if (loginProblem is not null && project.Tracker.Kind == TrackerKinds.GitHub)
        {
            AnsiConsole.MarkupLine($"  {Cli.Warn} Not created, because you are not logged in to GitHub");
            AnsiConsole.MarkupLine("    The factory creates them later. Or log in with [bold]gh auth login[/]");
            AnsiConsole.MarkupLine("    and run [bold]specsmelter init[/] again.");
            return;
        }

        try
        {
            var missing = await project.Tracker.MissingSignalsAsync(create: false, cancellationToken);
            if (missing.Count == 0)
            {
                AnsiConsole.MarkupLine($"  {Cli.Ok} {(project.Tracker.Kind == TrackerKinds.GitHub ? "All labels exist" : "Azure Boards needs no preparation; tags appear when they are used")}");
                return;
            }

            if (!yes)
            {
                AnsiConsole.MarkupLine($"  Missing on {Markup.Escape(project.Options.Tracker.GitHub.Owner)}/{Markup.Escape(project.Options.Tracker.GitHub.Repo)}: {Markup.Escape(string.Join(", ", missing))}");
                if (!RepositorySetup.CanAsk || !AnsiConsole.Confirm($"Create these {missing.Count} labels?"))
                {
                    AnsiConsole.MarkupLine($"  {Cli.Skip} Not created. The factory creates them later.");
                    return;
                }
            }

            await project.Tracker.MissingSignalsAsync(create: true, cancellationToken);
            AnsiConsole.MarkupLine($"  {Cli.Ok} Created {missing.Count} labels");
        }
        catch (Exception ex) when (ex is CredentialException or Core.Trackers.TrackerException or HttpRequestException)
        {
            AnsiConsole.MarkupLine($"  {Cli.Warn} Not created: {Markup.Escape(ex.Message)}");
            AnsiConsole.MarkupLine("    The factory tries it again later.");
        }
    }

    private static void PrintNextSteps(string? fileToPush, ProjectOptions project, FactoryConfig config, bool isAdded)
    {
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[bold]Next[/]");
        var step = 1;
        if (fileToPush is not null)
        {
            AnsiConsole.MarkupLine($"  {step++}. Read {Markup.Escape(fileToPush)}");
            AnsiConsole.MarkupLine($"  {step++}. Commit it and push it to {Markup.Escape(project.Repository.BaseBranch)}");
        }

        if (!isAdded)
        {
            AnsiConsole.MarkupLine($"  {step++}. If your factory does not have this repository yet, add it where the factory runs:");
            AnsiConsole.MarkupLine($"     [bold]specsmelter add {Markup.Escape(RemoteUrl.WithoutLogin(project.Repository.Url ?? ""))}[/]");
        }

        var approval = project.RequireSpecApproval ? $" and [bold]{Markup.Escape(config.Signals.SpecApproved)}[/]" : "";
        AnsiConsole.MarkupLine($"  {step}. Start work: set [bold]{Markup.Escape(config.Signals.Ready)}[/]{approval} on a spec");
    }
}
