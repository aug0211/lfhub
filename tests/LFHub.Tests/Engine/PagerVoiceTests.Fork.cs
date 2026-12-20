using System.Text.Json.Nodes;
using LFHub.Apns;
using LFHub.Db;
using LFHub.Engine;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: a page with a voice clip names the clip in its push, with a token, and the hub hands the
/// clip to the holder of that token until the page's push expires. Clips are kept in memory only.
/// </summary>
public class PagerVoiceTests
{
    private const string WatchToken = "watch-token";

    private static readonly ApnsConfig WatchApns =
        new(WatchToken, "sandbox", "org.example.app.watchkitapp", "TEAM000000", "KEY0000000", "unused");

    /// The start of an M4A file: the size of its first box, "ftyp", the brand, and then some audio.
    private static readonly byte[] Clip =
        [0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'M', (byte)'4', (byte)'A', (byte)' ', 1, 2, 3, 4];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// The sender's phone, and a person whose phone names a watch.
    private static (EngineHarness H, FakeStore.Row Sender, FakeStore.Row Person) Family()
    {
        var h = new EngineHarness();
        var sender = h.AddDevice();
        var watch = h.AddDevice(r => r.Apns = WatchApns);
        var person = h.AddDevice(r => r.ClientSettings = new JsonObject { ["lfWatchDevice"] = watch.Id.ToString() });
        return (h, sender, person);
    }

    /// The clip the one page sent so far named.
    private static PageVoice VoiceOf(EngineHarness h)
    {
        var voice = Assert.Single(h.Apns.Pages).Page.Voice;
        Assert.NotNull(voice);
        return voice;
    }

    [Fact]
    public async Task VoicePage_ReachesThePersonsPhone_NamingTheClip()
    {
        var (h, sender, person) = Family();
        var outcome = await h.Engine.PageAsync(sender.ToDevice(), person.Id, new HubEngine.VoiceClip(Clip, 7400), Ct);
        Assert.Equal((true, 1, 1), (outcome.Known, outcome.Reached, outcome.People));

        var (token, page, _) = Assert.Single(h.Apns.Pages);
        Assert.NotEqual(WatchToken, token);
        Assert.False(page.ToAll);
        var voice = VoiceOf(h);
        Assert.Equal(7400, voice.Ms);
        Assert.NotEqual(page.PageId, voice.Id);
        // 32 random bytes, base64url without padding.
        Assert.Matches("^[A-Za-z0-9_-]{43}$", voice.Token);

        Assert.True(h.Engine.TryGetVoiceClip(voice.Id, voice.Token, out var audio));
        Assert.Equal(Clip, audio.ToArray());

        Assert.Contains("1 of 1 reached, with voice, 7 s", h.Logs.Logger.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(voice.Token, h.Logs.Logger.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(voice.Token, page.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task VoicePageToEveryone_EachPersonGetsTheSameClip()
    {
        var h = new EngineHarness();
        var sender = h.AddDevice();
        h.AddDevice();
        h.AddDevice();
        var outcome = await h.Engine.PageAsync(sender.ToDevice(), null, new HubEngine.VoiceClip(Clip, 2000), Ct);
        Assert.Equal((true, 2, 2), (outcome.Known, outcome.Reached, outcome.People));

        Assert.Equal(2, h.Apns.Pages.Count);
        Assert.All(h.Apns.Pages, p => Assert.True(p.Page.ToAll));
        var voice = h.Apns.Pages[0].Page.Voice;
        Assert.NotNull(voice);
        Assert.Equal(voice, h.Apns.Pages[1].Page.Voice);
        // Both people can fetch it.
        Assert.True(h.Engine.TryGetVoiceClip(voice.Id, voice.Token, out _));
        Assert.True(h.Engine.TryGetVoiceClip(voice.Id, voice.Token, out _));
    }

    [Fact]
    public async Task PageWithoutVoice_NamesNoClip()
    {
        var (h, sender, person) = Family();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, Ct);
        Assert.Null(Assert.Single(h.Apns.Pages).Page.Voice);
        Assert.DoesNotContain("with voice", h.Logs.Logger.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VoicePageToAnUnknownPerson_SendsNothing()
    {
        var (h, sender, _) = Family();
        var outcome = await h.Engine.PageAsync(sender.ToDevice(), Guid.NewGuid(), new HubEngine.VoiceClip(Clip, 1000), Ct);
        Assert.False(outcome.Known);
        Assert.Empty(h.Apns.Pages);
    }

    [Fact]
    public async Task Clip_ComesOnlyWithItsToken_UntilThePagesPushExpires()
    {
        var (h, sender, person) = Family();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, new HubEngine.VoiceClip(Clip, 3000), Ct);
        var voice = VoiceOf(h);

        Assert.False(h.Engine.TryGetVoiceClip(voice.Id, null, out _));
        Assert.False(h.Engine.TryGetVoiceClip(voice.Id, "", out _));
        var wrong = voice.Token[..^1] + (voice.Token[^1] == 'A' ? "B" : "A");
        Assert.False(h.Engine.TryGetVoiceClip(voice.Id, wrong, out var none));
        Assert.True(none.IsEmpty);
        Assert.False(h.Engine.TryGetVoiceClip(Guid.NewGuid(), voice.Token, out _));

        h.Advance(PageVoice.Lifetime - TimeSpan.FromSeconds(1));
        Assert.True(h.Engine.TryGetVoiceClip(voice.Id, voice.Token, out _));
        h.Advance(TimeSpan.FromSeconds(1));
        Assert.False(h.Engine.TryGetVoiceClip(voice.Id, voice.Token, out _));
    }

    [Fact]
    public async Task Clips_AreInMemoryOnly_ARestartDropsThem()
    {
        var (h, sender, person) = Family();
        await h.Engine.PageAsync(sender.ToDevice(), person.Id, new HubEngine.VoiceClip(Clip, 3000), Ct);
        var voice = VoiceOf(h);
        h.Restart();
        Assert.False(h.Engine.TryGetVoiceClip(voice.Id, voice.Token, out _));
    }

    [Fact]
    public async Task BeyondTheMostClipsHeld_TheOldestGoFirst()
    {
        var (h, sender, person) = Family();
        for (var i = 0; i <= HubEngine.MaxVoiceClips; i++)
            await h.Engine.PageAsync(sender.ToDevice(), person.Id, new HubEngine.VoiceClip(Clip, 1000), Ct);

        var first = h.Apns.Pages[0].Page.Voice;
        var second = h.Apns.Pages[1].Page.Voice;
        var last = h.Apns.Pages[^1].Page.Voice;
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotNull(last);
        Assert.False(h.Engine.TryGetVoiceClip(first.Id, first.Token, out _));
        Assert.True(h.Engine.TryGetVoiceClip(second.Id, second.Token, out _));
        Assert.True(h.Engine.TryGetVoiceClip(last.Id, last.Token, out _));
    }
}
