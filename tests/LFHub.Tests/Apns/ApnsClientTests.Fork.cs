using System.Globalization;
using System.Text.Json.Nodes;
using LFHub.Apns;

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

    private static readonly Guid PageId = Guid.Parse("0a0b0c0d-0e0f-1011-1213-141516171819");
    private static readonly Guid FromId = Guid.Parse("1a1b1c1d-1e1f-2021-2223-242526272829");
    private static readonly Guid ClipId = Guid.Parse("2a2b2c2d-2e2f-3031-3233-343536373839");
    private const string ClipToken = "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_AbCdE";

    /// Fork: a page from "Dad", with a voice clip of <paramref name="ms"/> when it is given.
    private static PagePush Page(bool toAll, int? ms = null) =>
        new(PageId, FromId, "Dad", toAll, Start.UtcDateTime,
            ms is { } length ? new PageVoice(ClipId, length, ClipToken) : null);

    /// Fork: the page's payload as it went out.
    private async Task<JsonNode> PagePayloadAsync(PagePush page)
    {
        Assert.True((await _client.SendPageAsync(Config(), page, false, Ct)).Delivered);
        var request = Assert.Single(_server.Requests);
        Assert.Equal("alert", request.Headers["apns-push-type"]);
        Assert.Equal(Start.AddMinutes(30).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            request.Headers["apns-expiration"]);
        return JsonNode.Parse(request.Body)!;
    }

    /// Fork: lfPage for a page from "Dad" without a voice clip.
    private static string LfPage(bool toAll)
    {
        var all = toAll ? "true" : "false";
        var at = Start.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return $$"""{"id":"0A0B0C0D-0E0F-1011-1213-141516171819","from":"1A1B1C1D-1E1F-2021-2223-242526272829","fromName":"Dad","all":{{all}},"at":{{at}}}""";
    }

    /// Fork: a page without a voice clip is as it was before pages could carry one.
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "Paged everyone")]
    public async Task PagePush_WithoutVoice_IsUnchanged(bool toAll, string? body)
    {
        var payload = await PagePayloadAsync(Page(toAll));
        Assert.Equal("Dad paged you", payload["aps"]!["alert"]!["title"]!.GetValue<string>());
        Assert.Equal(body, payload["aps"]!["alert"]!["body"]?.GetValue<string>());
        Assert.Equal(LfPage(toAll), payload["lfPage"]!.ToJsonString());
    }

    /// Fork: a page with a voice clip says so, with the clip's length in whole seconds, and names the clip.
    [Theory]
    [InlineData(false, 7400, "Voice message, 7s")]
    [InlineData(true, 7500, "Voice message to everyone, 8s")]
    [InlineData(false, 0, "Voice message, 1s")]
    [InlineData(false, 400, "Voice message, 1s")]
    [InlineData(true, 60000, "Voice message to everyone, 60s")]
    public async Task PagePush_WithVoice_NamesTheClipAndSaysSo(bool toAll, int ms, string body)
    {
        var payload = await PagePayloadAsync(Page(toAll, ms));
        Assert.Equal("Dad paged you", payload["aps"]!["alert"]!["title"]!.GetValue<string>());
        Assert.Equal(body, payload["aps"]!["alert"]!["body"]!.GetValue<string>());
        Assert.Equal("lfhub-page", payload["aps"]!["category"]!.GetValue<string>());
        Assert.Equal(1, payload["aps"]!["mutable-content"]!.GetValue<int>());

        var length = ms.ToString(CultureInfo.InvariantCulture);
        Assert.Equal($$"""{"id":"2A2B2C2D-2E2F-3031-3233-343536373839","ms":{{length}},"token":"{{ClipToken}}"}""",
            payload["lfPage"]!["voice"]!.ToJsonString());
        // The rest of lfPage is as for a page alone.
        var lfPage = payload["lfPage"]!.AsObject();
        lfPage.Remove("voice");
        Assert.Equal(LfPage(toAll), lfPage.ToJsonString());
    }

    /// Fork: a page or its clip, logged or printed, never shows the clip's token.
    [Fact]
    public void PageVoice_PrintsWithoutItsToken()
    {
        var page = Page(false, 1000);
        Assert.DoesNotContain(ClipToken, page.ToString(), StringComparison.Ordinal);
        Assert.Contains(ClipId.ToString(), page.ToString(), StringComparison.Ordinal);
    }

    /// Fork: a page with a short message has it in the title, and carries it in lfPage.
    [Fact]
    public async Task PagePush_WithAShortMessage_PutsItInTheTitle()
    {
        var payload = await PagePayloadAsync(Page(false) with { Text = "take 1 tab" });
        Assert.Equal("Dad: take 1 tab", payload["aps"]!["alert"]!["title"]!.GetValue<string>());
        Assert.Null(payload["aps"]!["alert"]!["body"]);
        Assert.Equal("take 1 tab", payload["lfPage"]!["text"]!.GetValue<string>());
    }

    /// Fork: a message too long for the title is cut there at a word, and is whole in the body,
    /// above what a page without one says.
    [Fact]
    public async Task PagePush_WithALongMessage_CutsTheTitleAndPutsItInTheBody()
    {
        var payload = await PagePayloadAsync(Page(true, 5000) with { Text = "Take 1 tab and check BG" });
        Assert.Equal("Dad: Take 1…", payload["aps"]!["alert"]!["title"]!.GetValue<string>());
        Assert.Equal("Take 1 tab and check BG\nVoice message to everyone, 5s",
            payload["aps"]!["alert"]!["body"]!.GetValue<string>());
    }

    /// Fork: a page's message, logged or printed, is never shown.
    [Fact]
    public void PagePush_PrintsWithoutItsMessage()
    {
        var page = Page(false) with { Text = "take 1 tab" };
        Assert.DoesNotContain("take 1 tab", page.ToString(), StringComparison.Ordinal);
    }
}

