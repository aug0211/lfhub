using LFHub.Engine;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: a person reading a message in their chat that did not go to them, as a Quick Reply to a page
/// to everyone goes to its sender alone, gets a receipt for it, read, so every chat shows how far each
/// person has read. One they do not see, as a page between two others, does not.
/// </summary>
public class PagerSeenTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ReadingAReplyInEveryone_ThatWentToItsSenderAlone_MarksItReadForTheReader()
    {
        var h = new EngineHarness();
        var dad = h.AddDevice();
        var mom = h.AddDevice();
        var userDevice = h.AddDevice();
        await h.Engine.PageAsync(dad.ToDevice(), null, null, "dinner", Ct);
        var page = h.Store.PagerMessages[^1].Id;
        await h.Engine.PageAsync(mom.ToDevice(), dad.Id, null, "coming", page, Ct);
        var reply = h.Store.PagerMessages[^1].Id;
        Assert.DoesNotContain(h.Store.PagerReceipts, r => r.Receipt.PageId == reply && r.Receipt.PersonId == userDevice.Id);

        Assert.Equal(2, await h.Engine.PagerReadAsync(userDevice.ToDevice(), [page, reply]));
        var userReceipts = h.Store.PagerReceipts.Where(r => r.Receipt.PersonId == userDevice.Id).Select(r => r.Receipt).ToList();
        Assert.Equal(2, userReceipts.Count);
        Assert.All(userReceipts, r => Assert.NotNull(r.ReadAt));
        // Reading it again changes nothing.
        Assert.Equal(0, await h.Engine.PagerReadAsync(userDevice.ToDevice(), [reply]));
        Assert.Equal(2, h.Store.PagerReceipts.Count(r => r.Receipt.PersonId == userDevice.Id));
    }

    [Fact]
    public async Task APageBetweenTwoOthers_GetsNoReceiptForAThird()
    {
        var h = new EngineHarness();
        var dad = h.AddDevice();
        var mom = h.AddDevice();
        var userDevice = h.AddDevice();
        await h.Engine.PageAsync(dad.ToDevice(), mom.Id, null, "pick up milk", Ct);
        var page = h.Store.PagerMessages[^1].Id;

        Assert.Equal(0, await h.Engine.PagerReadAsync(userDevice.ToDevice(), [page]));
        Assert.DoesNotContain(h.Store.PagerReceipts, r => r.Receipt.PersonId == userDevice.Id);
    }

    [Fact]
    public async Task ReadingOnesOwnMessage_GetsNoReceipt()
    {
        var h = new EngineHarness();
        var dad = h.AddDevice();
        h.AddDevice();
        await h.Engine.PageAsync(dad.ToDevice(), null, null, "dinner", Ct);
        var page = h.Store.PagerMessages[^1].Id;

        Assert.Equal(0, await h.Engine.PagerReadAsync(dad.ToDevice(), [page]));
        Assert.DoesNotContain(h.Store.PagerReceipts, r => r.Receipt.PersonId == dad.Id);
    }
}
