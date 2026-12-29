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
/// Takes a repository through the whole factory: it creates tiny, independent tickets and releases them,
/// with the login of the person who runs it. Tickets that a review always refuses show what happens when a
/// person has to step in. First it makes sure that the repository has the settings for this; what is missing
/// it writes into the clone, and the person commits it.
/// </summary>
public sealed class DemoCommand : AsyncCommand<DemoCommand.Settings>
{
    public sealed class Settings : ConfigSettings
    {
        [CommandArgument(0, "[PATH]")]
        [Description("A folder inside your clone (default: here).")]
        public string? Target { get; init; }

        [CommandOption("-n|--count <N>")]
        [Description("How many tickets go through to the merge.")]
        [DefaultValue(Demo.DefaultCount)]
        public int Count { get; init; } = Demo.DefaultCount;

        [CommandOption("--failing <N>")]
        [Description("How many more tickets a review refuses in every round, until the factory needs a person.")]
        [DefaultValue(0)]
        public int Failing { get; init; }

        [CommandOption("--no-auto-merge")]
        [Description("Do not switch automatic merging on; merge the pull requests yourself.")]
        public bool NoAutoMerge { get; init; }

        [CommandOption("-y|--yes")]
        [Description("Do not ask before changing files in the clone and before creating the issues.")]
        public bool Yes { get; init; }

        public override ValidationResult Validate() =>
            Count < 0 || Failing < 0 ? ValidationResult.Error("--count and --failing cannot be negative.")
            : Count == 0 && Failing == 0 ? ValidationResult.Error("There is nothing to do: --count and --failing are both 0.")
            : Count > Demo.MaxTickets || Failing > Demo.MaxTickets || Count + Failing > Demo.MaxTickets ? ValidationResult.Error($"A demo has at most {Demo.MaxTickets} tickets, because every one costs tokens.")
            : base.Validate();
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

        if (!await PrepareAsync(git, root, project, pushed is not null, settings, toPush, cancellationToken))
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
            AnsiConsole.MarkupLine("  2. Run the same command again. It then creates the tickets.");
            return 0;
        }

        AnsiConsole.MarkupLine(settings.NoAutoMerge
            ? $"  {Cli.Ok} {ProjectFile.FileName} is on {Markup.Escape(branch)}"
            : $"  {Cli.Ok} {Markup.Escape(branch)} allows automatic merging and has CI for pull requests");
        if (settings.Failing > 0)
        {
            AnsiConsole.MarkupLine($"  {Cli.Ok} {Markup.Escape(branch)} has the review {Demo.Reviewer} for {Demo.RefusedFiles}");
        }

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
            // Other demos may still run. Two tickets for the same file would get in each other's way.
            var tickets = Demo.Plan(settings.Count, settings.Failing, await issues.OpenTitlesAsync(cancellationToken));
            AnsiConsole.MarkupLine($"  {tickets.Count} independent ticket{(tickets.Count == 1 ? "" : "s")} on {Markup.Escape(name)}, created as {Markup.Escape(login ?? "you")}. Each one lets an agent write the time into one file.");
            Describe(tickets.Where(t => !t.Refused), "go through to the merge");
            Describe(tickets.Where(t => t.Refused), "are refused in every review round, until the factory needs you");
            if (!settings.Yes && !Ask("  Create them and start the factory on them?"))
            {
                AnsiConsole.MarkupLine($"  {Cli.Skip} Nothing was created.");
                return 1;
            }