/// Fork: the title and body of a page's alert (PageAlertText), which LoopFollow's PagerText mirrors.
public sealed class PageAlertTextTests
{
    [Theory]
    [InlineData("Dad", null, false, null, "Dad paged you", null)]
    [InlineData("Dad", null, true, null, "Dad paged you", "Paged everyone")]
    [InlineData("Dad", null, false, 7, "Dad paged you", "Voice message, 7s")]
    [InlineData("Dad", "take 1 tab", false, null, "Dad: take 1 tab", null)]
    [InlineData("Dad", "take 1 tab", true, null, "Dad: take 1 tab", "Paged everyone")]
    [InlineData("Dad", "Call me", false, 3, "Dad: Call me", "Voice message, 3s")]
    [InlineData("Dad", "Check your BG", false, null, "Dad: Check…", "Check your BG")]
    [InlineData("User", "On my way home", false, null, "User: On my…", "On my way home")]
    [InlineData("Dad", "Supercalifragilistic", false, null, "Dad: Supercali…", "Supercalifragilistic")]
    [InlineData("Mom", "Eat 15 g now", true, null, "Mom: Eat 15 g…", "Eat 15 g now\nPaged everyone")]
    public void Build_SplitsAsLoopFollowShowsIt(string name, string? text, bool toAll, int? voice,
        string title, string? body)
    {
        var alert = PageAlertText.Build(name, text, toAll, voice);
        Assert.Equal(title, alert.Title);
        Assert.Equal(body, alert.Body);
        Assert.True(new System.Globalization.StringInfo(alert.Title).LengthInTextElements <= PageAlertText.TitleLimit
            || text is null);
    }

    /// An emoji is one character, as the watch counts it: 15 here, though 16 in UTF-16.
    [Fact]
    public void Build_CountsAnEmojiAsOne()
    {
        var alert = PageAlertText.Build("Dad", "OK 👍 thx!!", false, null);
        Assert.Equal("Dad: OK 👍 thx!!", alert.Title);
        Assert.Null(alert.Body);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("   ", null)]
    [InlineData("  take   1\ntab ", "take 1 tab")]
    public void TryClean_KeepsTheWordsWithSingleSpaces(string? raw, string? text)
    {
        Assert.True(PageAlertText.TryClean(raw, out var cleaned));
        Assert.Equal(text, cleaned);
    }

    [Fact]
    public void TryClean_RefusesMoreThan100Characters()
    {
        Assert.True(PageAlertText.TryClean(new string('a', 100), out _));
        Assert.False(PageAlertText.TryClean(new string('a', 101), out _));
    }
}
