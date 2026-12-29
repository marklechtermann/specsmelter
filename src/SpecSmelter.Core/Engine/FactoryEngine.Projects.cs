namespace SpecSmelter.Core.Engine;

/// <summary>Picks up changed project settings while the factory runs, and prepares the labels.</summary>
public sealed partial class FactoryEngine
{
    private static readonly TimeSpan SettingsInterval = TimeSpan.FromMinutes(5);

    /// <summary>Before a ticket starts, settings may only be as old as the poll that found it.</summary>
    private static readonly TimeSpan SettingsAgeAtStart = TimeSpan.FromSeconds(5);

    private string? _listProblem;

    /// <summary>
    /// Takes over projects that people added to the machine config or removed from it. A removed project
    /// takes no new tickets, and leaves when its last open run has ended.
    /// </summary>
    private async Task ReadProjectListAsync(CancellationToken cancellationToken)
    {
        if (_updates is null)
        {
            return;
        }

        try
        {
            if (await _updates.ReadListAsync(cancellationToken) is { } list)
            {
                var projects = new Dictionary<string, ProjectContext>(_projects, StringComparer.OrdinalIgnoreCase);
                foreach (var context in projects.Values.Where(p => !list.Any(l => string.Equals(l.Name, p.Name, StringComparison.OrdinalIgnoreCase))))
                {
                    context.Options.Position = -1;
                }

                foreach (var listed in list)
                {
                    if (projects.TryGetValue(listed.Name, out var known))
                    {
                        // Its changed keys arrive with the next look at its settings.
                        known.Options.Position = listed.Options.Position;
                        known.Health.SettingsReadAt = null;
                        continue;
                    }

                    RestoreHealth(listed);
                    projects[listed.Name] = listed;
                    Announce("settings", $"{listed.Name}: added to the factory.");
                }

                UseProjects(projects);
            }

            _listProblem = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (_listProblem != ex.Message)
            {
                _listProblem = ex.Message;
                Announce("settings", $"Cannot read the changed list of projects, the old one still applies. {ex.Message}", level: "warn");
            }
        }

        var open = _store.OpenRuns().Select(r => r.Project).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var gone = _projects.Values.Where(p => p.Options.Position < 0 && !open.Contains(p.Name)).ToList();
        if (gone.Count > 0)
        {
            UseProjects(_projects.Where(p => !gone.Contains(p.Value)).ToDictionary(StringComparer.OrdinalIgnoreCase));
            foreach (var context in gone)
            {
                Announce("settings", $"{context.Name}: removed from the factory.");
            }
        }
    }

    private void UseProjects(Dictionary<string, ProjectContext> projects)
    {
        _projects = projects;
        _config.Projects = projects.Values.Select(p => p.Options).OrderBy(p => p.Position).ToList();
    }

    private async Task<ProjectContext> RefreshProjectAsync(ProjectContext context, TimeSpan maxAge, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        // While a person has something to fix, for example a factory.yaml that is not pushed yet, look at every poll.
        var waitsForPerson = context.Options.SettingsWarning is not null || context.Options.SettingsError is not null || context.Health.SettingsProblem is not null;
        if (_updates is null || (!waitsForPerson && now - context.Health.SettingsReadAt < maxAge))
        {
            return context;
        }

        context.Health.SettingsReadAt = now;
        try
        {
            await FetchAsync(context, cancellationToken);
            var source = context.Options.SettingsSource;
            var updated = await _updates.RefreshAsync(context, cancellationToken);
            context.Health.SettingsProblem = null;
            if (updated is null)
            {
                if (context.Options.SettingsSource != source)
                {
                    Announce("settings", $"{context.Name}: the settings now come from {context.Options.SettingsSource ?? "the machine config"}.");
                }

                return context;
            }

            _projects[context.Name] = updated;
            var index = _config.Projects.IndexOf(context.Options);
            if (index >= 0)
            {
                _config.Projects[index] = updated.Options;
            }

            Announce("settings", $"{context.Name}: took over the changed settings from {updated.Options.SettingsSource}.");
            return updated;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (context.Health.SettingsProblem != ex.Message)
            {
                context.Health.SettingsProblem = ex.Message;
                Announce("settings", context.Options.SettingsError is null
                    ? $"{context.Name}: cannot read the settings again, the old ones still apply. {ex.Message}"
                    : $"{context.Name}: the project waits until its settings are repaired. {ex.Message}", level: "warn");
            }

            return context;
        }
    }

    /// <summary>
    /// Creates the labels that people and the factory use, if the repository does not have them yet.
    /// It only defines them; it never sets one on a ticket. A failure does not stop the project.
    /// </summary>
    private async Task EnsureSignalsExistAsync(ProjectContext context, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (context.Health.SignalsExist || _config.Factory.ShadowMode || now - context.Health.SignalsCheckedAt < SettingsInterval)
        {
            return;
        }

        context.Health.SignalsCheckedAt = now;
        try
        {
            var created = await context.Tracker.MissingSignalsAsync(create: true, cancellationToken);
            context.Health.SignalsExist = true;
            if (created.Count > 0)
            {
                Announce("settings", $"{context.Name}: created the missing labels {string.Join(", ", created)}.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Announce("settings", $"{context.Name}: cannot check or create the labels, next try in {SettingsInterval.TotalMinutes:0} minutes. {ex.Message}", level: "warn");
        }
    }
}
