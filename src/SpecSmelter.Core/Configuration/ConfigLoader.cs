using System.Reflection;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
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

    /// <summary>Loads the config file. A missing file yields the defaults.</summary>
    public static FactoryConfig Load(string path)
    {
        if (!File.Exists(path))
        {
            return Normalize(new FactoryConfig());
        }

        return Parse(File.ReadAllText(path), path);
    }

    public static FactoryConfig Parse(string yaml, string source = "config")
    {
        FactoryConfig? config;
        try
        {
            config = Deserializer.Deserialize<FactoryConfig?>(yaml);
        }
        catch (YamlException ex)
        {
            var location = ex.Start.Line > 0 ? $" (line {ex.Start.Line}, column {ex.Start.Column})" : "";
            var message = ex.InnerException?.Message ?? ex.Message;
            throw new ConfigException($"{source}{location}: {message}");
        }

        return Normalize(config ?? new FactoryConfig());
    }

    public static string Serialize(FactoryConfig config) => Serializer.Serialize(config);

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

    private static FactoryConfig Normalize(FactoryConfig config)
    {
        config.Projects ??= [];
        config.Harnesses ??= [];
        foreach (var project in config.Projects)
        {
            project.Repository ??= new RepositoryOptions();
            project.Tracker ??= new TrackerOptions();
            project.Gates ??= [];
            project.ProtectedPaths ??= [];
            project.AuthorizedUsers ??= [];
            project.Notify ??= [];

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

    /// <summary>Checks the config for mistakes. Returns human-readable problems; empty means valid.</summary>
    public static IReadOnlyList<string> Validate(FactoryConfig config)
    {
        var problems = new List<string>();

        if (config.Server.Port is < 1 or > 65535)
        {
            problems.Add($"server.port {config.Server.Port} is not a valid port.");
        }

        if (config.Factory.PollIntervalSeconds < 10)
        {
            problems.Add("factory.pollIntervalSeconds must be at least 10.");
        }

        if (config.Factory.MaxParallelRuns < 1)
        {
            problems.Add("factory.maxParallelRuns must be at least 1.");
        }

        if (config.Runner.Kind is not (RunnerKinds.T3 or RunnerKinds.Headless))
        {
            problems.Add($"runner.kind '{config.Runner.Kind}' is unknown; use 't3' or 'headless'.");
        }

        CheckAgent(config, config.Agents.Implement, "agents.implement", problems);
        CheckAgent(config, config.Agents.Review, "agents.review", problems);

        var signalNames = config.Signals.All;
        if (signalNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != signalNames.Count)
        {
            problems.Add("signals: every signal needs its own tag or label name.");
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < config.Projects.Count; i++)
        {
            var p = config.Projects[i];
            var where = string.IsNullOrWhiteSpace(p.Name) ? $"projects[{i}]" : $"project '{p.Name}'";

            if (string.IsNullOrWhiteSpace(p.Name))
            {
                problems.Add($"{where}: name is required.");
            }
            else if (!ProjectNameRegex().IsMatch(p.Name))
            {
                problems.Add($"{where}: name may only contain letters, digits, '-', '_' and '.'.");
            }
            else if (!names.Add(p.Name))
            {
                problems.Add($"{where}: the name is used twice.");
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
                problems.Add($"{where}: repository.localPath is required (a local clone of the target repository).");
            }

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
        }

        return problems;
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
}
