using System.Globalization;

namespace LFHub.Tests.Apns;

public sealed partial class ApnsClientTests
{
    /// Fork: the WidgetKit push that has the watch reload its complication.
    [Fact]
    public async Task WidgetsPush_CarriesAppleHeadersAndContentChanged()
    {
        const string topic = "org.example.app.watchkitapp.push-type.widgets";
        var result = await _client.SendWidgetsAsync(Config(), "c0ffee", topic, "10", Ct);
        Assert.True(result.Delivered);

        var request = Assert.Single(_server.Requests);
        Assert.Equal("https://api.sandbox.push.apple.com/3/device/c0ffee", request.Uri.ToString());
        Assert.Equal(topic, request.Headers["apns-topic"]);
        Assert.Equal("widgets", request.Headers["apns-push-type"]);
        Assert.Equal("10", request.Headers["apns-priority"]);
        Assert.Equal(Start.AddMinutes(5).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            request.Headers["apns-expiration"]);
        Assert.Equal("""{"aps":{"content-changed":true}}""", request.Body);
    }
}
