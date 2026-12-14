using System.Diagnostics;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Cli.Daemon;

/// <summary>
/// Starts <c>specsmelter serve --detached</c> as a background process that outlives the terminal:
/// in its own session on Linux and macOS (<c>setsid</c>), without a console window on Windows.
/// </summary>
public static class DaemonLauncher
{
    public static void StartDetached(AppPaths paths, int? port)
    {
        var (fileName, prefix) = SelfCommand();
        var args = new List<string>(prefix) { "serve", "--detached", "--config", paths.ConfigFile };
        if (port is not null)
        {
            args.AddRange(["--port", port.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        }

        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = paths.StateDirectory,
        };

        var setsid = OperatingSystem.IsWindows() ? null : ProcessRunner.FindOnPath("setsid");
        if (setsid is not null)
        {
            psi.FileName = setsid;
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add(fileName);
        }
        else
        {
            psi.FileName = fileName;
        }

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        // Pass the state and config locations on, so the daemon resolves the same paths.
        psi.Environment[AppPaths.StateDirVariable] = paths.StateDirectory;
        psi.Environment[AppPaths.ConfigDirVariable] = paths.ConfigDirectory;

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the SpecSmelter daemon.");

        // The daemon never writes to these pipes; close them so nothing ties it to this terminal.
        process.StandardInput.Close();
        process.StandardOutput.Close();
        process.StandardError.Close();
    }

    /// <summary>How to start this program again: the apphost directly, or <c>dotnet specsmelter.dll</c>.</summary>
    public static (string FileName, IReadOnlyList<string> Prefix) SelfCommand()
    {
        var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot find the specsmelter executable.");
        var name = Path.GetFileNameWithoutExtension(processPath);
        if (string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            // Assembly.Location is empty in single-file apps; under the dotnet host there is a dll next to us.
            var assembly = Path.Combine(AppContext.BaseDirectory, typeof(DaemonLauncher).Assembly.GetName().Name + ".dll");
            return (processPath, [assembly]);
        }

        return (processPath, []);
    }
}
