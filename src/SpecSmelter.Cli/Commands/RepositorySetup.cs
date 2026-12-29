using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Infrastructure;
using SpecSmelter.Core.Setup;
using Spectre.Console;

namespace SpecSmelter.Cli.Commands;

/// <param name="Path">The person's own clone, or null when only the address is known.</param>
internal sealed record FoundRepository(string? Path, RemoteUrl Remote);

/// <summary>What <c>init</c> and <c>add</c> have in common.</summary>
internal static class RepositorySetup
{
    public static async Task<FoundRepository?> FindRepositoryAsync(string target, Git git, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(target))
        {
            if (RemoteUrl.Parse(ConfigLoader.ExpandUrl(target)) is { } given)
            {
                return new FoundRepository(null, given);
            }

            AnsiConsole.MarkupLine($"{Cli.Fail} {Markup.Escape(target)} is neither a folder nor the address of a repository on GitHub or Azure DevOps.");
            return null;
        }

        if (await git.TopLevelAsync(Path.GetFullPath(target), cancellationToken) is not { } root)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} {Markup.Escape(Path.GetFullPath(target))} is not in a git repository. Run the command inside your clone.");
            return null;
        }

        var url = await git.RemoteUrlAsync(root, "origin", cancellationToken);
        if (RemoteUrl.Parse(url) is { } remote)
        {
            return new FoundRepository(root, remote);
        }

        AnsiConsole.MarkupLine(url is null
            ? $"{Cli.Fail} {Markup.Escape(root)} has no remote 'origin'. The factory needs the repository on GitHub or Azure DevOps."
            : $"{Cli.Fail} The remote 'origin' ({Markup.Escape(RemoteUrl.WithoutLogin(url))}) is not on github.com or Azure DevOps. For GitHub Enterprise, write the project entry by hand (see README, Configuration).");
        return null;
    }

    public static bool IsSame(ProjectOptions project, FoundRepository repository) =>
        project.Repository.LocalPath == repository.Path || repository.Remote.IsRepositoryOf(project);

    /// <summary>Uses two different agents if two are installed, and T3 Code unless a person decides for headless.</summary>
    public static async Task<string> NewMachineConfigAsync(bool headless, CancellationToken cancellationToken)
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
        return SetupFiles.MachineConfig(headless || AskHeadless() ? RunnerKinds.Headless : RunnerKinds.T3, implement, review);
    }

    public static bool HasT3Code(FactoryConfig? config = null) => ProcessRunner.FindOnPath((config?.Runner.T3 ?? new T3Options()).Executable) is not null;

    /// <summary>Why T3 Code is recommended, for a machine that does not have it.</summary>
    public static void RecommendT3Code()
    {
        AnsiConsole.MarkupLine($"{Cli.Warn} T3 Code is not installed on this machine. It is recommended:");
        AnsiConsole.MarkupLine("  [link]https://t3.codes[/]");
        AnsiConsole.MarkupLine("  There you watch every agent while it works, answer it and steer it.");
        AnsiConsole.MarkupLine("  The factory can also run the agent CLIs headless. Then you cannot look into");
        AnsiConsole.MarkupLine("  a running agent or steer it; you see its questions and results on the ticket");
        AnsiConsole.MarkupLine("  and in the dashboard.");
    }

    /// <summary>Headless is a decision of a person. Without one to ask, the config names T3 Code and the check says what is missing.</summary>
    private static bool AskHeadless()
    {
        if (HasT3Code())
        {
            return false;
        }

        RecommendT3Code();
        if (CanAsk && AnsiConsole.Confirm("Run the agents headless, without T3 Code?", defaultValue: false))
        {
            return true;
        }

        AnsiConsole.MarkupLine("  The config names T3 Code. Install it before [bold]specsmelter up[/],");
        AnsiConsole.MarkupLine("  or set [bold]runner.kind: headless[/] in the machine config.");
        return false;
    }

    /// <summary>A name on the PATH is not enough: some editors install a placeholder that only asks to install the tool.</summary>
    private static async Task<bool> AnswersAsync(string command, CancellationToken cancellationToken) =>
        ProcessRunner.FindOnPath(command) is { } path
        && (await ProcessRunner.Instance.RunAsync(new ProcessSpec { FileName = path, Arguments = ["--version"], Timeout = TimeSpan.FromSeconds(20) }, cancellationToken)).Success;

    public static bool ReportProblems(FactoryConfig config)
    {
        var problems = ConfigLoader.Validate(config);
        foreach (var problem in problems)
        {
            AnsiConsole.MarkupLine($"{Cli.Fail} {Markup.Escape(problem)}");
        }

        return problems.Count == 0;
    }

    public static async Task<string?> LoginProblemAsync(RemoteUrl remote, ICredentialProvider credentials, CancellationToken cancellationToken)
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

    public static bool CanAsk => AnsiConsole.Profile.Capabilities.Interactive && !Console.IsInputRedirected;
}
