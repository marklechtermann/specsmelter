using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SpecSmelter.Core.Checks;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Engine;
using SpecSmelter.Core.Infrastructure;
using SpecSmelter.Core.Runners;
using SpecSmelter.Core.Storage;

namespace SpecSmelter.Cli.Daemon;

/// <summary>Runtime facts of the daemon process that the API needs.</summary>
public sealed class DaemonState(string token, string bind, string publicHost, T3CodeRunner? t3)
{
    public string Token { get; } = token;

    public string Bind { get; } = bind;

    public string PublicHost { get; } = publicHost.Trim('[', ']');

    /// <summary>Null when the agents do not run in T3 Code.</summary>
    public T3CodeRunner? T3 { get; } = t3;

    public bool IsLoopbackOnly => Bind is "127.0.0.1" or "localhost" or "::1";
}

/// <summary>
/// The HTTP API and the dashboard. Reads are open on the bound interface; every action needs the
/// control token from <c>daemon.json</c>. On a loopback bind, requests must name a loopback host or
/// <c>server.publicHost</c>, which blocks DNS rebinding from web pages.
/// </summary>
public static class Api
{
    public const string TokenHeader = "X-SpecSmelter-Token";

    private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".json"] = "application/json",
        [".png"] = "image/png",
    };

    // One line per event: an SSE 'data:' field ends at the first newline.
    private static readonly JsonSerializerOptions SseJson = new(DaemonInfo.Json) { WriteIndented = false };

    public static void Map(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            var state = context.RequestServices.GetRequiredService<DaemonState>();
            if (state.IsLoopbackOnly && !IsLoopbackHost(context.Request.Host.Host) && !IsPublicHost(context, state))
            {
                context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                await context.Response.WriteAsync("Host not allowed.");
                return;
            }

            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Content-Security-Policy"] =
                "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            await next();
        });

        var api = app.MapGroup("/api");

        api.MapGet("/health", () => new HealthDto("ok", AppVersion.Short, Environment.ProcessId, Program.StartedAt));

        // Same-origin only: browsers do not let other sites read this response. On a network bind
        // only clients on this machine get the token; everyone else sees a read-only dashboard.
        api.MapGet("/session", (HttpContext context, DaemonState state) =>
        {
            var remote = context.Connection.RemoteIpAddress;
            // Who came in through a proxy on this machine by its public name is not on this machine.
            var local = (remote is null || IPAddress.IsLoopback(remote)) && IsLoopbackHost(context.Request.Host.Host);
            return Results.Json(new { token = local ? state.Token : null, readOnly = !local });
        });

        api.MapGet("/status", (FactoryEngine engine, RunStore store, AppPaths paths, TimeProvider time) =>
            DtoMapper.Status(engine, store, paths, time));

        api.MapGet("/runs", (RunStore store, string? scope, int? limit) =>
            scope == "open" ? store.OpenRuns() : store.Recent(Math.Clamp(limit ?? 50, 1, 500)));

        api.MapGet("/runs/{id}", (string id, RunStore store, AppPaths paths) =>
        {
            var run = store.Get(id);
            if (run is null)
            {
                return Results.NotFound();
            }

            var directory = paths.RunDirectory(id);
            var logs = Directory.Exists(directory)
                ? Directory.GetFiles(directory).Select(Path.GetFileName).Where(n => n is not null).Select(n => n!).Order(StringComparer.Ordinal).ToList()
                : [];
            return Results.Json(new RunDetailDto(run, store.Events(id), logs), DaemonInfo.Json);
        });

        api.MapGet("/runs/{id}/files/{file}", (string id, string file, RunStore store, AppPaths paths) =>
        {
            if (store.Get(id) is null || file.Contains("..", StringComparison.Ordinal) || file.IndexOfAny(['/', '\\']) >= 0)
            {
                return Results.NotFound();
            }

            var path = Path.Combine(paths.RunDirectory(id), file);
            if (!File.Exists(path))
            {
                return Results.NotFound();
            }

            var text = ReadTail(path, 256 * 1024);
            return Results.Text(text, "text/plain; charset=utf-8");
        });

        api.MapGet("/metrics", (RunStore store, TimeProvider time, int? days) =>
            FactoryMetrics.Compute(store.Since(time.GetUtcNow().AddDays(-Math.Clamp(days ?? 30, 1, 3650)))));

        api.MapGet("/checks", async (ChecksCache cache, bool? refresh, CancellationToken ct) =>
            Results.Json(await cache.GetAsync(refresh == true, ct), DaemonInfo.Json));

        api.MapGet("/config", (FactoryEngine engine) =>
            Results.Text(ConfigLoader.Serialize(engine.Config), "text/yaml; charset=utf-8"));

        api.MapGet("/events", async (HttpContext context, EventBus bus, IHostApplicationLifetime lifetime, CancellationToken requestAborted) =>
        {
            // End the stream on shutdown too, or an open dashboard holds 'down' until the host timeout.
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, lifetime.ApplicationStopping);
            var ct = linked.Token;
            context.Response.Headers.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            using var subscription = bus.Subscribe(backlog: 80);
            try
            {
                foreach (var e in subscription.Backlog)
                {
                    await WriteEventAsync(context, e, ct);
                }

                await context.Response.Body.FlushAsync(ct);
                while (!ct.IsCancellationRequested)
                {
                    bool more;
                    using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        wait.CancelAfter(TimeSpan.FromSeconds(20));
                        try
                        {
                            more = await subscription.Reader.WaitToReadAsync(wait.Token);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            await context.Response.WriteAsync(": ping\n\n", ct);
                            await context.Response.Body.FlushAsync(ct);
                            continue;
                        }
                    }

                    if (!more)
                    {
                        break;
                    }

                    while (subscription.Reader.TryRead(out var e))
                    {
                        await WriteEventAsync(context, e, ct);
                    }

                    await context.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException)
            {
                // Client left or the factory is stopping.
            }
        });

        var actions = api.MapGroup("").AddEndpointFilter(async (context, next) =>
        {
            var state = context.HttpContext.RequestServices.GetRequiredService<DaemonState>();
            var given = context.HttpContext.Request.Headers[TokenHeader].ToString();
            if (!FixedTimeEquals(given, state.Token))
            {
                return Results.Json(new ActionDto(false, "Missing or wrong control token."), statusCode: (int)HttpStatusCode.Unauthorized);
            }

            return await next(context);
        });

        actions.MapPost("/poll", (FactoryEngine engine) =>
        {
            // Asked before the wake: afterwards it may be the round that this click starts.
            var working = engine.IsWorking;
            engine.Wake(forcePoll: true);
            return new ActionDto(true, working ? "SpecSmelter is at work. It polls again right after this round." : "Polling the trackers now.");
        });

        actions.MapPost("/pause", (FactoryEngine engine) =>
        {
            engine.Pause();
            return new ActionDto(true, "Dispatching paused. Running runs continue.");
        });

        actions.MapPost("/resume", (FactoryEngine engine) =>
        {
            engine.Resume();
            return new ActionDto(true, "Dispatching resumed.");
        });

        actions.MapPost("/lanes/{project}/resume", (string project, FactoryEngine engine) =>
            engine.ResumeLane(project)
                ? Results.Json(new ActionDto(true, $"Project {project} resumed."))
                : Results.Json(new ActionDto(false, $"Unknown project {project}."), statusCode: 404));

        actions.MapPost("/runs/{id}/cancel", async (string id, string? reason, FactoryEngine engine, CancellationToken ct) =>
            await engine.CancelRunAsync(id, reason ?? "cancelled by a person", ct)
                ? Results.Json(new ActionDto(true, $"Run {id} cancelled."))
                : Results.Json(new ActionDto(false, $"Run {id} is not open."), statusCode: 404));

        actions.MapPost("/shutdown", (IHostApplicationLifetime lifetime) =>
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(200);
                lifetime.StopApplication();
            });
            return new ActionDto(true, "SpecSmelter is shutting down.");
        });

        // Every click gets a new token, so a browser lands in T3 Code signed in.
        app.MapGet(T3CodeRunner.SignInPath, (HttpContext context, DaemonState state, CancellationToken ct) => SignInToT3Async(context, state, "/", ct));
        app.MapGet(T3CodeRunner.SignInPath + "/threads/{environment}/{thread}", (string environment, string thread, HttpContext context, DaemonState state, CancellationToken ct) =>
            SignInToT3Async(context, state, $"/threads/{Uri.EscapeDataString(environment)}/{Uri.EscapeDataString(thread)}", ct));

        // Dashboard
        app.MapGet("/", () => Embedded("index.html"));
        app.MapGet("/{file}", (string file) => Embedded(file));
    }

    private static async Task<IResult> SignInToT3Async(HttpContext context, DaemonState state, string path, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (state.T3 is null)
        {
            return Results.Text("The agents of this factory do not run in T3 Code (runner.kind in the config).", statusCode: (int)HttpStatusCode.NotFound);
        }

        // Only a page that a person opens gets a token, not an image or a script of another page.
        var destination = context.Request.Headers["Sec-Fetch-Dest"].ToString();
        if (destination is not ("" or "document"))
        {
            return Results.Text("Open this address as a page.", statusCode: (int)HttpStatusCode.Forbidden);
        }

        try
        {
            return Results.Redirect(await state.T3.SignInLinkAsync(path, cancellationToken));
        }
        catch (Exception ex) when (ex is RunnerException or System.ComponentModel.Win32Exception or IOException)
        {
            return Results.Text($"T3 Code gave no link to sign in. Is it running on the factory's machine?\n\n{ex.Message}", statusCode: (int)HttpStatusCode.BadGateway);
        }
    }

    private static bool IsPublicHost(HttpContext context, DaemonState state) =>
        string.Equals(context.Request.Host.Host.Trim('[', ']'), state.PublicHost, StringComparison.OrdinalIgnoreCase);

    private static bool IsLoopbackHost(string host) =>
        host is "localhost" or "127.0.0.1" or "[::1]" or "::1" || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

    private static IResult Embedded(string file)
    {
        if (file.Contains("..", StringComparison.Ordinal))
        {
            return Results.NotFound();
        }

        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("web/" + file);
        if (stream is null)
        {
            return Results.NotFound();
        }

        var type = ContentTypes.GetValueOrDefault(Path.GetExtension(file), "application/octet-stream");
        return Results.Stream(stream, type);
    }

    private static async Task WriteEventAsync(HttpContext context, FactoryEvent e, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(e, SseJson);
        await context.Response.WriteAsync($"data: {json}\n\n", ct);
    }

    private static bool FixedTimeEquals(string given, string expected)
    {
        var a = Encoding.UTF8.GetBytes(given);
        var b = Encoding.UTF8.GetBytes(expected);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string ReadTail(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > maxBytes)
        {
            stream.Seek(-maxBytes, SeekOrigin.End);
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = reader.ReadToEnd();
        return stream.Length > maxBytes ? "[... earlier output cut]\n" + text : text;
    }
}

/// <summary>Runs the prerequisite checks at most once a minute for the dashboard.</summary>
public sealed class ChecksCache(PrerequisiteChecker checker, FactoryEngine engine, AppPaths paths, TimeProvider time)
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private ChecksDto? _cached;

    public async Task<ChecksDto> GetAsync(bool refresh, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (!refresh && _cached is not null && time.GetUtcNow() - _cached.CheckedAt < TimeSpan.FromMinutes(1))
            {
                return _cached;
            }

            var results = await checker.RunAsync(engine.Config, paths, daemonRunning: true, cancellationToken);
            _cached = new ChecksDto(time.GetUtcNow(), !results.Any(r => r.Blocks), results);
            return _cached;
        }
        finally
        {
            _lock.Release();
        }
    }
}
