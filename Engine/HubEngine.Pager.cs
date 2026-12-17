using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using LFHub.Apns;
using LFHub.Db;

namespace LFHub.Engine;

/// <summary>
/// Fork: Pager. A family member pages one person or everyone, from the watch app. A person is one
/// of the patient's phones; the watch a phone names in its client settings is part of that person.
/// A page rings the person's watch, or the phone when there is no watch to take it or the push to
/// the watch fails, so one device per person rings, as for alarms. A device that allows critical
/// alerts gets the page as one, so it sounds through silent mode. A page may bring a voice clip,
/// which the hub keeps for the people it went to (<see cref="TryGetVoiceClip"/>).
/// </summary>
public sealed partial class HubEngine
{
    /// <param name="Me">The person who asked: the phone itself, or the phone that names the watch that asked.</param>
    /// <param name="HasWatch">A watch is named by the phone and takes pushes.</param>
    public sealed record PagerPerson(Guid Id, string Name, bool Me, bool HasWatch);

    /// <param name="Known">The person paged is one of the patient's; false for an unknown id or the sender.</param>
    /// <param name="Reached">The people whose watch or phone took the page.</param>
    /// <param name="People">The people it went to.</param>
    public sealed record PageOutcome(bool Known, int Reached, int People, DateTime At);

    /// <summary>A voice clip a page brings: AAC in an MP4 container, as the watch records it.</summary>
    /// <param name="Ms">How long it plays, in milliseconds, as the sender gave it.</param>
    public sealed record VoiceClip(ReadOnlyMemory<byte> Audio, int Ms);

    /// <param name="TokenHash">The SHA-256 of the clip's token; the token itself is not kept.</param>
    /// <param name="Order">When it was kept, among the clips, for dropping the oldest.</param>
    private sealed record HeldClip(ReadOnlyMemory<byte> Audio, int Ms, byte[] TokenHash, DateTime ExpiresAt, long Order);

    /// The most voice clips held at once; beyond it, the oldest go first.
    internal const int MaxVoiceClips = 200;

    /// <summary>
    /// Voice clips by id, in memory only, each for five minutes after its page
    /// (<see cref="PageVoice.Lifetime"/>). A restart of the hub, such as Heroku's daily dyno
    /// restart, drops them: a page whose clip is gone still rings, and its clip cannot be fetched.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, HeldClip> _voiceClips = new();

    private long _voiceClipOrder;

    /// The patient's people: the phones, each with whether it names a watch.
    public async Task<List<PagerPerson>> PagerPeopleAsync(Device caller)
    {
        var devices = await _store.DevicesForPatientAsync(caller.PatientId);
        var me = PersonOf(caller, devices);
        var people = new List<PagerPerson>();
        foreach (var phone in Phones(devices))
            people.Add(new PagerPerson(phone.Id, phone.Name, phone.Id == me, await LinkedWatchAsync(phone) is not null));
        return people;
    }

    /// <summary>
    /// Pages <paramref name="to"/>, or with null, everyone but the sender. The sender is the person
    /// of the device that asked (<see cref="PersonOf"/>), named as their phone is on the hub.
    /// </summary>
    public Task<PageOutcome> PageAsync(Device sender, Guid? to, CancellationToken ct) =>
        PageAsync(sender, to, null, null, ct);

    /// <summary>
    /// Pages <paramref name="to"/>, or with null, everyone but the sender, as the overload without a
    /// clip does. With <paramref name="voice"/>, the hub keeps the clip and the page names it, with
    /// the token that fetches it, once the person paged is known.
    /// </summary>
    public Task<PageOutcome> PageAsync(Device sender, Guid? to, VoiceClip? voice, CancellationToken ct) =>
        PageAsync(sender, to, voice, null, ct);

    /// <summary>
    /// Pages <paramref name="to"/>, or with null, everyone but the sender, with a voice clip and a short
    /// message (<paramref name="text"/>, already cleaned) when they are given. The message is never logged.
    /// </summary>
    public async Task<PageOutcome> PageAsync(Device sender, Guid? to, VoiceClip? voice, string? text,
        CancellationToken ct)
    {
        var devices = await _store.DevicesForPatientAsync(sender.PatientId);
        var phones = Phones(devices);
        var from = PersonOf(sender, devices);
        var fromDevice = devices.FirstOrDefault(d => d.Id == from) ?? sender;
        var at = UtcNow;

        List<Device> targets;
        if (to is { } id)
        {
            if (id == from || phones.FirstOrDefault(p => p.Id == id) is not { } person)
                return new PageOutcome(false, 0, 0, at);
            targets = [person];
        }
        else
        {
            targets = phones.Where(p => p.Id != from).ToList();
        }

        var held = voice is null ? null : HoldVoiceClip(voice, at);
        var page = new PagePush(Guid.NewGuid(), fromDevice.Id, fromDevice.Name, to is null, at, held, text);
        var results = await Task.WhenAll(targets.Select(p => PagePersonAsync(p, page, ct)));
        var reached = results.Count(r => r);
        if (held is null)
            _log.LogInformation("Page {Page} from {Device} to {Target}: {Reached} of {Count} reached", page.PageId,
                sender.Id, to is null ? "everyone" : "one person", reached, targets.Count);
        else
            _log.LogInformation("Page {Page} from {Device} to {Target}: {Reached} of {Count} reached, with voice, {Seconds} s",
                page.PageId, sender.Id, to is null ? "everyone" : "one person", reached, targets.Count, held.Seconds);
        if (text is not null)
            _log.LogInformation("Page {Page} carried a message", page.PageId);
        return new PageOutcome(true, reached, targets.Count, at);
    }

