using System.Diagnostics;
using System.Globalization;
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

    /// <summary>Called once the process runs, with a reference that also identifies it after a restart.</summary>
    public Action<ProcessReference>? Started { get; init; }
}

/// <summary>Names one process on this machine. The start time guards against a reused process id.</summary>
public sealed record ProcessReference(int Id, long StartTicks)
{
    public static ProcessReference? Of(Process process)
    {
        try
        {
            return new ProcessReference(process.Id, process.StartTime.ToUniversalTime().Ticks);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // It ended already.
            return null;
        }
    }

    public static ProcessReference? Parse(string? text)
    {
        var parts = text?.Split('@');
        return parts is { Length: 2 }
            && int.TryParse(parts[0], CultureInfo.InvariantCulture, out var id)
            && long.TryParse(parts[1], CultureInfo.InvariantCulture, out var ticks)
            ? new ProcessReference(id, ticks)
            : null;
    }

    public bool IsAlive() => With(_ => { });

    /// <summary>Ends the process and everything it started. Returns true if it is gone.</summary>
    public bool Kill()
    {
        With(process =>
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        });
        return !IsAlive();
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Id}@{StartTicks}");

    private bool With(Action<Process> action)
    {
        try
        {
            using var process = Process.GetProcessById(Id);

            // Linux derives the start time from clock ticks, so two reads may differ slightly.
            if (process.HasExited || Math.Abs(process.StartTime.ToUniversalTime().Ticks - StartTicks) > TimeSpan.TicksPerSecond * 2)
            {
                return false;
            }

            action(process);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
    }
}

public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken = default);
}

/// <summary>
/// Runs external commands without a shell, with a timeout and captured output. The command counts, not
/// what it leaves behind: a build server that it started in the background may keep the output open for hours.
/// </summary>
public sealed class ProcessRunner : IProcessRunner
{
    public static readonly ProcessRunner Instance = new();

    /// <summary>How long the rest of the output may take after the command ended.</summary>
    private static readonly TimeSpan OutputEndsWithin = TimeSpan.FromSeconds(5);

    /// <summary>How long a killed command may take to disappear.</summary>
    private static readonly TimeSpan KillEndsWithin = TimeSpan.FromSeconds(10);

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
        var closed = false;
        var stopwatch = Stopwatch.StartNew();
        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.Exited += (_, _) => exited.TrySetResult();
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

        if (spec.Started is not null && ProcessReference.Of(process) is { } reference)
        {
            spec.Started(reference);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var timedOut = false;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(spec.Timeout);
            try
            {
                await WriteInputAsync(process, spec.StandardInput).WaitAsync(timeout.Token);
                await exited.Task.WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                timedOut = !cancellationToken.IsCancellationRequested;
                TryKill(process);
                await Task.WhenAny(exited.Task, Task.Delay(KillEndsWithin, CancellationToken.None));
            }
        }

        // Also waits for the end of the output, which comes only when nobody has it open any more.
        await Task.WhenAny(process.WaitForExitAsync(CancellationToken.None), Task.Delay(OutputEndsWithin, CancellationToken.None));
        lock (logLock)
        {
            closed = true;
            log?.Dispose();
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new ProcessResult(timedOut || !exited.Task.IsCompleted ? -1 : process.ExitCode, stdout.ToString().TrimEnd(), stderr.ToString().TrimEnd(), timedOut, stopwatch.Elapsed);

        void Append(StringBuilder target, string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (logLock)
            {
                if (closed)
                {
                    return;
                }

                target.AppendLine(line);
                log?.WriteLine(line);
            }
        }
    }

    /// <summary>A command that does not read a long input blocks this, so the caller limits it.</summary>
    private static async Task WriteInputAsync(Process process, string? input)
    {
        try
        {
            if (input is not null)
            {
                await process.StandardInput.WriteAsync(input);
            }

            process.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The process exited before reading its input.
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
