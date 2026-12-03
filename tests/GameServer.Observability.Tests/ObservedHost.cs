using System.Diagnostics;
using GameServer.Actors;
using GameServer.Modules.Gm;
using GameServer.Platform.Observability;
using GameServer.Platform.Web.Hosting;
using GameServer.Platform.Web.Routing;
using GameServer.Routing;
using GameServer.Tests.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace GameServer.Observability.Tests;

/// <summary>
/// Full SampleGame host + GM + observability, logging into a private temp directory. Without a directory from the caller the host
/// owns one and deletes it on dispose; a test that reads the files after the host stopped passes its own
/// <see cref="TempLogDirectory"/>.
/// </summary>
public sealed class ObservedHost : IAsyncDisposable
{
    public const string ProbeRoute = "/v1/test/log-probe";

    /// <summary>The log probe is a host endpoint: declared by the test host (BC-1) and allowlisted as Public (SEC-09).</summary>
    public static RouteDeclaration Probe { get; } = RouteDeclaration.Get("test.log_probe", ProbeRoute, SecurityProfile.Public, RouteSurface.Host);
    public const string Pepper = "pepper-SECRET-9f3a71";
    public const string StaffPassword = "staff-PASSWORD-77e1";

    /// <summary>
    /// How long a test waits for telemetry recorded after the response reached the client: ASP.NET Core stops the server
    /// request activity and records <c>http.server.request.duration</c> once the response is complete (021 review r2).
    /// </summary>
    private static readonly TimeSpan CaptureWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan CapturePoll = TimeSpan.FromMilliseconds(20);

    private readonly TempLogDirectory? _ownedLogDirectory;
    private readonly TelemetryCapture<Activity> _activities;
    private readonly TelemetryCapture<MetricSnapshot> _metrics;

    private ObservedHost(
        TestHost host, string logDirectory, TempLogDirectory? ownedLogDirectory, TelemetryCapture<Activity> activities, TelemetryCapture<MetricSnapshot> metrics)
    {
        Host = host;
        LogDirectory = logDirectory;
        _ownedLogDirectory = ownedLogDirectory;
        _activities = activities;
        _metrics = metrics;
    }

    public TestHost Host { get; }

    public string LogDirectory { get; }

    /// <summary>The spans exported so far (a snapshot).</summary>
    public IReadOnlyList<Activity> Activities => _activities.Snapshot();

    /// <summary>The metric snapshots exported so far (a snapshot).</summary>
    public IReadOnlyList<MetricSnapshot> Metrics => _metrics.Snapshot();

    /// <summary>The exported spans once one matches <paramref name="match"/>, or after <see cref="CaptureWait"/> (the caller asserts).</summary>
    public async Task<IReadOnlyList<Activity>> ActivitiesOnceAsync(Func<Activity, bool> match)
    {
        var waited = Stopwatch.StartNew();
        var activities = _activities.Snapshot();
        while (!activities.Any(match) && waited.Elapsed < CaptureWait)
        {
            await Task.Delay(CapturePoll);
            activities = _activities.Snapshot();
        }

        return activities;
    }

    /// <summary>
    /// Flushes the meter provider until every metric in <paramref name="names"/> was exported, or for <see cref="CaptureWait"/>,
    /// and returns the exported snapshots (the caller asserts).
    /// </summary>
    public async Task<IReadOnlyList<MetricSnapshot>> FlushMetricsAsync(IReadOnlyCollection<string> names)
    {
        var provider = Host.Services.GetRequiredService<MeterProvider>();
        var waited = Stopwatch.StartNew();
        while (true)
        {
            if (!provider.ForceFlush())
            {
                throw new InvalidOperationException("ObservedHost: the meter provider did not flush; the exported metrics would be incomplete.");
            }

            var metrics = _metrics.Snapshot();
            if (names.All(name => metrics.Any(m => m.Name == name)) || waited.Elapsed >= CaptureWait)
            {
                return metrics;
            }

            await Task.Delay(CapturePoll);
        }
    }

    public static async Task<ObservedHost> StartAsync(
        string? logDirectory = null,
        Action<Dictionary<string, string?>>? settings = null,
        Action<WebApplication>? beforeUseGameServer = null,
        Action<GameServerBuilder>? extra = null,
        Action<IServiceCollection>? services = null)
    {
        var owned = logDirectory is null ? new TempLogDirectory() : null;
        logDirectory ??= owned!.Path;
        var activities = new TelemetryCapture<Activity>();
        var metrics = new TelemetryCapture<MetricSnapshot>();
        TestHost host;
        try
        {
            host = await StartHostAsync(logDirectory, settings, beforeUseGameServer, activities, metrics, extra, services);
        }
        catch
        {
            owned?.Dispose();
            throw;
        }

        return new ObservedHost(host, logDirectory, owned, activities, metrics);
    }

    private static Task<TestHost> StartHostAsync(
        string logDirectory,
        Action<Dictionary<string, string?>>? settings,
        Action<WebApplication>? beforeUseGameServer,
        TelemetryCapture<Activity> activities,
        TelemetryCapture<MetricSnapshot> metrics,
        Action<GameServerBuilder>? extra,
        Action<IServiceCollection>? services) =>
        SampleTestHost.StartAsync(
            b =>
            {
                GameHttp.FullGame(b.AddModule<GmModule>());
                b.AddObservability();
                b.DeclareRoutes(Probe);
                extra?.Invoke(b);
            },
            values =>
            {
                values["Observability:InstanceId"] = "it-1";
                values["Observability:ReadyCacheMilliseconds"] = "0";
                values["Observability:Logging:Directory"] = logDirectory;
                values["Observability:Logging:MinimumLevel"] = "Debug";
                values["Identity:GuestPepper"] = Pepper;
                values["Gm:Bootstrap:Staff:0:StaffId"] = "admin";
                values["Gm:Bootstrap:Staff:0:Password"] = StaffPassword;
                values["Gm:Bootstrap:Staff:0:Roles:0"] = "Administrator";
                values["GameServer:PublicEndpointAllowlist:0"] = "/v1/time";
                values["GameServer:PublicEndpointAllowlist:1"] = ProbeRoute;
                settings?.Invoke(values);
            },
            beforeUseGameServer: app =>
            {
                app.MapDeclared(Probe, (ILogger<ObservedHost> logger, string? value) =>
                    {
                        // Sensitive-looking property names must be masked by the redactor (LOG-05).
                        logger.LogInformation(
                            "Probe {ProbeValue} {SessionToken} {Password} {@Detail}",
                            value,
                            "token-should-not-appear",
                            "password-should-not-appear",
                            new { ClientSecret = "nested-secret-should-not-appear", Visible = "ok" });
                        return Results.Text(value ?? string.Empty);
                    })
                    .AsPublicEndpoint(protobuf: false);
                beforeUseGameServer?.Invoke(app);
            },
            services: s =>
            {
                s.ConfigureOpenTelemetryTracerProvider(t => t.AddInMemoryExporter(activities));
                s.ConfigureOpenTelemetryMeterProvider(m => m.AddInMemoryExporter(metrics));
                services?.Invoke(s);
            });

    /// <summary>Every line of every log file (call after disposing the host so the queue is flushed).</summary>
    public static string ReadAllLogs(string directory) =>
        Directory.Exists(directory)
            ? string.Join('\n', Directory.GetFiles(directory).Order(StringComparer.Ordinal).Select(ReadShared))
            : string.Empty;

    public static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public async ValueTask DisposeAsync()
    {
        await Host.DisposeAsync();
        _ownedLogDirectory?.Dispose();
    }
}
