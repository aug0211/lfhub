using System.Globalization;
using System.Text.Json.Nodes;
using LFHub.Apns;
using LFHub.Db;

namespace LFHub.Engine;

/// <summary>
/// Fork: the patient's users. A user is a person who follows the patient: their iPhone, with the
/// watch it names and the Macs claimed for them. Each user has a name, kept in their phone's hub
/// settings (<see cref="UserNameKey"/>) and set by the user or an admin, that Pager shows everywhere:
/// on pages, replies and Done, in the people list, and beside the Macs claimed. Until one is set, the
/// name is their phone's before a possessive, "Dad" from "Dad’s iPhone 17 Pro"
/// (<see cref="PageAlertText.ShortName"/>).
/// </summary>
public sealed partial class HubEngine
{
    /// The hub setting of a phone that holds its user's name.
    internal const string UserNameKey = "lfUserName";

    /// The most characters a user's name has, so a page's title keeps room for its message.
    public const int UserNameLimit = 20;

    public enum DeviceKind
    {
        Phone,
        Watch,
        Mac,
    }

    public sealed record UserDevice(Guid Id, DeviceKind Kind);

    /// <param name="Id">The user's phone, which stands for them on Pager.</param>
    /// <param name="Me">The user of the device that asked.</param>
    /// <param name="Devices">Their phone, then their watch and Macs.</param>
    /// <param name="PhotoAt">When they set their photo; null for none.</param>
    /// <param name="SenderName">
    /// The name their phone sends remote commands under (LoopFollow's user name, in its client settings),
    /// by which the graph shows who sent a meal or bolus; null when it sends none.
    /// </param>
    public sealed record User(Guid Id, string Name, bool Me, IReadOnlyList<UserDevice> Devices,
        DateTime? PhotoAt = null, string? SenderName = null);

    /// The client setting in which a phone gives the name it sends remote commands under.
    internal const string SenderNameKey = "lfSenderName";

    /// The largest photo a user sets: a small JPEG.
    public const int MaxPhotoBytes = 200 * 1024;

    /// <param name="Me">The user of the device that asked; null for a device no user has.</param>
    /// <param name="Others">The devices no user has: a watch no phone names, a Mac no one claimed.</param>
    public sealed record UserList(Guid? Me, IReadOnlyList<User> Users, IReadOnlyList<UserDevice> Others);

    public enum RenameCheck
    {
        /// The rename may go ahead.
        Allowed,

        /// No user with that id.
        Unknown,

        /// Only the user, from any of their devices, or an admin renames a user.
        NotYours,
    }

    /// The user's name: as set, else their phone's name before a possessive.
    internal static string UserName(Device phone) =>
        phone.Settings[UserNameKey] is JsonValue value && value.TryGetValue<string>(out var name)
        && !string.IsNullOrWhiteSpace(name)
            ? name
            : PageAlertText.ShortName(phone.Name);

    /// The user has a name of their own, not the one from their phone's.
    internal static bool HasUserName(Device phone) =>
        phone.Settings[UserNameKey] is JsonValue value && value.TryGetValue<string>(out var name)
        && !string.IsNullOrWhiteSpace(name);

    private static DeviceKind KindOf(Device device, List<Device> devices) =>
        IsMac(device) ? DeviceKind.Mac
        : IsWatchApp(device) || devices.Any(d => NamedWatch(d) == device.Id) ? DeviceKind.Watch
        : DeviceKind.Phone;

    /// The patient's users, each with their devices and when they set a photo (<paramref name="photos"/>),
    /// and the devices no user has.
    public static UserList Users(Device caller, List<Device> devices,
        IReadOnlyDictionary<Guid, DateTime>? photos = null)
    {
        var me = PersonOf(caller, devices);
        var users = Phones(devices).Select(phone => new User(phone.Id, UserName(phone), me == phone.Id,
            devices.Where(d => PersonOf(d, devices) == phone.Id)
                .Select(d => new UserDevice(d.Id, KindOf(d, devices)))
                .OrderBy(d => d.Kind)
                .ToList(),
            photos is not null && photos.TryGetValue(phone.Id, out var at) ? at : null,
            SenderName(phone))).ToList();
        var others = devices.Where(d => PersonOf(d, devices) is null)
            .Select(d => new UserDevice(d.Id, KindOf(d, devices)))
            .ToList();
        return new UserList(me, users, others);
    }

    /// The name the phone sends remote commands under; null for none.
    private static string? SenderName(Device phone) =>
        phone.ClientSettings[SenderNameKey] is JsonValue value && value.TryGetValue<string>(out var name)
        && !string.IsNullOrWhiteSpace(name)
            ? name.Trim()
            : null;

    /// <summary>
    /// Users changed for the patient, a name or a photo: the bundle's "people" part moves, which ends
    /// the long polls of their open apps at once, so they read the users again.
    /// </summary>
    internal void PeopleChanged(Guid patientId)
    {
        var change = NotePagerChange(patientId);
        if (_runtimes.TryGetValue(patientId, out var rt)) rt.State.KeepPeoplePart(change);
    }

    /// A photo LF Hub keeps: a JPEG, of at most <see cref="MaxPhotoBytes"/>.
    public static bool IsPhoto(ReadOnlySpan<byte> photo) =>
        photo.Length is > 3 and <= MaxPhotoBytes && photo[0] == 0xFF && photo[1] == 0xD8 && photo[2] == 0xFF;

    /// Whether <paramref name="caller"/> may rename the user <paramref name="userId"/>.
    public static RenameCheck CheckRename(Device caller, Guid userId, List<Device> devices)
    {
        if (!Phones(devices).Any(p => p.Id == userId)) return RenameCheck.Unknown;
        return PersonOf(caller, devices) == userId || caller.IsAdmin ? RenameCheck.Allowed : RenameCheck.NotYours;
    }

    /// <summary>
    /// A user's name as it is kept: trimmed, on one line, of at most <see cref="UserNameLimit"/>
    /// characters (an emoji or an accented letter is one). Empty, or null, gives null: the name goes
    /// back to the one from their phone.
    /// </summary>
    public static bool TryCleanUserName(string? raw, out string? name)
    {
        name = string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
        if (name is null) return true;
        return !name.Any(char.IsControl) && new StringInfo(name).LengthInTextElements <= UserNameLimit;
    }
}
