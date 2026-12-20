using LFHub.Db;
using LFHub.Engine.State;

namespace LFHub.Engine;

/// <summary>
/// Fork: a phone deleted a bogus reading from Nightscout and says so (POST /v1/readings/deleted). The
/// patient's state checks that Nightscout no longer has it and keeps it from coming back from any source
/// (<see cref="PatientState.ReadingDeletedAsync"/>); then the patient is checked at once, as on new data,
/// so the bundle, the badges, the Live Activities, the watch complications and the alarms follow.
/// </summary>
public sealed partial class HubEngine
{
    /// Fork: what came of a reported deletion; <see cref="ReadingNotFollowed"/> when the hub does not follow the patient.
    public enum ReadingDeleteOutcome
    {
        Dropped,
        StillInNightscout,
        NoNightscout,
        NightscoutFailed,
        ReadingNotFollowed,
    }

    /// <summary>Fork: the reading at <paramref name="at"/> (Unix seconds) was deleted from Nightscout by <paramref name="device"/>.</summary>
    public async Task<ReadingDeleteOutcome> ReadingDeletedAsync(Device device, double at, CancellationToken ct)
    {
        var time = DateTime.UnixEpoch.AddSeconds(at);
        if (!_runtimes.TryGetValue(device.PatientId, out var rt))
        {
            _log.LogWarning("Reading at {Time:u} not dropped for {Device}: the hub does not follow its patient", time,
                device.Id);
            return ReadingDeleteOutcome.ReadingNotFollowed;
        }
        var check = await rt.State.ReadingDeletedAsync(at, ct);
        switch (check)
        {
            case PatientState.DeletedReadingCheck.Dropped:
                _log.LogInformation(
                    "Reading at {Time:u} deleted from Nightscout by {Device}; dropped from every source for {Hours} h",
                    time, device.Id, (int)PatientState.DeletedReadingKept.TotalHours);
                _kicks.Writer.TryWrite(new KickRequest(device.PatientId, true));
                return ReadingDeleteOutcome.Dropped;
            case PatientState.DeletedReadingCheck.StillInNightscout:
                _log.LogWarning("Reading at {Time:u} not dropped for {Device}: Nightscout still has a reading then", time,
                    device.Id);
                return ReadingDeleteOutcome.StillInNightscout;
            case PatientState.DeletedReadingCheck.NoNightscout:
                _log.LogWarning("Reading at {Time:u} not dropped for {Device}: the patient has no Nightscout", time,
                    device.Id);
                return ReadingDeleteOutcome.NoNightscout;
            default:
                _log.LogWarning("Reading at {Time:u} not dropped for {Device}: Nightscout could not be read", time,
                    device.Id);
                return ReadingDeleteOutcome.NightscoutFailed;
        }
    }
}
