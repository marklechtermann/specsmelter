using System.ComponentModel;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Engine;
using SpecSmelter.Core.Infrastructure;
using SpecSmelter.Core.Setup;
using SpecSmelter.Core.Trackers;
using Spectre.Console;
using Spectre.Console.Cli;

namespace SpecSmelter.Cli.Commands;

/// <summary>
/// Takes a repository once through the whole factory: it creates three tiny, independent tickets
/// and releases them, with the login of the person who runs it. First it makes sure that the repository allows
/// the automatic merge; what is missing it writes into the clone, and the person commits it.
/// </summary>
public sealed class DemoCommand : AsyncCommand<DemoCommand.Settings>
{
    public sealed class Settings : ConfigSettings
    {
        [CommandArgument(0, "[PATH]")]
        [Description("A folder inside your clone (default: here).")]
        public string? Target { get; init; }

        [CommandOption("--no-auto-merge")]
        [Description("Leave the settings as they are and merge the pull requests yourself.")]
        public bool NoAutoMerge { get; init; }

        [CommandOption("-y|--yes")]
        [Description("Do not ask before changing files in the clone and before creating the issues.")]
        public bool Yes { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        var paths = settings.Paths();
        var git = new Git(ProcessRunner.Instance);
        var files = new GitProjectFiles(git);
        Cli.Header("demo");

        if (await RepositorySetup.FindRepositoryAsync(settings.Target ?? ".", git, cancellationToken) is not { } repository)
        {
            return 1;
        }

        if (repository.Path is not { } root)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} Run [bold]specsmelter demo[/] in your own clone of the repository, not with its address.");
            return 1;
        }

