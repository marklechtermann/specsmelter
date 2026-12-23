using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Core.Engine;

/// <summary>Reads the project settings again while the factory runs.</summary>
public interface IProjectUpdates
{
    /// <summary>Returns a new context when the settings in the repository changed, else null. Throws when they are invalid.</summary>
    Task<ProjectContext?> RefreshAsync(ProjectContext current, CancellationToken cancellationToken);
}

/// <summary>
/// Builds the project again from the machine config of this start and the current <c>factory.yaml</c>
/// on the base branch. So a merged change of the gates works everywhere without a restart.
/// </summary>
public sealed class ProjectUpdates(string machineConfig, AppPaths paths, IProjectFiles files, HttpClient http, ICredentialProvider credentials) : IProjectUpdates
{
    public async Task<ProjectContext?> RefreshAsync(ProjectContext current, CancellationToken cancellationToken)
    {
        // The machine config is the one of this start, so the place identifies the entry. Mistakes of other projects are theirs.
        var config = await ConfigLoader.BuildAsync(machineConfig, paths, files, cancellationToken);
        var project = config.Projects[current.Options.Position];
        if (project.SettingsError is not null)
        {
            throw new ConfigException(project.SettingsError);
        }

        if (current.Options.SettingsError is null && Text(project) == Text(current.Options))
        {
            current.Options.SettingsSource = project.SettingsSource;
            current.Options.SettingsWarning = project.SettingsWarning;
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
