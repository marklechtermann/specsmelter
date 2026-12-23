using System.Globalization;
using System.Text.RegularExpressions;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Domain;
using SpecSmelter.Core.Infrastructure;

namespace SpecSmelter.Core.Engine;

public interface IScriptGate
{
    Task<IReadOnlyList<GateResult>> RunAsync(string worktree, ProjectOptions project, string logDirectory, int round, CancellationToken cancellationToken);
}

/// <summary>
/// Runs the project's gate commands in the worktree, one after the other, and stops at the first
/// failure. Deterministic: no agent decides whether the build is green.
/// </summary>
public sealed partial class ScriptGate(IProcessRunner processes, FactoryOptions factory, IReadOnlyList<string> secretVariables) : IScriptGate
{
    private const int TailLines = 80;

    public async Task<IReadOnlyList<GateResult>> RunAsync(string worktree, ProjectOptions project, string logDirectory, int round, CancellationToken cancellationToken)
    {
        var results = new List<GateResult>();
        var environment = secretVariables.ToDictionary(name => name, _ => (string?)null);
        environment["CI"] = "true";
        environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        environment["DOTNET_NOLOGO"] = "1";
        Directory.CreateDirectory(logDirectory);
        for (var i = 0; i < project.Gates.Count; i++)
        {
            var gate = project.Gates[i];
            var name = string.IsNullOrWhiteSpace(gate.Name) ? $"gate-{i + 1}" : gate.Name;
            var log = Path.Combine(logDirectory, string.Create(CultureInfo.InvariantCulture, $"gate-r{round}-{i + 1}-{Sanitize(name)}.log"));
            var (fileName, args) = ProcessRunner.Shell(OperatingSystem.IsWindows() ? ForWindows(gate.Run) : gate.Run);
            var timeout = TimeSpan.FromMinutes(gate.TimeoutMinutes ?? factory.GateTimeoutMinutes);
            await File.WriteAllTextAsync(log, $"$ {gate.Run}\n", cancellationToken);
            var result = await processes.RunAsync(
                new ProcessSpec
                {
                    FileName = fileName,
                    Arguments = args,
                    WorkingDirectory = worktree,
                    Timeout = timeout,
                    LogFile = log,
                    Environment = new Dictionary<string, string?>(environment) { ["SPECSMELTER_GATE"] = name },
                },
                cancellationToken);

            var gateResult = new GateResult(name, gate.Run, result.ExitCode, result.TimedOut, result.Duration, Tail(result.Combined, TailLines), log);
            results.Add(gateResult);
            if (!gateResult.Passed)
            {
                break;
            }
        }

        return results;
    }

    /// <summary>
    /// The same settings run on every machine, but <c>cmd.exe</c> does not start <c>./gradlew</c>. With a
    /// backslash it finds the wrapper for Windows next to it.
    /// </summary>
    public static string ForWindows(string line) => LocalProgramRegex().Replace(line, @"${before}.\");

    [GeneratedRegex(@"(?<before>^\s*|[&|(]\s*)\./(?=\w)")]
    private static partial Regex LocalProgramRegex();

    public static string Tail(string text, int lines)
    {
        var all = text.Split('\n');
        var tail = all.Length <= lines ? text : string.Join('\n', all[^lines..]);
        return tail.Length > 6000 ? tail[^6000..] : tail;
    }

    private static string Sanitize(string name) =>
        new(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray());
}
