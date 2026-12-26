using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;

namespace SpecSmelter.Core.Infrastructure;

public static class LogText
{
    private const int Longest = 1000;

    /// <summary>
    /// Text for one line of the log. Titles and comments come from other people, so they must not
    /// start a line of their own or control the terminal that shows the log.
    /// </summary>
    public static string Line(string text)
    {
        var line = new StringBuilder(Math.Min(text.Length, Longest));
        foreach (var c in text)
        {
            if (line.Length == Longest)
            {
                return line.Append('…').ToString();
            }

            line.Append(char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c);
        }

        return line.ToString();
    }
}

/// <summary>
/// Logs every program SpecSmelter starts, with its result. Never the environment, the input or the
/// output: tokens travel there.
/// </summary>
public sealed class LoggingProcessRunner(IProcessRunner inner, ILogger logger, TimeSpan? slow = null) : IProcessRunner
{
    private const int LongestArgument = 120;

    /// <summary>A command that takes this long is worth a line also without debug, and one while it runs: it may hang.</summary>
    private readonly TimeSpan _slow = slow ?? TimeSpan.FromSeconds(10);

    public async Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken = default)
    {
        var command = LogText.Line(string.Join(' ', spec.Arguments.Select(a => a.Length > LongestArgument ? a[..LongestArgument] + "…" : a).Prepend(Path.GetFileName(spec.FileName))));
        var folder = spec.WorkingDirectory is null ? "" : $" in {spec.WorkingDirectory}";
        var running = inner.RunAsync(spec, cancellationToken);
        using (var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            if (await Task.WhenAny(running, Task.Delay(_slow, ended.Token)) != running && !cancellationToken.IsCancellationRequested)
            {
                logger.LogInformation("{Command}{Folder}: still running", command, folder);
            }

            await ended.CancelAsync();
        }

        var result = await running;
        logger.Log(result.Duration >= _slow ? LogLevel.Information : LogLevel.Debug, "{Command}{Folder}: {Result} after {Duration:0.0} s",
            command, folder, result.TimedOut ? "timed out" : $"exit code {result.ExitCode}", result.Duration.TotalSeconds);
        return result;
    }
}

/// <summary>
/// Logs the requests to the tracker and the git host: changes always, reads with debug. Only method,
/// path and result; a query can hold a signature, a body the text of a ticket.
/// </summary>
public sealed class LoggingHttpHandler(HttpMessageHandler inner, ILogger logger) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.GetLeftPart(UriPartial.Path);
        var reads = request.Method == HttpMethod.Get || path is null
            || path.EndsWith("/graphql", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/wiql", StringComparison.OrdinalIgnoreCase);
        var started = Stopwatch.GetTimestamp();
        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            logger.Log(reads ? LogLevel.Debug : LogLevel.Information, "{Method} {Path}: {Status} after {Duration:0} ms",
                request.Method, path, (int)response.StatusCode, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return response;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            logger.LogWarning("{Method} {Path}: no answer after {Duration:0} ms. {Message}", request.Method, path, Stopwatch.GetElapsedTime(started).TotalMilliseconds, ex.Message);
            throw;
        }
    }
}
