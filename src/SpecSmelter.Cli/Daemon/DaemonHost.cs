using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SpecSmelter.Core.Checks;
using SpecSmelter.Core.Configuration;
using SpecSmelter.Core.Engine;
using SpecSmelter.Core.Infrastructure;
using SpecSmelter.Core.Runners;
using SpecSmelter.Core.Storage;

namespace SpecSmelter.Cli.Daemon;

/// <summary>The daemon: factory loop, HTTP API and dashboard in one process.</summary>
public static class DaemonHost
{
    public static async Task<int> RunAsync(AppPaths paths, FactoryConfig config, bool detached, CancellationToken cancellationToken)
    {
        paths.EnsureDirectories();

        // Detached: survive the terminal closing even where setsid was not available.
        using var hangup = detached && !OperatingSystem.IsWindows()
            ? PosixSignalRegistration.Create(PosixSignal.SIGHUP, context => context.Cancel = true)
            : null;

        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        var bind = config.Server.Bind;
        var listenHost = bind is "localhost" ? "127.0.0.1" : bind;
        var url = $"http://{(listenHost.Contains(':', StringComparison.Ordinal) ? $"[{listenHost}]" : listenHost)}:{config.Server.Port}/";

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = paths.StateDirectory,
            EnvironmentName = "Production",
        });
        builder.WebHost.UseUrls(url);

        // The .NET container images set ASPNETCORE_HTTP_PORTS. Only server.bind and server.port count here;
        // without this, every start logs a warning that they win.
        builder.WebHost.UseSetting(WebHostDefaults.HttpPortsKey, "");
        builder.WebHost.UseSetting(WebHostDefaults.HttpsPortsKey, "");
        builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);

        builder.Logging.ClearProviders();
        var fileLog = new FileLoggerProvider(paths.LogFile);
        builder.Logging.AddProvider(fileLog);
        if (!detached)
        {
            AddConsole(builder.Logging);
        }

        var level = LoggingOptions.EffectiveLevel(config.Logging, Environment.GetEnvironmentVariable);
        var minimum = level switch { "debug" => LogLevel.Debug, "warn" => LogLevel.Warning, _ => LogLevel.Information };
        builder.Logging.SetMinimumLevel(minimum);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.Hosting", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.Extensions", LogLevel.Warning);
        builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);

        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        });

        // The host builds its own loggers later; these write to the same places.
        using var loggers = LoggerFactory.Create(logging =>
        {
            logging.SetMinimumLevel(minimum);
            logging.AddProvider(fileLog);
            if (!detached)
            {
                AddConsole(logging);
            }
        });
        var log = loggers.CreateLogger("Factory");
        IProcessRunner processes = new LoggingProcessRunner(ProcessRunner.Instance, loggers.CreateLogger("Command"));
        var git = new Git(processes);
        var store = new RunStore(paths.DatabaseFile);
        var bus = new EventBus();
        var time = TimeProvider.System;
        var http = new HttpClient(new LoggingHttpHandler(new HttpClientHandler(), loggers.CreateLogger("Request"))) { Timeout = TimeSpan.FromSeconds(60) };
        var credentials = new CredentialProvider(config.Credentials, processes, time);
        IRunner runner = config.Runner.Kind == RunnerKinds.Headless
            ? new HeadlessRunner(processes, git, config.Credentials.SecretVariables)
            : new T3CodeRunner(config.Runner.T3, processes, config.Server);
        var updates = File.Exists(paths.ConfigFile)
            ? new ProjectUpdates(await File.ReadAllTextAsync(paths.ConfigFile, cancellationToken), paths, new GitProjectFiles(git), http, credentials)
            : null;
        var projects = config.Projects.Select(p => ProjectContext.Create(p, config, http, credentials)).ToList();

        builder.Services.AddSingleton(paths);
        builder.Services.AddSingleton(config);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(bus);
        builder.Services.AddSingleton(time);
        builder.Services.AddSingleton(processes);
        builder.Services.AddSingleton<ICredentialProvider>(credentials);
        builder.Services.AddSingleton(new DaemonState(token, bind, config.Server.PublicHost, runner as T3CodeRunner));
        builder.Services.AddSingleton(new FactoryEngine(
            config,
            paths,
            store,
            runner,
            new ScriptGate(processes, config.Factory, config.Credentials.SecretVariables),
            git,
            bus,
            log,
            time,
            projects,
            updates));
        builder.Services.AddSingleton(new PrerequisiteChecker(processes, credentials, http));
        builder.Services.AddSingleton<ChecksCache>();
        builder.Services.AddHostedService<FactoryWorker>();
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(15));

        await using var app = builder.Build();
        Api.Map(app);

        var lifetime = app.Lifetime;
        lifetime.ApplicationStarted.Register(() =>
        {
            new DaemonInfo(Environment.ProcessId, url, bind, config.Server.Port, token, Program.StartedAt, AppVersion.Short, paths.ConfigFile).Write(paths);
            app.Logger.LogInformation("SpecSmelter {Version} listens on {Url} (pid {Pid}).", AppVersion.Short, url, Environment.ProcessId);
        });
        lifetime.ApplicationStopping.Register(() =>
        {
            DaemonInfo.Delete(paths, Environment.ProcessId);
            app.Logger.LogInformation("SpecSmelter stops.");
        });

        LogSetup(log, paths, config, level);
        try
        {
            await app.RunAsync(cancellationToken);
        }
        catch (IOException ex)
        {
            app.Logger.LogError(ex, "Cannot listen on {Url}", url);
            return 1;
        }
        finally
        {
            DaemonInfo.Delete(paths, Environment.ProcessId);
            http.Dispose();
        }

        return 0;
    }

    private static void AddConsole(ILoggingBuilder logging) => logging.AddSimpleConsole(o =>
    {
        o.SingleLine = true;
        o.TimestampFormat = "HH:mm:ss ";
    });

    /// <summary>With what the factory started: the first question when something is not as expected.</summary>
    private static void LogSetup(ILogger log, AppPaths paths, FactoryConfig config, string level)
    {
        log.LogInformation("Config {Config}, log {Log} (level {Level})", paths.ConfigFile, paths.LogFile, level);
        if (!LoggingOptions.IsKnown(level))
        {
            log.LogWarning("{Variable} is '{Level}'; use debug, info or warn. Info applies.", LoggingOptions.LevelVariable, LogText.Line(level));
        }

        log.LogInformation("Runner {Runner}, {Implement} implements, {Review} reviews, up to {Runs} run(s) at once, poll every {Seconds} s{Shadow}",
            config.Runner.Kind, config.Agents.Implement.Harness, config.Agents.Review.Harness, config.Factory.MaxParallelRuns, config.Factory.PollIntervalSeconds,
            config.Factory.ShadowMode ? ", shadow mode" : "");
        foreach (var project in config.Projects)
        {
            log.LogInformation("Project {Project}: {Repository}, branch {Branch}, clone {Clone}, {Gates} gate(s), settings from {Source}",
                project.Name, project.Repository.Name, project.Repository.BaseBranch, project.Repository.LocalPath, project.Gates.Count, project.SettingsSource ?? "the machine config");
            if ((project.SettingsError ?? project.SettingsWarning) is { } note)
            {
                log.LogWarning("Project {Project}: {Note}", project.Name, LogText.Line(note));
            }
        }
    }
}

/// <summary>Runs the factory loop for the lifetime of the host.</summary>
public sealed class FactoryWorker(FactoryEngine engine) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => engine.RunLoopAsync(stoppingToken);
}
