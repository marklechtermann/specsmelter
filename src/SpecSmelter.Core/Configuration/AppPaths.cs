using System.Runtime.InteropServices;

namespace SpecSmelter.Core.Configuration;

/// <summary>
/// Where SpecSmelter keeps its files, following the conventions of each operating system.
/// <list type="bullet">
/// <item>Linux: config in <c>$XDG_CONFIG_HOME/specsmelter</c> (default <c>~/.config/specsmelter</c>),
/// state in <c>$XDG_STATE_HOME/specsmelter</c> (default <c>~/.local/state/specsmelter</c>).</item>
/// <item>Windows: config in <c>%APPDATA%\SpecSmelter</c>, state in <c>%LOCALAPPDATA%\SpecSmelter</c>.</item>
/// <item>macOS: both in <c>~/Library/Application Support/SpecSmelter</c>.</item>
/// </list>
/// <c>SPECSMELTER_CONFIG_DIR</c>, <c>SPECSMELTER_STATE_DIR</c> and <c>SPECSMELTER_CONFIG</c> override the defaults.
/// </summary>
public sealed class AppPaths
{
    public const string ConfigDirVariable = "SPECSMELTER_CONFIG_DIR";
    public const string StateDirVariable = "SPECSMELTER_STATE_DIR";
    public const string ConfigFileVariable = "SPECSMELTER_CONFIG";

    public AppPaths(string configDirectory, string stateDirectory, string? configFile = null)
    {
        ConfigDirectory = configDirectory;
        StateDirectory = stateDirectory;
        ConfigFile = configFile ?? Path.Combine(configDirectory, "config.yaml");
    }

    public string ConfigDirectory { get; }

    public string StateDirectory { get; }

    public string ConfigFile { get; }

    public string DatabaseFile => Path.Combine(StateDirectory, "specsmelter.db");

    public string DaemonFile => Path.Combine(StateDirectory, "daemon.json");

    public string LogDirectory => Path.Combine(StateDirectory, "logs");

    public string LogFile => Path.Combine(LogDirectory, "specsmelter.log");

    public string RunsDirectory => Path.Combine(StateDirectory, "runs");

    public string WorktreeDirectory => Path.Combine(StateDirectory, "worktrees");

    /// <summary>Clones that SpecSmelter made itself, for projects that only name a URL.</summary>
    public string RepositoriesDirectory => Path.Combine(StateDirectory, "repos");

    public string RunDirectory(string runId) => Path.Combine(RunsDirectory, runId);

    public static AppPaths Resolve(string? configFileOverride = null)
    {
        return Resolve(Environment.GetEnvironmentVariable, OperatingSystems.Current, configFileOverride);
    }

    public static AppPaths Resolve(Func<string, string?> env, OperatingSystemKind os, string? configFileOverride = null)
    {
        var home = env("HOME") ?? env("USERPROFILE") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        string configDir;
        string stateDir;
        switch (os)
        {
            case OperatingSystemKind.Windows:
                var appData = env("APPDATA") ?? Path.Combine(home, "AppData", "Roaming");
                var localAppData = env("LOCALAPPDATA") ?? Path.Combine(home, "AppData", "Local");
                configDir = Path.Combine(appData, "SpecSmelter");
                stateDir = Path.Combine(localAppData, "SpecSmelter");
                break;
            case OperatingSystemKind.MacOS:
                configDir = Path.Combine(home, "Library", "Application Support", "SpecSmelter");
                stateDir = Path.Combine(configDir, "state");
                break;
            default:
                var xdgConfig = NonEmpty(env("XDG_CONFIG_HOME")) ?? Path.Combine(home, ".config");
                var xdgState = NonEmpty(env("XDG_STATE_HOME")) ?? Path.Combine(home, ".local", "state");
                configDir = Path.Combine(xdgConfig, "specsmelter");
                stateDir = Path.Combine(xdgState, "specsmelter");
                break;
        }

        configDir = NonEmpty(env(ConfigDirVariable)) ?? configDir;
        stateDir = NonEmpty(env(StateDirVariable)) ?? stateDir;
        var configFile = NonEmpty(configFileOverride) ?? NonEmpty(env(ConfigFileVariable));
        if (configFile is not null)
        {
            configFile = ExpandHome(configFile, home);
        }

        return new AppPaths(configDir, stateDir, configFile is null ? null : Path.GetFullPath(configFile));
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(ConfigDirectory);
        Directory.CreateDirectory(StateDirectory);
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(RunsDirectory);
        Directory.CreateDirectory(WorktreeDirectory);
    }

    /// <summary>Expands a leading <c>~</c> to the user's home directory.</summary>
    public static string ExpandHome(string path, string? home = null)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '~')
        {
            return path;
        }

        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path.Length == 1)
        {
            return home;
        }

        if (path[1] is '/' or '\\')
        {
            return Path.Combine(home, path[2..]);
        }

        return path;
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

public enum OperatingSystemKind
{
    Linux,
    Windows,
    MacOS,
}

public static class OperatingSystems
{
    public static OperatingSystemKind Current =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? OperatingSystemKind.Windows
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? OperatingSystemKind.MacOS
        : OperatingSystemKind.Linux;
}
