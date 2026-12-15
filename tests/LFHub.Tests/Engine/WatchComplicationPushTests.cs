using System.Text.Json.Nodes;
using LFHub.Apns;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: the WidgetKit push that has the watch reload its complication when Nightscout has a new
/// reading, to the token the phone uploads in the lfWatchWidgetPush client setting.
/// </summary>
public class WatchComplicationPushTests
{
    private const string Token = "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789";
    private const string NewToken = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
    private const string AppTopic = "org.example.app.watchkitapp.push-type.widgets";
    private const string WidgetTopic = "org.example.app.watchkitapp.widgets.push-type.widgets";

    private static readonly PushResult Ok = new(true, "200", false, 200);

    private static JsonObject Registration(string token = Token, bool active = true) => new()
    {
        ["token"] = token,
        ["appBundleId"] = "org.example.app.watchkitapp",
        ["widgetBundleId"] = "org.example.app.watchkitapp.widgets",
        ["active"] = active,
    };

    private static FakeStore.Row WatchDevice(EngineHarness h, JsonObject? registration = null) =>
        h.AddDevice(r => r.ClientSettings = new JsonObject { ["lfWatchWidgetPush"] = registration ?? Registration() });

    /// Starts the hub on these readings, the last one now.
    private static async Task StartAsync(EngineHarness h, params int[] sgvs)
    {
        h.Readings(sgvs);
        await h.ReconcileAsync();
        await h.NewDataAsync();
    }

    private static async Task NextReadingAsync(EngineHarness h, int sgv)
    {
        h.NextReading(sgv);
        await h.NewDataAsync();
    }

    [Fact]
    public async Task NewReading_PushesOnceToTheWatchAppTopic()
    {
        var h = new EngineHarness();
        WatchDevice(h);
        await StartAsync(h, 120, 125);
        Assert.Equal([new FakeApns.WidgetPush(Token.ToLowerInvariant(), AppTopic, "10", "sandbox")], h.Apns.Widgets);

        await h.TicksAsync(TimeSpan.FromMinutes(4));
        await h.FromAppAsync();
        Assert.Single(h.Apns.Widgets);

        await NextReadingAsync(h, 130);
        Assert.Equal(2, h.Apns.Widgets.Count);
    }

    [Fact]
    public async Task ReadingOlderThanFiveMinutes_IsNotPushed()
    {
        var h = new EngineHarness();
        WatchDevice(h);
        h.Readings(120, 125);
        h.Advance(TimeSpan.FromMinutes(6));
        await h.ReconcileAsync();
        await h.NewDataAsync();
        Assert.Empty(h.Apns.Widgets);
    }

    [Fact]
    public async Task ReadingsCloserThanFourMinutes_WaitForTheGap()
    {
        var h = new EngineHarness();
        WatchDevice(h);
        h.Reading(120);
        h.Advance(TimeSpan.FromSeconds(270));
        await h.ReconcileAsync();
        await h.NewDataAsync();
        Assert.Single(h.Apns.Widgets);

        // A minute later Nightscout has the next reading, as with a CGM that reads every minute.
        h.Advance(TimeSpan.FromMinutes(1));
        h.Reading(125);
        await h.TickAsync();
        await h.TicksAsync(TimeSpan.FromMinutes(2.5));
        Assert.Single(h.Apns.Widgets);

        h.Advance(TimeSpan.FromSeconds(30));
        await h.TickAsync();
        Assert.Equal(2, h.Apns.Widgets.Count);
    }

