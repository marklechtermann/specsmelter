using System.Diagnostics;
using System.Text;

namespace SpecSmelter.Core.Infrastructure;

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut, TimeSpan Duration)
{
    public bool Success => ExitCode == 0 && !TimedOut;

    public string Combined => string.IsNullOrEmpty(StdErr) ? StdOut : string.IsNullOrEmpty(StdOut) ? StdErr : StdOut + "\n" + StdErr;
}

public sealed class ProcessSpec
{
    public required string FileName { get; init; }

    public IReadOnlyList<string> Arguments { get; init; } = [];

    public string? WorkingDirectory { get; init; }

    public string? StandardInput { get; init; }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(2);

    public IReadOnlyDictionary<string, string?>? Environment { get; init; }

    /// <summary>Optional file that receives stdout and stderr as they arrive.</summary>
    public string? LogFile { get; init; }
}

public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken = default);
}

/// <summary>Runs external commands without a shell, with a timeout and captured output.</summary>
public sealed class ProcessRunner : IProcessRunner
{
    public static readonly ProcessRunner Instance = new();

    public async Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = spec.FileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in spec.Arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        if (!string.IsNullOrEmpty(spec.WorkingDirectory))
        {
            psi.WorkingDirectory = spec.WorkingDirectory;
        }

        if (spec.Environment is not null)
        {
            foreach (var (key, value) in spec.Environment)
            {
                if (value is null)
                {
                    psi.Environment.Remove(key);
                }
                else
                {
                    psi.Environment[key] = value;
                }
            }
        }

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        StreamWriter? log = null;
        if (spec.LogFile is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(spec.LogFile)!);
            log = new StreamWriter(spec.LogFile, append: true, Encoding.UTF8) { AutoFlush = true };
        }

        var logLock = new object();
        var stopwatch = Stopwatch.StartNew();
        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => Append(stdout, e.Data);
        process.ErrorDataReceived += (_, e) => Append(stderr, e.Data);

        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            log?.Dispose();
            return new ProcessResult(127, "", $"Cannot start '{spec.FileName}': {ex.Message}", false, stopwatch.Elapsed);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            if (spec.StandardInput is not null)
            {
                await process.StandardInput.WriteAsync(spec.StandardInput.AsMemory(), cancellationToken);
            }

            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The process exited before reading its input.
        }

        var timedOut = false;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(spec.Timeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                timedOut = !cancellationToken.IsCancellationRequested;
                TryKill(process);
                await process.WaitForExitAsync(CancellationToken.None);
                if (cancellationToken.IsCancellationRequested)
                {
                    log?.Dispose();
                    throw;
                }
            }
        }

        // Flush the async readers.
        process.WaitForExit();
        log?.Dispose();

        return new ProcessResult(timedOut ? -1 : process.ExitCode, stdout.ToString().TrimEnd(), stderr.ToString().TrimEnd(), timedOut, stopwatch.Elapsed);

        void Append(StringBuilder target, string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (logLock)
            {
                target.AppendLine(line);
                log?.WriteLine(line);
            }
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    /// <summary>Finds an executable on the PATH, including the usual Windows extensions.</summary>
    public static string? FindOnPath(string command)
    {
        if (Path.IsPathRooted(command))
        {
            return File.Exists(command) ? command : null;
        }

        var paths = (System.Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        string[] extensions = OperatingSystem.IsWindows()
            ? [.. (System.Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries), ""]
            : [""];

        foreach (var directory in paths)
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory, command + extension);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        // Common user-space install locations that a service PATH may miss.
        var home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        string[] extra =
        [
            Path.Combine(home, ".local", "bin"),
            Path.Combine(home, ".opencode", "bin"),
            Path.Combine(home, ".dotnet"),
            Path.Combine(home, ".dotnet", "tools"),
        ];
        foreach (var directory in extra)
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory, command + extension);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <summary>Builds a shell invocation for a gate command line.</summary>
    public static (string FileName, IReadOnlyList<string> Arguments) Shell(string commandLine) =>
        OperatingSystem.IsWindows()
            ? ("cmd.exe", ["/d", "/s", "/c", commandLine])
            : ("/bin/sh", ["-c", commandLine]);
}
