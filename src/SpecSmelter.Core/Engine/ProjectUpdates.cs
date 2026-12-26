using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Infrastructure;
using YamlDotNet.RepresentationModel;

namespace SpecSmelter.Core.Engine;

/// <summary>Reads the project settings again while the factory runs.</summary>
public interface IProjectUpdates
{
    /// <summary>Returns a new context when the settings in the repository changed, else null. Throws when they are invalid.</summary>
    Task<ProjectContext?> RefreshAsync(ProjectContext current, CancellationToken cancellationToken);

    /// <summary>
    /// Returns all projects of the machine config when that file changed, else null. Only the list of
    /// projects is taken over; the other keys of the file need a restart. Throws when the file is invalid.
    /// </summary>
    Task<IReadOnlyList<ProjectContext>?> ReadListAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Builds the project again from the machine config and the current <c>factory.yaml</c> on the base
/// branch. So a merged change of the gates works everywhere without a restart, and so does
/// <c>specsmelter add</c>.
/// </summary>
public sealed class ProjectUpdates(string machineConfig, AppPaths paths, IProjectFiles files, HttpClient http, ICredentialProvider credentials) : IProjectUpdates
{
    private readonly string _started = machineConfig;

    /// <summary>The machine config of this start, with the list of projects that was read last.</summary>
    private string _current = machineConfig;
    private string _lastSeen = machineConfig;

    public async Task<IReadOnlyList<ProjectContext>?> ReadListAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(paths.ConfigFile) || await File.ReadAllTextAsync(paths.ConfigFile, cancellationToken) is not { } text || text == _lastSeen)
        {
            return null;
        }

        var written = ProjectFile.ParseMapping(text, paths.ConfigFile);
        _ = ConfigLoader.Parse(text, paths.ConfigFile);
        var next = ProjectFile.ParseMapping(_started, paths.ConfigFile);
        next.Children.Remove(new YamlScalarNode("projects"));
        if (ProjectFile.Find(written, ["projects"]) is YamlSequenceNode { Children.Count: > 0 } projects)
        {
            next.Add("projects", projects);
        }

        var merged = ProjectFile.Write(next);
        var config = await ConfigLoader.BuildAsync(merged, paths, files, cancellationToken);
        if (ConfigLoader.Validate(config) is { Count: > 0 } problems)
        {
            throw new ConfigException($"{paths.ConfigFile}: {string.Join(" ", problems)}");
        }

        (_current, _lastSeen) = (merged, text);
        return config.Projects.Select(p => ProjectContext.Create(p, config, http, credentials)).ToList();
    }

    public async Task<ProjectContext?> RefreshAsync(ProjectContext current, CancellationToken cancellationToken)
    {
        if (current.Options.Position < 0)
        {
            return null;
        }

        // The place identifies the entry; ReadListAsync and the engine keep both in step. Mistakes of other projects are theirs.
        var config = await ConfigLoader.BuildAsync(_current, paths, files, cancellationToken);
        var project = config.Projects[current.Options.Position];
        if (project.SettingsError is not null)
        {
            throw new ConfigException(project.SettingsError);
        }

        if (current.Options.SettingsError is null && Text(project) == Text(current.Options))
        {
            current.Options.SettingsSource = project.SettingsSource;
            current.Options.SettingsWarning = project.SettingsWarning;
            current.Options.SettingsMissing = project.SettingsMissing;
            return null;
        }

        if (!string.Equals(project.Name, current.Name, StringComparison.OrdinalIgnoreCase))
        {
            throw new ConfigException($"The project was renamed from '{current.Name}' to '{project.Name}'. Restart SpecSmelter to use the new name.");
        }

        return ProjectContext.Create(project, config, http, credentials, current.Health);

        static string Text(ProjectOptions options) => ConfigLoader.Serialize(options);
    }
}
