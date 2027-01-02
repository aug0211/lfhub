using LFHub.Api;
using LFHub.Apns;
using LFHub.Db;
using LFHub.Engine;
using LFHub.Engine.State;
using Npgsql;
using System.Reflection;
using System.Runtime.InteropServices;

var builder = WebApplication.CreateSlimBuilder(args);
var logBuffer = new HubLogBuffer();
builder.Logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
});
builder.Logging.AddProvider(logBuffer);

string Required(string name) => builder.Configuration[name] is { Length: > 0 } v
    ? v
    : throw new InvalidOperationException($"{name} is required");

var dataSource = new NpgsqlDataSourceBuilder(Required("DatabaseConnectionstring")).Build();
var box = new SecretBox(Required("LFHUB_MASTER_KEY"));
var allowPrivateSources = string.Equals(builder.Configuration["LFHUB_ALLOW_PRIVATE_NIGHTSCOUT"], "true",
    StringComparison.OrdinalIgnoreCase);
// Fork: repeating alarms alert once per new reading.
var alertPerReading = string.Equals(builder.Configuration["LFHUB_ALERT_PER_READING"], "true",
    StringComparison.OrdinalIgnoreCase);
// Fork: with Dexcom Share and Nightscout, the newer of their readings is used.
var newestReading = string.Equals(builder.Configuration["LFHUB_NEWEST_READING"], "true",
    StringComparison.OrdinalIgnoreCase);
// Fork: with Dexcom Share and Nightscout, BG comes from Nightscout first, Share as its fallback;
// "false" turns this off.
var nightscoutFirst = !string.Equals(builder.Configuration["LFHUB_NIGHTSCOUT_FIRST"], "false",
    StringComparison.OrdinalIgnoreCase);
// Fork: while a reading is due, the hub asks Nightscout for it instead of waiting for the socket;
// "false" turns this off.
var probeReadings = !string.Equals(builder.Configuration["LFHUB_PROBE_READINGS"], "false",
    StringComparison.OrdinalIgnoreCase);

builder.Services.AddResponseCompression(o =>
{
    o.EnableForHttps = true;
    o.MimeTypes = ["application/json"];
});
builder.Services.AddHubJson();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => new HubStore(dataSource, box, sp.GetRequiredService<ILogger<HubStore>>()));
builder.Services.AddSingleton<IHubStore>(sp => sp.GetRequiredService<HubStore>());
builder.Services.AddSingleton(logBuffer);
builder.Services.AddSingleton<ApnsClient>();
builder.Services.AddSingleton<IApnsClient>(sp => sp.GetRequiredService<ApnsClient>());
builder.Services.AddSingleton(sp => new HubEngine(sp.GetRequiredService<IHubStore>(),
    sp.GetRequiredService<IApnsClient>(), sp.GetRequiredService<ILoggerFactory>(), sp.GetRequiredService<TimeProvider>())
{
    AllowPrivateSources = allowPrivateSources,
    AlertPerReading = alertPerReading,
    NewestReading = newestReading,
    NightscoutFirst = nightscoutFirst,
    ProbeReadings = probeReadings,
});
builder.Services.AddHostedService(sp => sp.GetRequiredService<HubEngine>());

var app = builder.Build();
app.Logger.LogInformation("LF Hub {Version} starting on {Runtime}, {Os} {Arch}{Container}",
    typeof(HubApi).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown",
    RuntimeInformation.FrameworkDescription, RuntimeInformation.OSDescription, RuntimeInformation.OSArchitecture,
    Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true" ? ", in a container" : "");
app.Services.GetRequiredService<HubStore>().Migrate();
if (!TimeZoneInfo.TryFindSystemTimeZoneById("America/New_York", out _))
    app.Logger.LogInformation("The host has no IANA time zone database; time zones come from the bundled tzdb {Version}",
        TimeZones.BundledVersion);
app.UseResponseCompression();
HubApi.Map(app, Required("LFHUB_SETUP_TOKEN"),
    builder.Configuration["LFHUB_STATUS_KEY"] is { Length: > 0 } statusKey ? statusKey : null, allowPrivateSources);
// Fork: a development build of LoopFollow from its GitHub build, installed from a link (DevBuild).
DevBuild.Map(app, builder.Configuration["LFHUB_DEVBUILD_TOKEN"], builder.Configuration["LFHUB_DEVBUILD_LINK"],
    vault: new DevBuildVault(dataSource));
app.Run();