    [Fact]
    public async Task TokenNotForTheWatchAppTopic_TriesTheWidgetTopicAndKeepsIt()
    {
        var h = new EngineHarness();
        var device = WatchDevice(h);
        h.Apns.WidgetResult = p => p.Topic == AppTopic ? new PushResult(false, "400 DeviceTokenNotForTopic", true, 400) : Ok;
        await StartAsync(h, 120, 125);
        Assert.Equal([AppTopic, WidgetTopic], h.Apns.Widgets.Select(p => p.Topic));

        await NextReadingAsync(h, 130);
        Assert.Equal([AppTopic, WidgetTopic, WidgetTopic], h.Apns.Widgets.Select(p => p.Topic));
        Assert.Equal([$"Information: Watch complication pushes for {device.Id} go to {WidgetTopic}"],
            h.Logs.Logger.Lines.Where(l => l.Contains("Watch complication", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task EveryTopicRefused_TriesThePhoneAppTopicThenWaits()
    {
        var h = new EngineHarness();
        WatchDevice(h);
        h.Apns.WidgetResult = _ => new PushResult(false, "400 DeviceTokenNotForTopic", true, 400);
        await StartAsync(h, 120, 125);
        Assert.Equal([AppTopic, WidgetTopic, "org.example.app.push-type.widgets"], h.Apns.Widgets.Select(p => p.Topic));

        await NextReadingAsync(h, 130);
        await NextReadingAsync(h, 135);
        Assert.Equal(3, h.Apns.Widgets.Count);
        Assert.Single(h.Logs.Logger.Lines, l => l.Contains("refused for every topic", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BadPriority_SendsAtPriorityFiveFromThenOn()
    {
        var h = new EngineHarness();
        WatchDevice(h);
        h.Apns.WidgetResult = p => p.Priority == "10" ? new PushResult(false, "400 BadPriority", false, 400) : Ok;
        await StartAsync(h, 120, 125);
        await NextReadingAsync(h, 130);
        Assert.Equal(["10", "5", "5"], h.Apns.Widgets.Select(p => p.Priority));
    }

    [Fact]
    public async Task GoneToken_IsNotPushedAgainUntilTheWatchSendsANewOne()
    {
        var h = new EngineHarness();
        var device = WatchDevice(h);
        h.Apns.WidgetResult = _ => new PushResult(false, "410 Unregistered", true, 410);
        await StartAsync(h, 120, 125);
        await NextReadingAsync(h, 130);
        await NextReadingAsync(h, 135);
        Assert.Single(h.Apns.Widgets);
        Assert.Single(h.Logs.Logger.Lines, l => l.Contains("Watch complication token", StringComparison.Ordinal));
        // The phone's own pushes are not marked as failing.
        Assert.Null(device.PushFailingSince);

        h.Apns.WidgetResult = null;
        device.ClientSettings = new JsonObject { ["lfWatchWidgetPush"] = Registration(NewToken) };
        await NextReadingAsync(h, 140);
        Assert.Equal(2, h.Apns.Widgets.Count);
        Assert.Equal(NewToken.ToLowerInvariant(), h.Apns.Widgets[^1].Token);
    }

    [Theory]
    [InlineData(false, Token)]
    [InlineData(true, "not a token")]
    [InlineData(true, "ABCDEF")]
    public async Task InactiveOrUnreadableRegistration_IsNotPushed(bool active, string token)
    {
        var h = new EngineHarness();
        WatchDevice(h, Registration(token, active));
        await StartAsync(h, 120, 125);
        Assert.Empty(h.Apns.Widgets);
    }

    [Fact]
    public async Task SameTokenOnTwoDevices_IsPushedOncePerReading()
    {
        // The phone that still relays its watch's token, and the watch that sends its own.
        var h = new EngineHarness();
        WatchDevice(h);
        WatchDevice(h);
        await StartAsync(h, 120, 125);
        Assert.Single(h.Apns.Widgets);

        await NextReadingAsync(h, 130);
        Assert.Equal(2, h.Apns.Widgets.Count);
    }

    [Fact]
    public async Task NoRegistration_IsNotPushed()
    {
        var h = new EngineHarness();
        h.AddDevice();
        await StartAsync(h, 120, 125);
        Assert.Empty(h.Apns.Widgets);
    }
}
