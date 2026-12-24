using System.ComponentModel;
using SpecSmelter.Cli.Daemon;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Engine;
using SpecSmelter.Core.Infrastructure;
using SpecSmelter.Core.Setup;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SpecSmelter.Cli.Commands;

/// <summary>
/// Brings a repository into the factory. The same command works on a laptop, inside a clone, and on
/// a server, with a URL. It can be run again at any time and keeps what is there.
/// </summary>
public sealed class InitCommand : AsyncCommand<InitCommand.Settings>
{
    public sealed class Settings : ConfigSettings
    {
        [CommandArgument(0, "[PATH_OR_URL]")]
        [Description("A folder inside your clone (default: here), or the address of the repository to clone.")]
        public string? Target { get; init; }

        [CommandOption("--user <LOGIN>")]
        [Description("Who may start the factory. Default: the login of your token.")]
        public string? User { get; init; }

        [CommandOption("--branch <NAME>")]
        [Description("The branch the factory works on. Default: the default branch of the repository.")]
        public string? Branch { get; init; }

        [CommandOption("-y|--yes")]
        [Description("Create missing labels without asking.")]
        public bool Yes { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        var paths = settings.Paths();
        var git = new Git(ProcessRunner.Instance);
        var files = new GitProjectFiles(git);
        Cli.Header("init");

        if (await FindRepositoryAsync(settings.Target ?? ".", git, cancellationToken) is not { } repository)
        {
            return 1;
        }

        // 1. The machine config, first only in memory.
        var isNew = !File.Exists(paths.ConfigFile);
        var text = isNew ? await NewMachineConfigAsync(cancellationToken) : await File.ReadAllTextAsync(paths.ConfigFile, cancellationToken);
        var config = await ConfigLoader.BuildAsync(text, paths, files, cancellationToken);
        var project = config.Projects.FirstOrDefault(p => IsSame(p, repository));
        var added = project is null;
        if (project is null)
        {
            var localPath = repository.Path is null ? null : SetupFiles.Portable(repository.Path);
            if (SetupFiles.AddProject(text, repository.Remote.CloneUrl, localPath, settings.Branch) is not { } extended)
            {
                AnsiConsole.MarkupLine($"{Cli.Fail} The list of projects in {Markup.Escape(paths.ConfigFile)} is written in one line, so SpecSmelter does not change it. Add this entry yourself:");
                Console.Write(SetupFiles.Entry(repository.Remote.CloneUrl, localPath, 2, settings.Branch));
                return 1;
            }

            text = extended;
            config = await ConfigLoader.BuildAsync(text, paths, files, cancellationToken);
            project = config.Projects[0];
        }
        else if (repository.Path is not null && project.Repository.LocalPath != repository.Path)
        {
            AnsiConsole.MarkupLine($"{Cli.Skip} The config already has this repository as [bold]{Markup.Escape(project.Name)}[/], with the clone in {Markup.Escape(project.Repository.LocalPath)}");
        }

        if (!ReportProblems(config))
        {
            return 1;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var credentials = new CredentialProvider(config.Credentials, ProcessRunner.Instance, TimeProvider.System);
        if (settings.User is null && await LoginProblemAsync(repository.Remote, credentials, cancellationToken) is { } problem)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} {Markup.Escape(problem)}");
            AnsiConsole.MarkupLine("   Then run [bold]specsmelter init[/] again. Nothing was changed. [grey](To go on without a login, name yourself with --user.)[/]");
            return 1;
        }

        if (!Directory.Exists(project.Repository.LocalPath))
        {
            await AnsiConsole.Status().Spinner(Spinner.Known.Dots).SpinnerStyle(new Style(Cli.Accent))
                .StartAsync($"Cloning {Markup.Escape(repository.Remote.CloneUrl)} ...", _ => MissingClones.CloneAsync(project, git, credentials, cancellationToken));
            AnsiConsole.MarkupLine($"{Cli.Ok} Cloned to [bold]{Markup.Escape(project.Repository.LocalPath)}[/]");
        }

        // 2. The settings in the repository.
        var root = project.Repository.LocalPath;
        var host = ProjectContext.Create(project, config, http, credentials).GitHost;
        var found = await files.ReadAsync(root, project.Repository.Remote, settings.Branch, cancellationToken);
        if (found?.Yaml is null)
        {
            var user = settings.User ?? await CurrentUserAsync(host, cancellationToken) ?? AskUser();
            var gates = GateDetector.Detect(root);
            await File.WriteAllTextAsync(Path.Combine(root, ProjectFile.FileName),
                SetupFiles.FactoryYaml(gates, user, repository.Remote.TrackerKind == TrackerKinds.AzureDevOps, settings.Branch), cancellationToken);
            AnsiConsole.MarkupLine($"{Cli.Ok} Wrote [bold]{ProjectFile.FileName}[/] into the repository [grey](there was none on {Markup.Escape(found?.DefaultBranch ?? "the default branch")}; if it is on another branch, name it with --branch)[/]");
            AnsiConsole.MarkupLine(gates.Count == 0
                ? $"   {Cli.Warn} No build or test commands found. Add them under [bold]gates[/]; without them only the review checks the agent."
                : $"   gates: {Markup.Escape(string.Join(", ", gates.Select(g => g.Run)))}");
            AnsiConsole.MarkupLine(user is null
                ? $"   {Cli.Warn} Your login is unknown. Add it under [bold]authorizedUsers[/]."
                : $"   authorized: {Markup.Escape(user)}");
        }
        else
        {
            AnsiConsole.MarkupLine($"{Cli.Ok} Found {Markup.Escape(found.Source ?? ProjectFile.FileName)}; it stays as it is");
        }

