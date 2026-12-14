using System.Diagnostics;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using SpecSmelter.Core.Configuration;

namespace SpecSmelter.Cli.Daemon;

/// <summary>
/// The running daemon's address card: <c>daemon.json</c> in the state directory. Holds the control
/// token for mutating API calls, so the file is readable only by the user.
/// </summary>
public sealed record DaemonInfo(int Pid, string Url, string Bind, int Port, string Token, DateTimeOffset StartedAt, string Version, string ConfigFile)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static DaemonInfo? Read(AppPaths paths)
    {
        try
        {
            return File.Exists(paths.DaemonFile)
                ? JsonSerializer.Deserialize<DaemonInfo>(File.ReadAllText(paths.DaemonFile), Json)
                : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Write(AppPaths paths)
    {
        Directory.CreateDirectory(paths.StateDirectory);
        var temp = paths.DaemonFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(temp, paths.DaemonFile, overwrite: true);
    }

    public static void Delete(AppPaths paths, int? onlyForPid = null)
    {
        try
        {
            if (onlyForPid is not null && Read(paths) is { } current && current.Pid != onlyForPid)
            {
                return;
            }

            File.Delete(paths.DaemonFile);
        }
        catch (IOException)
        {
        }
    }

    public bool ProcessAlive()
    {
        try
        {
            using var process = Process.GetProcessById(Pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>The URL people open; 0.0.0.0 binds are shown with the host name.</summary>
    [JsonIgnore]
    public string BrowserUrl => Bind is "0.0.0.0" or "::" or "*" or "+" ? $"http://{Environment.MachineName.ToLowerInvariant()}:{Port}/" : Url;
}

public static class AppVersion
{
    public static string Full =>
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    /// <summary>The SemVer from MinVer without build metadata.</summary>
    public static string Short
    {
        get
        {
            var full = Full;
            var plus = full.IndexOf('+', StringComparison.Ordinal);
            return plus < 0 ? full : full[..plus];
        }
    }
}

/// <summary>Talks to a running daemon over its local HTTP API.</summary>
public sealed class DaemonClient : IDisposable
{
    private readonly HttpClient _http;

    public DaemonClient(DaemonInfo info, TimeSpan? timeout = null)
    {
        Info = info;
        var url = info.Url.Replace("0.0.0.0", "127.0.0.1", StringComparison.Ordinal);
        _http = new HttpClient { BaseAddress = new Uri(url), Timeout = timeout ?? TimeSpan.FromSeconds(10) };
        _http.DefaultRequestHeaders.Add(Api.TokenHeader, info.Token);
    }

    public DaemonInfo Info { get; }

    /// <summary>Returns the running daemon, or null when none answers.</summary>
    public static async Task<DaemonClient?> ConnectAsync(AppPaths paths, CancellationToken cancellationToken)
    {
        var info = DaemonInfo.Read(paths);
        if (info is null)
        {
            return null;
        }

        var client = new DaemonClient(info, TimeSpan.FromSeconds(3));
        if (await client.IsHealthyAsync(cancellationToken))
        {
            client.Dispose();
            return new DaemonClient(info);
        }

        client.Dispose();
        if (!info.ProcessAlive())
        {
            DaemonInfo.Delete(paths);
        }

        return null;
    }

    public async Task<bool> IsHealthyAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.GetAsync("api/health", cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) =>
        await _http.GetFromJsonAsync<T>(path, DaemonInfo.Json, cancellationToken);

    public async Task<HttpResponseMessage> PostAsync(string path, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout is not null)
        {
            cts.CancelAfter(timeout.Value);
        }

        using var content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        return await _http.PostAsync(path, content, cts.Token);
    }

    public void Dispose() => _http.Dispose();
}