        if (repository.Remote.TrackerKind != TrackerKinds.GitHub)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} The demo creates GitHub issues. It does not work with Azure Boards yet.");
            return 1;
        }

        // The machine config is only read, as in init: it can name other labels and another place for the login.
        var text = File.Exists(paths.ConfigFile) ? await File.ReadAllTextAsync(paths.ConfigFile, cancellationToken) : ConfigLoader.Template();
        var machine = ConfigLoader.Parse(text, paths.ConfigFile, paths.RepositoriesDirectory);
        var isAdded = machine.Projects.Any(p => RepositorySetup.IsSame(p, repository));
        var config = new FactoryConfig { Signals = machine.Signals, Credentials = machine.Credentials };
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var credentials = new CredentialProvider(config.Credentials, ProcessRunner.Instance, TimeProvider.System);
        if (await RepositorySetup.LoginProblemAsync(repository.Remote, credentials, cancellationToken) is { } loginProblem)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} The demo creates issues with your login. {Markup.Escape(loginProblem)}");
            return 1;
        }

        var project = await ProjectAsync();
        string? login;
        try
        {
            await git.FetchAsync(root, "origin", project.GitHost.PushUrl, await project.GitHost.GetPushTokenAsync(cancellationToken), cancellationToken);
            login = await project.GitHost.CurrentUserAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is CredentialException or TrackerException or HttpRequestException or GitException)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} Cannot reach the repository. {Markup.Escape(ex.Message)}");
            return 1;
        }

        // 1. The settings. The factory only believes what is on the base branch.
        AnsiConsole.MarkupLine("[bold]1. Settings[/]");
        project = await ProjectAsync();
        var options = project.Options;
        var branch = options.Repository.BaseBranch;
        var pushed = await git.ReadFileAsync(root, $"refs/remotes/{project.BaseRef}", ProjectFile.FileName, cancellationToken);
        var settingsFile = Path.Combine(root, ProjectFile.FileName);
        if (pushed is null && !File.Exists(settingsFile))
        {
            AnsiConsole.MarkupLine($"  {Cli.Fail} The repository has no {ProjectFile.FileName}. Run [bold]specsmelter init[/] first.");
            return 1;
        }

        if (options.SettingsError is not null)
        {
            AnsiConsole.MarkupLine($"  {Cli.Fail} {Markup.Escape(options.SettingsError)}");
            return 1;
        }

        var toPush = new List<string>();
        if (pushed is null)
        {
            toPush.Add(ProjectFile.FileName);
        }

        if (!settings.NoAutoMerge && !await AllowAutoMergeAsync(git, root, project, pushed is not null, settings.Yes, toPush, cancellationToken))
        {
            return 1;
        }

        if (toPush.Count > 0)
        {
            var added = string.Join(' ', toPush.Distinct(StringComparer.Ordinal));
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("[bold]Next[/]");
            AnsiConsole.MarkupLine($"  1. Read the changes, commit them and push them to {Markup.Escape(branch)}:");
            AnsiConsole.MarkupLine($"     [bold]git add {Markup.Escape(added)}[/]");
            AnsiConsole.MarkupLine("     [bold]git commit -m \"Prepare the SpecSmelter demo\"[/]");
            AnsiConsole.MarkupLine("     [bold]git push -u origin HEAD[/]");
            AnsiConsole.MarkupLine("  2. Run [bold]specsmelter demo[/] again. It then creates the tickets.");
            return 0;
        }

        AnsiConsole.MarkupLine(settings.NoAutoMerge
            ? $"  {Cli.Ok} {ProjectFile.FileName} is on {Markup.Escape(branch)}"
            : $"  {Cli.Ok} {Markup.Escape(branch)} allows automatic merging and has CI for pull requests");

        // 2. The tickets.
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[bold]2. Tickets[/]");
        if (login is null ? options.AuthorizedUsers.Count > 0 : !options.MayRelease(login))
        {
            AnsiConsole.MarkupLine($"  {Cli.Fail} {ProjectFile.FileName} lists authorizedUsers, and {Markup.Escape(login ?? "your login")} is not one of them. The factory would ignore the tickets.");
            return 1;
        }

        var name = $"{options.Tracker.GitHub.Owner}/{options.Tracker.GitHub.Repo}";
        var issues = new GitHubIssues(options.Tracker.GitHub, http, credentials);
        var created = new List<CreatedIssue>();
        try
        {
            // Two demos at once would change the same files.
            if (await issues.FindOpenAsync([.. Demo.Files.Select(Demo.TicketTitle)], cancellationToken) is { Count: > 0 } open)
            {
                AnsiConsole.MarkupLine($"  {Cli.Fail} The last demo is not finished. Still open: {string.Join(", ", open.Select(n => "#" + n))}. Wait for these tickets, or close them.");
                return 1;
            }

            AnsiConsole.MarkupLine($"  {Demo.Files.Count} independent tickets on {Markup.Escape(name)}, created as {Markup.Escape(login ?? "you")}.");
            AnsiConsole.MarkupLine($"  Each one lets an agent write the time into one file: {string.Join(", ", Demo.Files)}.");
            if (!settings.Yes && !Ask("  Create them and start the factory on them?"))
            {
                AnsiConsole.MarkupLine($"  {Cli.Skip} Nothing was created.");
                return 1;
            }

            await project.Tracker.MissingSignalsAsync(create: true, cancellationToken);
            await Demo.CreateAsync(issues, config.Signals, !settings.NoAutoMerge, (title, issue) =>
            {
                created.Add(issue);
                AnsiConsole.MarkupLine($"  {Cli.Ok} #{issue.Number} {Markup.Escape(title)}");
            }, cancellationToken);
        }
        catch (Exception ex) when (ex is CredentialException or TrackerException or HttpRequestException)
        {
            AnsiConsole.MarkupLine($"  {Cli.Fail} {Markup.Escape(ex.Message)}");
            if (created.Count > 0)
            {
                AnsiConsole.MarkupLine("  The demo is not complete. Close the issues listed above, then try again.");
            }

            return 1;
        }

        PrintNextSteps(settings, options, $"https://github.com/{name}/issues", config.Signals, isAdded);
        return 0;

        async Task<ProjectContext> ProjectAsync()
        {
            var entry = SetupFiles.AddProject("projects: []\n", repository.Remote.CloneUrl, root)!;
            var alone = await ConfigLoader.BuildAsync(entry, paths, files, cancellationToken);
            return ProjectContext.Create(alone.Projects[0], config, http, credentials);
        }
    }

    /// <summary>
    /// Automatic merging has to be on and there has to be a CI check. What the base branch does not have
    /// is written into the clone and added to <paramref name="toPush"/>. False when it cannot go on.
    /// </summary>
    private static async Task<bool> AllowAutoMergeAsync(Git git, string root, ProjectContext project, bool settingsPushed, bool yes, List<string> toPush, CancellationToken cancellationToken)
    {
        var settingsFile = Path.Combine(root, ProjectFile.FileName);
        string? newSettings = null;
        if (!settingsPushed || project.Options.AutoMerge.Mode != AutoMergeModes.On)
        {
            if (!File.Exists(settingsFile))
            {
                AnsiConsole.MarkupLine($"  {Cli.Fail} Your clone has no {ProjectFile.FileName}, but {Markup.Escape(project.BaseRef)} has. Update the clone with [bold]git pull[/], then try again.");
                return false;
            }

            var current = await File.ReadAllTextAsync(settingsFile, cancellationToken);
            if (ProjectFile.Text(ProjectFile.ParseMapping(current, ProjectFile.FileName), ["autoMerge", "mode"]) != AutoMergeModes.On)
            {
                newSettings = SetupFiles.SwitchAutoMergeOn(current);
                if (newSettings is null)
                {
                    AnsiConsole.MarkupLine($"  {Cli.Fail} Set [bold]autoMerge.mode: on[/] in {Markup.Escape(settingsFile)} yourself; SpecSmelter cannot change this file safely.");
                    return false;
                }
            }

            toPush.Add(ProjectFile.FileName);
        }

        var newWorkflow = false;
        if (!await HasPushedCiAsync(git, root, project.BaseRef, cancellationToken))
        {
            var local = LocalCi(root);
            newWorkflow = local is null;
            toPush.Add(local ?? Demo.WorkflowPath);
        }

        if (newSettings is null && !newWorkflow)
        {
            if (toPush.Count > 0)
            {
                AnsiConsole.MarkupLine($"  {Cli.Warn} Not on {Markup.Escape(project.BaseRef)} yet: {Markup.Escape(string.Join(", ", toPush.Distinct(StringComparer.Ordinal)))}");
            }

            return true;
        }

        AnsiConsole.MarkupLine("  For an automatic merge, the repository still needs:");
        if (newSettings is not null)
        {
            AnsiConsole.MarkupLine($"  - [bold]autoMerge.mode: on[/] in {ProjectFile.FileName}. It holds for the whole repository, but SpecSmelter");
            AnsiConsole.MarkupLine("    only merges what a person released with the auto-merge label.");
        }

        if (newWorkflow)
        {
            AnsiConsole.MarkupLine($"  - a CI check on pull requests: {Demo.WorkflowPath}");
        }

        if (!yes && !Ask("  Write this into your clone? You commit it yourself."))
        {
            AnsiConsole.MarkupLine($"  {Cli.Skip} Nothing was changed. To merge the demo yourself: [bold]specsmelter demo --no-auto-merge[/]");
            return false;
        }

        if (newSettings is not null)
        {
            await File.WriteAllTextAsync(settingsFile, newSettings, cancellationToken);
            AnsiConsole.MarkupLine($"  {Cli.Ok} Changed {ProjectFile.FileName}");
        }

        if (newWorkflow)
        {
            var file = Path.Combine(root, Demo.WorkflowPath);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, Demo.Workflow(project.Options.Repository.BaseBranch), cancellationToken);
            AnsiConsole.MarkupLine($"  {Cli.Ok} Created {Demo.WorkflowPath}");
        }

        return true;
    }

    private static bool RunsOnPullRequests(string? workflow) => workflow?.Contains("pull_request", StringComparison.Ordinal) == true;

    private static bool IsWorkflow(string path) => Path.GetExtension(path) is ".yml" or ".yaml";

    private static async Task<bool> HasPushedCiAsync(Git git, string root, string baseRef, CancellationToken cancellationToken)
    {
        var listed = await git.RunAsync(root, ["ls-tree", "--name-only", $"refs/remotes/{baseRef}", ".github/workflows/"], cancellationToken);
        foreach (var path in listed.Success ? listed.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(IsWorkflow) : [])
        {
            if (RunsOnPullRequests(await git.ReadFileAsync(root, $"refs/remotes/{baseRef}", path, cancellationToken)))
            {
                return true;
            }
        }

        return false;
    }

    private static string? LocalCi(string root)
    {
        var folder = Path.Combine(root, ".github", "workflows");
        return !Directory.Exists(folder) ? null
            : Directory.EnumerateFiles(folder).Order(StringComparer.Ordinal).FirstOrDefault(f => IsWorkflow(f) && RunsOnPullRequests(File.ReadAllText(f))) is { } file
                ? ".github/workflows/" + Path.GetFileName(file)
                : null;
    }

    private static bool Ask(string question)
    {
        if (RepositorySetup.CanAsk)
        {
            return AnsiConsole.Confirm(question);
        }

        AnsiConsole.MarkupLine($"  {Cli.Warn} Nobody is here to answer. Run it with [bold]--yes[/] to agree.");
        return false;
    }

    private static void PrintNextSteps(Settings settings, ProjectOptions options, string issuesUrl, SignalOptions signals, bool isAdded)
    {
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[bold]Next[/]");
        AnsiConsole.MarkupLine($"  The factory starts at its next poll. Watch it in the dashboard and here: {Markup.Escape(issuesUrl)}");
        if (options.RequireSpecApproval)
        {
            AnsiConsole.MarkupLine($"  {Cli.Warn} This repository asks for an approval: set [bold]{Markup.Escape(signals.SpecApproved)}[/] on each ticket, or nothing starts.");
        }

        AnsiConsole.MarkupLine($"  It works on as many tickets at once as [bold]factory.maxParallelRuns[/] in its config.yaml allows; for all {Demo.Files.Count} set it to {Demo.Files.Count}.");
        AnsiConsole.MarkupLine(settings.NoAutoMerge
            ? "  Merge the pull requests yourself."
            : "  SpecSmelter merges the pull requests when CI is green, one at a time.");
        if (!settings.NoAutoMerge && options.AutoMerge.RequireDifferentReviewModel)
        {
            AnsiConsole.MarkupLine("  It merges only if the factory implements and reviews with two different models (agents in its config.yaml).");
        }

        if (!isAdded)
        {
            AnsiConsole.MarkupLine($"  If your factory does not have this repository yet: [bold]specsmelter add {Markup.Escape(RemoteUrl.WithoutLogin(options.Repository.Url ?? ""))}[/]");
        }
    }
}