        // 3. Save, once everything before worked, also with the settings that a fresh clone brought.
        config = await ConfigLoader.BuildAsync(text, paths, files, cancellationToken);
        project = config.Projects.First(p => p.Repository.LocalPath == root);
        if (project.SettingsError is not null)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} {Markup.Escape(project.SettingsError)}");
            AnsiConsole.MarkupLine($"   Repair {ProjectFile.FileName}, then run [bold]specsmelter init[/] again.{(added ? " The machine config was not changed." : "")}");
            return 1;
        }

        if (!ReportProblems(config))
        {
            return 1;
        }

        if (isNew || added)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(paths.ConfigFile))!);
            await File.WriteAllTextAsync(paths.ConfigFile, text, cancellationToken);
        }

        AnsiConsole.MarkupLine(isNew
            ? $"{Cli.Ok} Wrote the machine config [bold]{Markup.Escape(paths.ConfigFile)}[/] [grey](runner {config.Runner.Kind}, {config.Agents.Implement.Harness} implements, {config.Agents.Review.Harness} reviews)[/]"
            : added ? $"{Cli.Ok} Added the project to [bold]{Markup.Escape(paths.ConfigFile)}[/]"
            : $"{Cli.Ok} The project is already in [bold]{Markup.Escape(paths.ConfigFile)}[/]");

        // 4. The labels on the tracker.
        await CreateLabelsAsync(ProjectContext.Create(project, config, http, credentials), settings.Yes, cancellationToken);

        using var running = await DaemonClient.ConnectAsync(paths, cancellationToken);
        PrintNextSteps(project, config, needsRestart: running is not null && added);
        return 0;
    }

    private sealed record Repository(string? Path, RemoteUrl Remote);

    private static async Task<Repository?> FindRepositoryAsync(string target, Git git, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(target))
        {
            if (RemoteUrl.Parse(ConfigLoader.ExpandUrl(target)) is { } given)
            {
                return new Repository(null, given);
            }

            AnsiConsole.MarkupLine($"{Cli.Fail} {Markup.Escape(target)} is neither a folder nor the address of a repository on GitHub or Azure DevOps.");
            return null;
        }

        if (await git.TopLevelAsync(Path.GetFullPath(target), cancellationToken) is not { } root)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} {Markup.Escape(Path.GetFullPath(target))} is not in a git repository. Run [bold]specsmelter init[/] inside your clone, or give the address of the repository.");
            return null;
        }

        var url = await git.RemoteUrlAsync(root, "origin", cancellationToken);
        if (RemoteUrl.Parse(url) is { } remote)
        {
            return new Repository(root, remote);
        }

        AnsiConsole.MarkupLine(url is null
            ? $"{Cli.Fail} {Markup.Escape(root)} has no remote 'origin'. The factory needs the repository on GitHub or Azure DevOps."
            : $"{Cli.Fail} The remote 'origin' ({Markup.Escape(RemoteUrl.WithoutLogin(url))}) is not on github.com or Azure DevOps. For GitHub Enterprise, write the project entry by hand (see README, Configuration).");
        return null;
    }

    private static bool IsSame(ProjectOptions project, Repository repository) =>
        project.Repository.LocalPath == repository.Path || repository.Remote.IsRepositoryOf(project);

    /// <summary>Uses what is installed: T3 Code if it is there, and two different agents if there are two.</summary>
    private static async Task<string> NewMachineConfigAsync(CancellationToken cancellationToken)
    {
        string[] known = ["claude", "codex", "opencode", "copilot"];
        var answers = await Task.WhenAll(known.Select(name => AnswersAsync(HarnessDefinition.BuiltIn(name)!.Command ?? name, cancellationToken)));
        var installed = known.Where((_, i) => answers[i]).ToList();
        if (installed.Count == 0)
        {
            AnsiConsole.MarkupLine($"{Cli.Warn} No agent CLI found (claude, codex, opencode, copilot). Install one before [bold]specsmelter up[/].");
        }

        var implement = installed.FirstOrDefault() ?? "claude";
        var review = installed.Skip(1).FirstOrDefault() ?? implement;
        return SetupFiles.MachineConfig(ProcessRunner.FindOnPath("t3") is null ? RunnerKinds.Headless : RunnerKinds.T3, implement, review);
    }

    /// <summary>A name on the PATH is not enough: some editors install a placeholder that only asks to install the tool.</summary>
    private static async Task<bool> AnswersAsync(string command, CancellationToken cancellationToken) =>
        ProcessRunner.FindOnPath(command) is { } path
        && (await ProcessRunner.Instance.RunAsync(new ProcessSpec { FileName = path, Arguments = ["--version"], Timeout = TimeSpan.FromSeconds(20) }, cancellationToken)).Success;

    private static bool ReportProblems(FactoryConfig config)
    {
        var problems = ConfigLoader.Validate(config);
        foreach (var problem in problems)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} {Markup.Escape(problem)}");
        }

        return problems.Count == 0;
    }

    private static async Task<string?> CurrentUserAsync(Core.Trackers.IGitHost host, CancellationToken cancellationToken)
    {
        try
        {
            return await host.CurrentUserAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is CredentialException or Core.Trackers.TrackerException or HttpRequestException)
        {
            return null;
        }
    }

    private static async Task<string?> LoginProblemAsync(RemoteUrl remote, CredentialProvider credentials, CancellationToken cancellationToken)
    {
        try
        {
            _ = remote.TrackerKind == TrackerKinds.GitHub
                ? await credentials.GetGitHubTokenAsync(cancellationToken)
                : await credentials.GetAzureDevOpsTokenAsync(cancellationToken);
            return null;
        }
        catch (CredentialException ex)
        {
            return ex.Message;
        }
    }

    private static bool CanAsk => AnsiConsole.Profile.Capabilities.Interactive && !Console.IsInputRedirected;

    private static string? AskUser()
    {
        if (!CanAsk)
        {
            return null;
        }

        var answer = AnsiConsole.Prompt(new TextPrompt<string>("Your login on the tracker (who may start the factory)?").AllowEmpty()).Trim();
        return answer.Length == 0 ? null : answer;
    }

    private static async Task CreateLabelsAsync(ProjectContext project, bool yes, CancellationToken cancellationToken)
    {
        try
        {
            var missing = await project.Tracker.MissingSignalsAsync(create: false, cancellationToken);
            if (missing.Count == 0)
            {
                AnsiConsole.MarkupLine($"{Cli.Ok} {(project.Tracker.Kind == TrackerKinds.GitHub ? "All labels exist" : "Azure Boards needs no preparation; tags appear when they are used")}");
                return;
            }

            if (!yes && !(CanAsk && AnsiConsole.Confirm($"Create {missing.Count} labels on {Markup.Escape(project.Options.Tracker.GitHub.Owner)}/{Markup.Escape(project.Options.Tracker.GitHub.Repo)} ({Markup.Escape(string.Join(", ", missing))})?")))
            {
                AnsiConsole.MarkupLine($"{Cli.Skip} Labels not created. Run [bold]specsmelter init --yes[/] to create them.");
                return;
            }

            await project.Tracker.MissingSignalsAsync(create: true, cancellationToken);
            AnsiConsole.MarkupLine($"{Cli.Ok} Created {missing.Count} labels");
        }
        catch (Exception ex) when (ex is CredentialException or Core.Trackers.TrackerException or HttpRequestException)
        {
            AnsiConsole.MarkupLine($"{Cli.Warn} Could not look at the tracker: {Markup.Escape(ex.Message)}");
            AnsiConsole.MarkupLine("   Log in, then run [bold]specsmelter init[/] again to create the labels.");
        }
    }

    private static void PrintNextSteps(ProjectOptions project, FactoryConfig config, bool needsRestart)
    {
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[bold]Next[/]");
        var step = 1;
        if (project.SettingsWarning is not null)
        {
            AnsiConsole.MarkupLine($"  {step++}. Read [bold]{ProjectFile.FileName}[/] in {Markup.Escape(project.Repository.LocalPath)}, then commit and push it to [bold]{Markup.Escape(project.Repository.BaseBranch)}[/].");
        }

        AnsiConsole.MarkupLine($"  {step++}. [bold]specsmelter check[/] looks at tools, logins and access.");
        AnsiConsole.MarkupLine($"  {step++}. {(needsRestart ? "[bold]specsmelter down[/] and [bold]specsmelter up[/] restart the factory with the new project." : "[bold]specsmelter up[/] starts the factory and its dashboard.")}");
        var approval = project.RequireSpecApproval ? $", and a person sets [bold]{Markup.Escape(config.Signals.SpecApproved)}[/] on it" : "";
        AnsiConsole.MarkupLine($"  {step}. Set [bold]{Markup.Escape(config.Signals.Ready)}[/] on a spec{approval}. The factory works through its {(project.Tracker.Kind == TrackerKinds.AzureDevOps ? "child tasks" : "sub-issues")}; each needs a section \"Acceptance criteria\".");
    }
}