    /// <summary>
    /// Keeps <paramref name="clip"/> until the push of the page sent <paramref name="at"/> expires,
    /// under a new id and a new token: 32 random bytes, base64url, of which the hub keeps only the
    /// SHA-256. Expired clips go first, then the oldest beyond <see cref="MaxVoiceClips"/>.
    /// </summary>
    private PageVoice HoldVoiceClip(VoiceClip clip, DateTime at)
    {
        PurgeVoiceClips(at);
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var id = Guid.NewGuid();
        _voiceClips[id] = new HeldClip(clip.Audio, clip.Ms, VoiceTokenHash(token), at + PageVoice.Lifetime,
            Interlocked.Increment(ref _voiceClipOrder));
        var over = _voiceClips.Count - MaxVoiceClips;
        if (over > 0)
        {
            foreach (var oldest in _voiceClips.OrderBy(c => c.Value.Order).Take(over).ToList())
                _voiceClips.TryRemove(oldest);
        }
        return new PageVoice(id, clip.Ms, token);
    }

    /// <summary>
    /// The audio of the voice clip <paramref name="id"/>, for the holder of its token; false for a
    /// clip that is unknown or expired, or a token that is missing or wrong. A clip stays until it
    /// expires, since a page to everyone has several people to fetch it.
    /// </summary>
    public bool TryGetVoiceClip(Guid id, string? token, out ReadOnlyMemory<byte> audio)
    {
        audio = ReadOnlyMemory<byte>.Empty;
        var now = UtcNow;
        PurgeVoiceClips(now);
        if (token is not { Length: > 0 and <= 128 } || !_voiceClips.TryGetValue(id, out var clip)
            || clip.ExpiresAt <= now
            || !CryptographicOperations.FixedTimeEquals(VoiceTokenHash(token), clip.TokenHash)) return false;
        audio = clip.Audio;
        return true;
    }

    private void PurgeVoiceClips(DateTime now)
    {
        foreach (var held in _voiceClips)
        {
            if (held.Value.ExpiresAt <= now) _voiceClips.TryRemove(held);
        }
    }

    private static byte[] VoiceTokenHash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    /// The person's watch, then their phone if the watch did not take the page.
    private async Task<bool> PagePersonAsync(Device phone, PagePush page, CancellationToken ct)
    {
        try
        {
            if (await LinkedWatchAsync(phone) is { Apns: { } watchApns } watch)
            {
                var toWatch = await _apns.SendPageAsync(watchApns, page, watch.CriticalAlerts, ct);
                await TrackPushAsync(watch.Id, toWatch, PushKind.Device);
                NoteWatchToken(watch, watchApns, toWatch);
                if (toWatch.Delivered) return true;
                _log.LogWarning("Page {Page} to the watch {Watch} of {Device} failed: {Status}; the phone gets it",
                    page.PageId, watch.Id, phone.Id, toWatch.Status);
            }
            if (phone.Apns is not { } apns) return false;
            var toPhone = await _apns.SendPageAsync(apns, page, phone.CriticalAlerts, ct);
            await TrackPushAsync(phone.Id, toPhone, PushKind.Device);
            if (!toPhone.Delivered)
                _log.LogWarning("Page {Page} to {Device} failed: {Status}", page.PageId, phone.Id, toPhone.Status);
            return toPhone.Delivered;
        }
        catch (Exception ex)
        {
            _log.LogWarning("Page {Page} to {Device} failed: {Message}", page.PageId, phone.Id, ex.Message);
            return false;
        }
    }

    /// The devices that are people: not a watch any device names, nor a watch app's.
    private static List<Device> Phones(List<Device> devices)
    {
        var watches = devices.Select(NamedWatch).OfType<Guid>().ToHashSet();
        return devices.Where(d => !watches.Contains(d.Id) && !IsWatchApp(d)).ToList();
    }

    /// The device's person: the device, or the phone that names it as its watch; null for a watch no phone names.
    private static Guid? PersonOf(Device device, List<Device> devices)
    {
        if (devices.FirstOrDefault(d => NamedWatch(d) == device.Id) is { } phone) return phone.Id;
        return IsWatchApp(device) ? null : device.Id;
    }

    private static bool IsWatchApp(Device device) =>
        device.Apns?.BundleId.EndsWith(".watchkitapp", StringComparison.Ordinal) == true;
}
