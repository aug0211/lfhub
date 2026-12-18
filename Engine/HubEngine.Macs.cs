using System.Text.Json.Nodes;
using LFHub.Apns;
using LFHub.Db;

namespace LFHub.Engine;

/// <summary>
/// Fork: LoopFollow on a Mac. A Mac joins the hub as a device of its own. It says it is a Mac in its
/// client settings (<see cref="PlatformKey"/>). In Hub mode the hub checks its alarms and sends them as
/// it does a phone's, as notifications, since a Mac has no critical alerts nor system alarms; with no
/// notification service extension to post their delivery receipts, they count as delivered once APNs
/// takes them (<see cref="MacAlarmDeliveredAsync"/>). For Pager it is no one until a person claims it
/// from their iPhone (POST /v1/devices/{id}/claim), which the hub keeps in the Mac's hub settings
/// (<see cref="ClaimedByKey"/>). Claimed, it is that person's, as their watch is: it pages as them,
/// sees their conversations, marks their pages done, and shows the pages that come to them, beside
/// their watch or phone. A Mac no one claimed pages no one.
/// </summary>
public sealed partial class HubEngine
{
    /// The client setting in which LoopFollow on a Mac says so: "mac".
    internal const string PlatformKey = "lfPlatform";

    /// The hub setting of a Mac that names the phone of the person who claimed it.
    internal const string ClaimedByKey = "lfClaimedBy";

    /// A Mac the patient's devices include, and the person who claimed it, if anyone, by their
    /// phone's id and their user's name.
    public sealed record MacClaim(Guid Id, Guid? ClaimedBy, string? ClaimedByName);

    public enum ClaimCheck
    {
        /// The claim, or its release, may go ahead.
        Allowed,

        /// No device of the patient's with that id.
        Unknown,

        /// The device is not a Mac.
        NotAMac,

        /// Only an iPhone, a person, claims a Mac for its person; not a watch or a Mac.
        NotAPerson,

        /// Another person claimed the Mac; they, or an admin, release it first.
        ClaimedByAnother,

        /// Only the person who claimed the Mac, an admin, or the Mac itself releases it.
        NotTheClaimer,

        /// For testing: only the Mac itself, or an admin, makes it a user of its own.
        NotTheMacOrAnAdmin,
    }

    /// LoopFollow on a Mac, as it says in its client settings.
    internal static bool IsMac(Device device) =>
        device.ClientSettings[PlatformKey] is JsonValue value && value.TryGetValue<string>(out var platform)
        && platform == "mac";

    /// The phone the Mac's claim names; null for none.
    private static Guid? ClaimedBy(Device mac) =>
        mac.Settings[ClaimedByKey] is JsonValue value && value.TryGetValue<string>(out var text)
        && Guid.TryParse(text, out var id) ? id : null;

    /// The Macs the person of <paramref name="phone"/> claimed that take pushes; not a Mac that is a
    /// user of its own, which gets its pages as that user.
    private static List<Device> MacsOf(Device phone, List<Device> devices) =>
        devices.Where(d => IsMac(d) && d.Apns is not null && d.Id != phone.Id && PersonOf(d, devices) == phone.Id)
            .ToList();

    /// <summary>
    /// For testing: a Mac claimed by itself is a user of its own, as an iPhone is, apart from whoever
    /// claimed it before; it pages, and is paged, as that user ("Test" until renamed).
    /// </summary>
    internal static bool IsOwnUser(Device device) => IsMac(device) && ClaimedBy(device) == device.Id;

    /// <summary>
    /// A Mac's alarm push that APNs took counts as delivered: the Mac has no notification service
    /// extension to post its receipt, and an alarm whose sound does not repeat is otherwise sent again
    /// each minute until one arrives.
    /// </summary>
    private async Task MacAlarmDeliveredAsync(Device device, string receipt, PushResult result)
    {
        if (!IsMac(device) || !result.Delivered) return;
        try
        {
            await _store.RedeemReceiptAsync(AlarmReceipts.Hash(receipt), UtcNow);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Marking an alarm delivered to the Mac {Mac} failed: {Message}", device.Id, ex.Message);
        }
    }

    /// The patient's Macs, each with the person who claimed it.
    public static List<MacClaim> MacClaims(List<Device> devices) =>
        devices.Where(IsMac).Select(mac =>
        {
            var owner = PersonOf(mac, devices) is { } id ? devices.FirstOrDefault(d => d.Id == id) : null;
            return new MacClaim(mac.Id, owner?.Id, owner is null ? null : UserName(owner));
        }).ToList();

    /// <summary>
    /// Whether <paramref name="caller"/> may claim the Mac <paramref name="macId"/> for its person, or,
    /// with <paramref name="release"/>, release it; and who claimed it so far.
    /// </summary>
    public static (ClaimCheck Check, MacClaim? Mac) CheckMacClaim(Device caller, Guid macId, List<Device> devices,
        bool release, bool ownUser = false)
    {
        if (devices.FirstOrDefault(d => d.Id == macId) is not { } mac) return (ClaimCheck.Unknown, null);
        if (!IsMac(mac)) return (ClaimCheck.NotAMac, null);
        var claim = MacClaims(devices).First(c => c.Id == macId);
        if (ownUser)
            return caller.Id == macId || caller.IsAdmin ? (ClaimCheck.Allowed, claim) : (ClaimCheck.NotTheMacOrAnAdmin, claim);
        var me = IsMac(caller) ? null : PersonOf(caller, devices);
        if (release)
        {
            return claim.ClaimedBy is null || claim.ClaimedBy == me || caller.IsAdmin || caller.Id == macId
                ? (ClaimCheck.Allowed, claim)
                : (ClaimCheck.NotTheClaimer, claim);
        }
        if (me != caller.Id) return (ClaimCheck.NotAPerson, claim);
        return claim.ClaimedBy is null || claim.ClaimedBy == me
            ? (ClaimCheck.Allowed, claim)
            : (ClaimCheck.ClaimedByAnother, claim);
    }
}