            await project.Tracker.MissingSignalsAsync(create: true, cancellationToken);
            await Demo.CreateAsync(issues, tickets, config.Signals, !settings.NoAutoMerge, (ticket, issue) =>
            {
                created.Add(issue);
                AnsiConsole.MarkupLine($"  {Cli.Ok} #{issue.Number} {Markup.Escape(ticket.Title)}");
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

        static void Describe(IEnumerable<DemoTicket> tickets, string what)
        {
            var files = tickets.Select(t => t.File).ToList();
            if (files.Count > 0)
            {
                AnsiConsole.MarkupLine($"  - {files.Count} {what}: {Markup.Escape(string.Join(", ", files))}");
            }
        }

        async Task<ProjectContext> ProjectAsync()
        {
            var entry = SetupFiles.AddProject("projects: []\n", repository.Remote.CloneUrl, root)!;
            var alone = await ConfigLoader.BuildAsync(entry, paths, files, cancellationToken);
            return ProjectContext.Create(alone.Projects[0], config, http, credentials);
        }
    }

    /// <summary>
    /// What the demo needs on the base branch: automatic merging and a CI check, and for tickets that fail
    /// the review that refuses them. What is missing is written into the clone and added to
    /// <paramref name="toPush"/>. False when it cannot go on.
    /// </summary>
    private static async Task<bool> PrepareAsync(Git git, string root, ProjectContext project, bool settingsPushed, Settings settings, List<string> toPush, CancellationToken cancellationToken)
    {
        var settingsFile = Path.Combine(root, ProjectFile.FileName);
        var changes = new List<string>();
        var write = new List<(string Path, string Text, bool IsNew)>();
        var forMerge = false;
        var needsMode = !settings.NoAutoMerge && (!settingsPushed || project.Options.AutoMerge.Mode != AutoMergeModes.On);
        var needsReview = settings.Failing > 0 && (!settingsPushed || project.Options.Reviews.All(r => r.Agent != Demo.Reviewer));
        if (needsMode || needsReview)
        {
            if (!File.Exists(settingsFile))
            {
                AnsiConsole.MarkupLine($"  {Cli.Fail} Your clone has no {ProjectFile.FileName}, but {Markup.Escape(project.BaseRef)} has. Update the clone with [bold]git pull[/], then try again.");
                return false;
            }

            var before = await File.ReadAllTextAsync(settingsFile, cancellationToken);
            var current = ProjectFile.ParseMapping(before, ProjectFile.FileName);
            var text = before;
            if (needsMode && ProjectFile.Text(current, ["autoMerge", "mode"]) != AutoMergeModes.On)
            {
                if (SetupFiles.SwitchAutoMergeOn(text) is not { } switched)
                {
                    AnsiConsole.MarkupLine($"  {Cli.Fail} Set [bold]autoMerge.mode: on[/] in {Markup.Escape(settingsFile)} yourself; SpecSmelter cannot change this file safely.");
                    return false;
                }

                text = switched;
                forMerge = true;
                changes.Add($"[bold]autoMerge.mode: on[/] in {ProjectFile.FileName}. It holds for the whole repository, but SpecSmelter\n    only merges what a person released with the auto-merge label.");
            }

            if (needsReview && !SetupFiles.HasReview(current, Demo.Reviewer))
            {
                if (SetupFiles.AddReview(text, Demo.Reviewer, Demo.RefusedFiles) is not { } extended)
                {
                    AnsiConsole.MarkupLine($"  {Cli.Fail} Add this under [bold]reviews[/] in {Markup.Escape(settingsFile)} yourself; SpecSmelter cannot change this file safely:");
                    AnsiConsole.WriteLine(SetupFiles.ReviewEntry(Demo.Reviewer, Demo.RefusedFiles, 4).TrimEnd('\n'));
                    return false;
                }

                text = extended;
                changes.Add($"the review {Demo.Reviewer} in {ProjectFile.FileName}. It refuses every change to {Demo.RefusedFiles} and runs for no other file.");
            }

            if (text != before)
            {
                write.Add((ProjectFile.FileName, text, false));
            }

            toPush.Add(ProjectFile.FileName);
        }

        if (settings.Failing > 0 && !await git.HasFileAsync(root, $"refs/remotes/{project.BaseRef}", Demo.ReviewerPath, cancellationToken))
        {
            if (!File.Exists(Path.Combine(root, Demo.ReviewerPath)))
            {
                changes.Add($"the instructions of that review: {Demo.ReviewerPath}");
                write.Add((Demo.ReviewerPath, Demo.ReviewerFile, true));
            }

            toPush.Add(Demo.ReviewerPath);
        }

        if (!settings.NoAutoMerge && !await HasPushedCiAsync(git, root, project.BaseRef, cancellationToken))
        {
            var local = LocalCi(root);
            if (local is null)
            {
                forMerge = true;
                changes.Add($"a CI check on pull requests: {Demo.WorkflowPath}");
                write.Add((Demo.WorkflowPath, Demo.Workflow(project.Options.Repository.BaseBranch), true));
            }

            toPush.Add(local ?? Demo.WorkflowPath);
        }

        if (write.Count == 0)
        {
            if (toPush.Count > 0)
            {
                AnsiConsole.MarkupLine($"  {Cli.Warn} Not on {Markup.Escape(project.BaseRef)} yet: {Markup.Escape(string.Join(", ", toPush.Distinct(StringComparer.Ordinal)))}");
            }

            return true;
        }

        AnsiConsole.MarkupLine("  For this demo, the repository still needs:");
        foreach (var change in changes)
        {
            AnsiConsole.MarkupLine($"  - {change}");
        }

        if (!settings.Yes && !Ask("  Write this into your clone? You commit it yourself."))
        {
            AnsiConsole.MarkupLine($"  {Cli.Skip} Nothing was changed." + (forMerge ? " To merge the demo yourself, add [bold]--no-auto-merge[/]." : ""));
            return false;
        }

        foreach (var (path, text, isNew) in write)
        {
            var file = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, text, cancellationToken);
            AnsiConsole.MarkupLine($"  {Cli.Ok} {(isNew ? "Created" : "Changed")} {path}");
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

        AnsiConsole.MarkupLine("  It works on as many tickets at once as [bold]factory.maxParallelRuns[/] in its config.yaml allows; the others wait for a free place.");
        if (settings.Count > 0)
        {
            AnsiConsole.MarkupLine(settings.NoAutoMerge
                ? "  Merge the pull requests yourself."
                : "  SpecSmelter merges the pull requests when CI is green, one at a time.");
        }

        if (settings.Failing > 0)
        {
            AnsiConsole.MarkupLine($"  The refused tickets end with [bold]{Markup.Escape(signals.NeedsHuman)}[/] after [bold]factory.reviewRounds[/] rounds (3 if nobody changed it). Then it is your turn:");
            AnsiConsole.MarkupLine($"  set [bold]{Markup.Escape(signals.AcceptFindings)}[/] on the ticket to go on with the change as it is, or close the ticket and the pull request and cancel the run in the dashboard.");
            AnsiConsole.MarkupLine($"  {Cli.Warn} Each of them counts as a failed run. After [bold]factory.failuresBeforePause[/] in a row (3 if nobody changed it) the");
            AnsiConsole.MarkupLine($"  factory takes no new ticket of this repository until you run [bold]specsmelter resume --project {Markup.Escape(options.Name)}[/].");
        }

        if (settings.Count > 0 && !settings.NoAutoMerge && options.AutoMerge.RequireDifferentReviewModel)
        {
            AnsiConsole.MarkupLine("  It merges only if the factory implements and reviews with two different models (agents in its config.yaml).");
        }

        if (!isAdded)
        {
            AnsiConsole.MarkupLine($"  If your factory does not have this repository yet: [bold]specsmelter add {Markup.Escape(RemoteUrl.WithoutLogin(options.Repository.Url ?? ""))}[/]");
        }
    }
}
