using System.Reflection;
using System.Text.RegularExpressions;
using SpecSmelter.Core.Domain;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace SpecSmelter.Core.Configuration;

public static partial class ConfigLoader
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .Build();

    private static readonly ISerializer Serializer = new SerializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
        .Build();

    /// <summary>
    /// Loads the machine config and lays it over the <c>factory.yaml</c> of each repository.
    /// A missing file yields the defaults.
    /// </summary>
    public static async Task<FactoryConfig> LoadAsync(AppPaths paths, IProjectFiles files, CancellationToken cancellationToken) =>
        File.Exists(paths.ConfigFile)
            ? await BuildAsync(await File.ReadAllTextAsync(paths.ConfigFile, cancellationToken), paths, files, cancellationToken)
            : Normalize(new FactoryConfig());

    public static async Task<FactoryConfig> BuildAsync(string yaml, AppPaths paths, IProjectFiles files, CancellationToken cancellationToken)
    {
        // Parse the machine config alone first: its mistakes are reported with the right line.
        var machine = Parse(yaml, paths.ConfigFile, paths.RepositoriesDirectory);
        var root = ProjectFile.ParseMapping(yaml, paths.ConfigFile);
        if (ProjectFile.Find(root, ["projects"]) is not YamlSequenceNode projects || projects.Children.Count == 0)
        {
            return machine;
        }

        var settings = new RepositorySettings?[projects.Children.Count];
        var errors = new string?[projects.Children.Count];
        var bare = projects.Children.Select(p => p is YamlMappingNode entry && entry.Children.Keys.All(k => k is YamlScalarNode { Value: "name" or "enabled" or "repository" or "tracker" })).ToArray();
        for (var i = 0; i < projects.Children.Count; i++)
        {
            if (projects.Children[i] is not YamlMappingNode entry || string.IsNullOrWhiteSpace(machine.Projects[i].Repository.LocalPath))
            {
                continue;
            }

            var repository = machine.Projects[i].Repository;
            var found = await files.ReadAsync(repository.LocalPath, repository.Remote, ProjectFile.Text(entry, ["repository", "baseBranch"]), cancellationToken)
                ?? new RepositorySettings(null, null, null, repository.Url, null);
            settings[i] = found;
            try
            {
                projects.Children[i] = Complete(entry, found);
            }
            catch (ConfigException ex) when (found.Yaml is not null)
            {
                // A mistake in one repository must not stop the others. Its project waits until it is repaired.
                errors[i] = ex.Message;
                if (NameIn(found.Yaml) is { } name)
                {
                    // Open runs find their project by its name.
                    ProjectFile.SetDefault(entry, ["name"], name);
                }

                projects.Children[i] = Complete(entry, found with { Yaml = null });
            }

            YamlMappingNode Complete(YamlMappingNode own, RepositorySettings from)
            {
                var source = $"{from.Source ?? ProjectFile.FileName} ({repository.LocalPath})";
                if (from.Yaml is not null)
                {
                    _ = ProjectFile.ParseMapping(from.Yaml, source);
                    ParseProject(from.Yaml, source);
                }

                // The name comes from the remote only if no file has one.
                var merged = ProjectFile.Merge(own, from, source);
                InheritAgents(merged, machine.Agents);
                if (from.Yaml is not null)
                {
                    var alone = Parse(ProjectFile.Write(new YamlMappingNode("projects", new YamlSequenceNode(merged))), source, paths.RepositoriesDirectory).Projects[0];
                    var problems = ProblemsOf(machine, alone, $"project '{alone.Name}'");
                    if (problems.Count > 0)
                    {
                        throw new ConfigException($"{source}: {string.Join(" ", problems)}");
                    }
                }

                return merged;
            }
        }

        var config = Parse(ProjectFile.Write(root), paths.ConfigFile, paths.RepositoriesDirectory);
        for (var i = 0; i < settings.Length; i++)
        {
            config.Projects[i].Position = i;
            config.Projects[i].SettingsSource = settings[i]?.Source;
            config.Projects[i].SettingsWarning = settings[i]?.Warning;
            config.Projects[i].SettingsError = errors[i];
            if (bare[i] && settings[i] is { Yaml: null })
            {
                var repository = config.Projects[i].Repository;
                config.Projects[i].SettingsMissing = true;
                config.Projects[i].SettingsWarning = $"{ProjectFile.FileName} is not on {repository.Remote}/{repository.BaseBranch} yet, so the factory starts nothing here. Run 'specsmelter init' in your own clone of the repository, read the file, then commit and push it.";
            }

            KeepsItsServer(machine.Projects[i], config.Projects[i], paths.ConfigFile);
        }

        return config;
    }

    /// <summary>The last check before a token is used: whatever a repository wrote, servers and folders are those of the machine config.</summary>
    private static void KeepsItsServer(ProjectOptions machine, ProjectOptions merged, string source)
    {
        if (machine.Tracker.GitHub.ApiUrl != merged.Tracker.GitHub.ApiUrl
            || machine.Tracker.GitHub.WebUrl != merged.Tracker.GitHub.WebUrl
            || machine.Repository.LocalPath != merged.Repository.LocalPath
            || machine.Repository.Url != merged.Repository.Url)
        {
            throw new ConfigException($"{source}: the settings of project '{merged.Name}' would send the token to another server or use another folder.");
        }
    }

    private static string? NameIn(string yaml)
    {
        try
        {
            return ProjectFile.Text(ProjectFile.ParseMapping(yaml, ""), ["name"]) is { } name && ProjectNameRegex().IsMatch(name) ? name : null;
        }
        catch (ConfigException)
        {
            return null;
        }
    }

    /// <summary>
    /// A project that names only a part of an agent gets the rest from the machine. A model belongs to
    /// its harness, so it is taken over only together with the same one.
    /// </summary>
    private static void InheritAgents(YamlMappingNode project, AgentOptions machine)
    {
        if (ProjectFile.Find(project, ["agents"]) is not YamlMappingNode)
        {
            return;
        }

        foreach (var (role, agent) in new[] { ("implement", machine.Implement), ("review", machine.Review) })
        {
            ProjectFile.SetDefault(project, ["agents", role, "harness"], agent.Harness);
            if (!string.IsNullOrWhiteSpace(agent.Model) && ProjectFile.Text(project, ["agents", role, "harness"]) == agent.Harness)
            {
                ProjectFile.SetDefault(project, ["agents", role, "model"], agent.Model);
            }
        }
    }

    private static void ParseProject(string yaml, string source)
    {
        try
        {
            _ = Deserializer.Deserialize<ProjectOptions?>(yaml);
        }
        catch (YamlException ex)
        {
            throw new ConfigException(Describe(ex, source));
        }
    }

    public static FactoryConfig Parse(string yaml, string source = "config", string? repositoriesDirectory = null)
    {
        FactoryConfig? config;
        try
        {
            config = Deserializer.Deserialize<FactoryConfig?>(yaml);
        }
        catch (YamlException ex)
        {
            throw new ConfigException(Describe(ex, source));
        }

        return Normalize(config ?? new FactoryConfig(), repositoriesDirectory);
    }

    private static string Describe(YamlException ex, string source)
    {
        var location = ex.Start.Line > 0 ? $" (line {ex.Start.Line}, column {ex.Start.Column})" : "";
        return $"{source}{location}: {ex.InnerException?.Message ?? ex.Message}";
    }

    public static string Serialize(FactoryConfig config) => Serializer.Serialize(config);

    public static string Serialize(ProjectOptions project) => Serializer.Serialize(project);

    /// <summary>The commented default config file shipped with SpecSmelter.</summary>
    public static string Template()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("SpecSmelter.Core.config.template.yaml")
            ?? throw new InvalidOperationException("Config template resource is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Writes the template if no config file exists. Returns true if it created the file.</summary>
    public static bool EnsureExists(AppPaths paths)
    {
        if (File.Exists(paths.ConfigFile))
        {
            return false;
        }

        var directory = Path.GetDirectoryName(paths.ConfigFile);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(paths.ConfigFile, Template());
        return true;
    }

    private static FactoryConfig Normalize(FactoryConfig config, string? repositoriesDirectory = null)
    {
        config.Projects ??= [];
        config.Logging ??= new LoggingOptions();
        config.Harnesses ??= [];
        foreach (var project in config.Projects)
        {
            project.Repository ??= new RepositoryOptions();
            project.Tracker ??= new TrackerOptions();
            project.Gates ??= [];
            project.ProtectedPaths ??= [];
            project.AuthorizedUsers ??= [];
            project.Notify ??= [];
            project.AutoMerge ??= new AutoMergeOptions();
            project.AutoMerge.SensitivePaths ??= [];
            project.AutoMerge.TestPaths ??= [];
            project.Reviews = [.. (project.Reviews ?? []).Select(r => r ?? new ReviewOptions())];
            foreach (var review in project.Reviews)
            {
                review.Paths = [.. (review.Paths ?? []).Where(p => !string.IsNullOrWhiteSpace(p))];
            }

            // The settings that hold the gates are always protected, whatever the list says.
            if (!project.ProtectedPaths.Contains(ProjectFile.FileName, StringComparer.OrdinalIgnoreCase))
            {
                project.ProtectedPaths.Add(ProjectFile.FileName);
            }

            // So are the skills of the reviews: an agent does not change what judges it. A SKILL.md
            // speaks for its folder, which holds the files it refers to.
            foreach (var skill in project.Reviews.Select(r => r.Skill).Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.EndsWith("/SKILL.md", StringComparison.OrdinalIgnoreCase) ? s[..^"SKILL.md".Length] : s))
            {
                if (!project.ProtectedPaths.Contains(skill, StringComparer.OrdinalIgnoreCase))
                {
                    project.ProtectedPaths.Add(skill);
                }
            }

            if (!string.IsNullOrWhiteSpace(project.Repository.Url))
            {
                project.Repository.Url = ExpandUrl(project.Repository.Url);
                if (string.IsNullOrWhiteSpace(project.Repository.LocalPath) && repositoriesDirectory is not null)
                {
                    project.Repository.LocalPath = Path.Combine(repositoriesDirectory, FolderFor(project.Repository.Url));
                }
            }

            if (!string.IsNullOrWhiteSpace(project.Repository.LocalPath))
            {
                project.Repository.LocalPath = Path.GetFullPath(AppPaths.ExpandHome(project.Repository.LocalPath));
            }

            project.Repository.Kind ??= project.Tracker.Kind == TrackerKinds.AzureDevOps
                ? RepositoryKinds.AzureRepos
                : RepositoryKinds.GitHub;

            if (string.IsNullOrWhiteSpace(project.Repository.Name))
            {
                project.Repository.Name = project.Repository.Kind == RepositoryKinds.GitHub
                    && !string.IsNullOrWhiteSpace(project.Tracker.GitHub.Owner)
                    ? $"{project.Tracker.GitHub.Owner}/{project.Tracker.GitHub.Repo}"
                    : project.Name;
            }

            project.Tracker.AzureDevOps.OrganizationUrl = project.Tracker.AzureDevOps.OrganizationUrl.TrimEnd('/');
            if (project.Tracker.GitHub.Board is { } board)
            {
                board.Columns = new Dictionary<string, string>(board.Columns ?? [], StringComparer.OrdinalIgnoreCase);
            }
        }

        if (!config.Factory.BranchPrefix.EndsWith('/') && config.Factory.BranchPrefix.Length > 0)
        {
            config.Factory.BranchPrefix += "/";
        }

        return config;
    }

    /// <summary>Turns the short form <c>owner/repo</c> into the GitHub address.</summary>
    public static string ExpandUrl(string url) =>
        GitHubShortRegex().IsMatch(url.Trim()) ? $"https://github.com/{url.Trim()}.git" : url.Trim();

    private static string FolderFor(string url)
    {
        var name = RemoteUrl.Parse(url) is not { } remote ? url
            : remote.Project.Length > 0 && !string.Equals(remote.Project, remote.Repository, StringComparison.OrdinalIgnoreCase) ? $"{remote.Owner}-{remote.Project}-{remote.Name}"
            : $"{remote.Owner}-{remote.Name}";
        return FolderRegex().Replace(name, "-").Trim('-', '.');
    }

    /// <summary>Checks the config for mistakes. Returns human-readable problems; empty means valid.</summary>
    public static IReadOnlyList<string> Validate(FactoryConfig config)
    {
        var problems = new List<string>();

        if (config.Server.Port is < 1 or > 65535)
        {
            problems.Add($"server.port {config.Server.Port} is not a valid port.");
        }

        if (config.Runner.T3.Port is < 1 or > 65535)
        {
            problems.Add($"runner.t3.port {config.Runner.T3.Port} is not a valid port.");
        }

        if (Uri.CheckHostName(config.Server.PublicHost.Trim('[', ']')) == UriHostNameType.Unknown)
        {
            problems.Add($"server.publicHost '{config.Server.PublicHost}' is not a host name or IP address. Leave out 'http://' and the port.");
        }

        if (!LoggingOptions.IsKnown(config.Logging.Level))
        {
            problems.Add($"logging.level '{config.Logging.Level}' is unknown; use debug, info or warn.");
        }

        if (config.Factory.PollIntervalSeconds < 10)
        {
            problems.Add("factory.pollIntervalSeconds must be at least 10.");
        }

        if (config.Factory.MaxParallelRuns < 1)
        {
            problems.Add("factory.maxParallelRuns must be at least 1.");
        }

        if (config.Factory.MaxParallelReviews < 1)
        {
            problems.Add("factory.maxParallelReviews must be at least 1.");
        }

        if (config.Runner.Kind is not (RunnerKinds.T3 or RunnerKinds.Headless))
        {
            problems.Add($"runner.kind '{config.Runner.Kind}' is unknown; use 't3' or 'headless'.");
        }

        CheckAgent(config, config.Agents.Implement, "agents.implement", problems);
        CheckAgent(config, config.Agents.Review, "agents.review", problems);

        if (config.Factory is { PullRequestRounds: < 0 } or { UsageLimitRetries: < 0 } or { UsageLimitWaitMinutes: < 1 })
        {
            problems.Add("factory.pullRequestRounds and factory.usageLimitRetries must not be negative, factory.usageLimitWaitMinutes must be at least 1.");
        }

        var signalNames = config.Signals.PeopleOwned.Concat(config.Signals.FactoryOwned).ToList();
        if (signalNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != signalNames.Count)
        {
            problems.Add("signals: every signal needs its own tag or label name.");
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < config.Projects.Count; i++)
        {
            var p = config.Projects[i];
            var where = string.IsNullOrWhiteSpace(p.Name) ? $"projects[{i}]" : $"project '{p.Name}'";
            problems.AddRange(ProblemsOf(config, p, where));
            if (!string.IsNullOrWhiteSpace(p.Name) && !names.Add(p.Name))
            {
                problems.Add($"{where}: the name is used twice.");
            }
        }

        foreach (var folder in config.Projects.Where(p => RemoteUrl.Parse(p.Repository.Url) is not null).GroupBy(p => p.Repository.LocalPath, StringComparer.Ordinal))
        {
            if (folder.Select(p => RemoteUrl.Parse(p.Repository.Url)).Distinct().Count() > 1)
            {
                problems.Add($"{string.Join(" and ", folder.Select(p => $"project '{p.Name}'"))}: two repositories share the folder {folder.Key}. Set another repository.localPath.");
            }
        }

        return problems;
    }

    /// <summary>The mistakes of one project.</summary>
    public static IReadOnlyList<string> ProblemsOf(FactoryConfig config, ProjectOptions p, string where)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(p.Name))
        {
            problems.Add($"{where}: name is required.");
        }
        else if (!ProjectNameRegex().IsMatch(p.Name))
        {
            problems.Add($"{where}: name may only contain letters, digits, '-', '_' and '.'.");
        }

        switch (p.Tracker.Kind)
        {
            case TrackerKinds.GitHub:
                if (string.IsNullOrWhiteSpace(p.Tracker.GitHub.Owner) || string.IsNullOrWhiteSpace(p.Tracker.GitHub.Repo))
                {
                    problems.Add($"{where}: tracker.gitHub.owner and tracker.gitHub.repo are required.");
                }

                if (p.Tracker.GitHub.Board is { } board)
                {
                    if (board.Project < 1)
                    {
                        problems.Add($"{where}: tracker.gitHub.board.project must be the board number from its URL (.../projects/3).");
                    }

                    if (string.IsNullOrWhiteSpace(board.StatusField))
                    {
                        problems.Add($"{where}: tracker.gitHub.board.statusField is empty.");
                    }

                    foreach (var key in (board.Columns ?? []).Keys.Where(k => !GitHubBoardOptions.StateKeys.Contains(k, StringComparer.OrdinalIgnoreCase)))
                    {
                        problems.Add($"{where}: tracker.gitHub.board.columns has an unknown state '{key}'; use {string.Join(", ", GitHubBoardOptions.StateKeys)}.");
                    }
                }

                break;
            case TrackerKinds.AzureDevOps:
                if (string.IsNullOrWhiteSpace(p.Tracker.AzureDevOps.OrganizationUrl) || string.IsNullOrWhiteSpace(p.Tracker.AzureDevOps.Project))
                {
                    problems.Add($"{where}: tracker.azureDevOps.organizationUrl and tracker.azureDevOps.project are required.");
                }
                else if (!Uri.TryCreate(p.Tracker.AzureDevOps.OrganizationUrl, UriKind.Absolute, out _))
                {
                    problems.Add($"{where}: tracker.azureDevOps.organizationUrl must be an absolute URL such as https://dev.azure.com/contoso.");
                }

                break;
            default:
                problems.Add($"{where}: tracker.kind '{p.Tracker.Kind}' is unknown; use 'github' or 'azure-devops'.");
                break;
        }

        if (p.Repository.Kind is not (RepositoryKinds.GitHub or RepositoryKinds.AzureRepos))
        {
            problems.Add($"{where}: repository.kind '{p.Repository.Kind}' is unknown; use 'github' or 'azure-repos'.");
        }
        else if (p.Repository.Kind == RepositoryKinds.GitHub && p.Repository.Name?.Contains('/', StringComparison.Ordinal) != true)
        {
            problems.Add($"{where}: repository.name must be 'owner/repo' for GitHub.");
        }
        else if (p.Repository.Kind == RepositoryKinds.AzureRepos && p.Tracker.Kind != TrackerKinds.AzureDevOps)
        {
            problems.Add($"{where}: an Azure Repos repository needs an azure-devops tracker (organization and project come from there).");
        }

        if (string.IsNullOrWhiteSpace(p.Repository.LocalPath))
        {
            problems.Add($"{where}: repository.localPath is required (a local clone of the target repository), or repository.url to clone from.");
        }

        CheckAutoMerge(p, where, problems);
        CheckReviews(p, where, problems);

        for (var g = 0; g < p.Gates.Count; g++)
        {
            if (string.IsNullOrWhiteSpace(p.Gates[g].Run))
            {
                problems.Add($"{where}: gates[{g}].run is empty.");
            }
        }

        if (p.Agents is not null)
        {
            CheckAgent(config, p.Agents.Implement, $"{where}: agents.implement", problems);
            CheckAgent(config, p.Agents.Review, $"{where}: agents.review", problems);
        }

        return problems;
    }

    private static void CheckAutoMerge(ProjectOptions project, string where, List<string> problems)
    {
        var options = project.AutoMerge;
        if (options.Mode is not (AutoMergeModes.Off or AutoMergeModes.Shadow or AutoMergeModes.On))
        {
            problems.Add($"{where}: autoMerge.mode '{options.Mode}' is unknown; use 'off', 'shadow' or 'on'.");
        }

        if (options.Method is not ("squash" or "merge" or "rebase"))
        {
            problems.Add($"{where}: autoMerge.method '{options.Method}' is unknown; use 'squash', 'merge' or 'rebase'.");
        }

        if (options.MaxChangedLines < 1 || options.MaxFixRounds < 0)
        {
            problems.Add($"{where}: autoMerge.maxChangedLines must be at least 1 and autoMerge.maxFixRounds at least 0.");
        }
    }

    private static void CheckReviews(ProjectOptions project, string where, List<string> problems)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < project.Reviews.Count; i++)
        {
            var review = project.Reviews[i];
            var entry = $"{where}: reviews[{i}]";
            if (string.IsNullOrWhiteSpace(review.Name))
            {
                problems.Add($"{entry}: name is required.");
            }
            else if (!ReviewNameRegex().IsMatch(review.Name))
            {
                problems.Add($"{entry}: name '{review.Name}' may only contain lower-case letters, digits and '-', and at most 40 of them.");
            }
            else if (review.Name == ReviewRun.General)
            {
                problems.Add($"{entry}: the name '{ReviewRun.General}' belongs to the review that always runs. Choose another one.");
            }
            else if (!names.Add(review.Name))
            {
                problems.Add($"{entry}: the name '{review.Name}' is used twice.");
            }

            if (string.IsNullOrWhiteSpace(review.Skill))
            {
                problems.Add($"{entry}: skill is required (the path of a skill file in the repository).");
            }
            else if (!SkillPathRegex().IsMatch(review.Skill) || review.Skill.Split('/').Any(part => part is "" or "." or ".."))
            {
                problems.Add($"{entry}: skill '{review.Skill}' must be the path of a file inside the repository, such as .agents/skills/web-api-review/SKILL.md.");
            }
        }
    }

    private static void CheckAgent(FactoryConfig config, AgentRef? agent, string where, List<string> problems)
    {
        if (agent is null || string.IsNullOrWhiteSpace(agent.Harness))
        {
            problems.Add($"{where}: harness is required.");
            return;
        }

        try
        {
            var harness = config.ResolveHarness(agent.Harness);
            if (config.Runner.Kind == RunnerKinds.T3 && string.IsNullOrWhiteSpace(harness.T3Provider))
            {
                problems.Add($"{where}: harness '{agent.Harness}' has no t3Provider.");
            }
        }
        catch (ConfigException ex)
        {
            problems.Add($"{where}: {ex.Message}");
        }
    }

    [GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial Regex ProjectNameRegex();

    [GeneratedRegex(@"^[a-z0-9-]{1,40}\z")]
    private static partial Regex ReviewNameRegex();

    /// <summary>A plain path: it goes into briefs, and as a protected path it must mean exactly this file.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9._@+ /-]+\z")]
    private static partial Regex SkillPathRegex();

    [GeneratedRegex("^[A-Za-z0-9-]+/[A-Za-z0-9._-]+$")]
    private static partial Regex GitHubShortRegex();

    [GeneratedRegex("[^A-Za-z0-9._-]+")]
    private static partial Regex FolderRegex();
}
