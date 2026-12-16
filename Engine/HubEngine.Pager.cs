using LFHub.Apns;
using LFHub.Db;

namespace LFHub.Engine;

/// <summary>
/// Fork: Pager. A family member pages one person or everyone, from the watch app. A person is one
/// of the patient's phones; the watch a phone names in its client settings is part of that person.
/// A page rings the person's watch, or the phone when there is no watch to take it or the push to
/// the watch fails, so one device per person rings, as for alarms. A device that allows critical
/// alerts gets the page as one, so it sounds through silent mode.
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
    public async Task<PageOutcome> PageAsync(Device sender, Guid? to, CancellationToken ct)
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

        var page = new PagePush(Guid.NewGuid(), fromDevice.Id, fromDevice.Name, to is null, at);
        var results = await Task.WhenAll(targets.Select(p => PagePersonAsync(p, page, ct)));
        var reached = results.Count(r => r);
        _log.LogInformation("Page {Page} from {Device} to {Target}: {Reached} of {Count} reached", page.PageId,
            sender.Id, to is null ? "everyone" : "one person", reached, targets.Count);
        return new PageOutcome(true, reached, targets.Count, at);
    }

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
