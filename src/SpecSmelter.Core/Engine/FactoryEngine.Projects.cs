namespace SpecSmelter.Core.Engine;

/// <summary>Picks up changed project settings while the factory runs.</summary>
public sealed partial class FactoryEngine
{
    private static readonly TimeSpan SettingsInterval = TimeSpan.FromMinutes(5);

    private async Task<ProjectContext> RefreshProjectAsync(ProjectContext context, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (_updates is null || now - context.Health.SettingsReadAt < SettingsInterval)
        {
            return context;
        }

        context.Health.SettingsReadAt = now;
        try
        {
            await FetchAsync(context, cancellationToken);
            var updated = await _updates.RefreshAsync(context, cancellationToken);
            context.Health.SettingsProblem = null;
            if (updated is null)
            {
                return context;
            }

            _projects[context.Name] = updated;
            var index = _config.Projects.IndexOf(context.Options);
            if (index >= 0)
            {
                _config.Projects[index] = updated.Options;
            }

            _bus.Publish("settings", $"{context.Name}: took over the changed settings from {updated.Options.SettingsSource}.");
            return updated;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (context.Health.SettingsProblem != ex.Message)
            {
                context.Health.SettingsProblem = ex.Message;
                _bus.Publish("settings", context.Options.SettingsError is null
                    ? $"{context.Name}: cannot read the settings again, the old ones still apply. {ex.Message}"
                    : $"{context.Name}: the project waits until its settings are repaired. {ex.Message}", level: "warn");
            }

            return context;
        }
    }
}
