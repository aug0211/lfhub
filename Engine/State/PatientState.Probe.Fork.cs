using System.Globalization;

namespace LFHub.Engine.State;

/// <summary>
/// Fork: the hub looks for each new reading in Nightscout itself. Nightscout has a reading as soon
/// as its upload returns, but announces it on its socket only after a 5 s debounce that starts again
/// with every upload of the uploader's burst, and a reload: some 6-7 s after the reading. While the
/// next reading is due, the hub asks Nightscout for it about once a second (HubEngine.Probe.Fork.cs).
/// </summary>
public sealed partial class PatientState
{
    /// <summary>
    /// The hub asks from this long after it had the newest reading until <see cref="ProbeCloses"/>.
    /// Uploads come 289-313 s apart, and the hub has a reading 1-7 s after its upload.
    /// </summary>
    internal static readonly TimeSpan ProbeOpens = TimeSpan.FromSeconds(280);

    /// Past this, a late or missed reading is left to the socket and the tick, as before.
    internal static readonly TimeSpan ProbeCloses = TimeSpan.FromSeconds(340);

    /// When the hub first had <see cref="NightscoutNewest"/>.
    private DateTime? _nightscoutNewestSeenAt;

    /// <summary>
    /// A reading Nightscout has first is the patient's BG at once: Nightscout is the only BG source,
    /// or with Dexcom Share, Nightscout comes first (<see cref="NightscoutFirst"/>), or its newer
    /// readings do (<see cref="NewestReading"/>).
    /// </summary>
    public bool CanProbe => _rest is not null && (_dexcom is null || NightscoutFirst || NewestReading);

    /// The newest reading Nightscout has returned, while the next one is due at <paramref name="now"/>; else null.
    public DateTime? ProbeAfter(DateTime now)
    {
        lock (_lock)
        {
            if (_nightscoutNewest is not { } newest || _nightscoutNewestSeenAt is not { } seenAt) return null;
            return now >= seenAt + ProbeOpens && now < seenAt + ProbeCloses ? newest : null;
        }
    }

    /// When the hub next asks for a reading; null before it has one from Nightscout.
    public DateTime? ProbeOpensAt
    {
        get
        {
            lock (_lock) return _nightscoutNewestSeenAt + ProbeOpens;
        }
    }

    /// <summary>
    /// Whether Nightscout has a reading after <paramref name="newest"/>: not another uploader's copy of
    /// it (<see cref="SameReadingSeconds"/>), nor one from a clock that is ahead. Nightscout answers this
    /// query from its database, never from the data it reloads after its debounce.
    /// </summary>
    public async Task<bool> NightscoutHasNewerAsync(DateTime newest, CancellationToken ct)
    {
        var after = Swift.Unix(newest) + SameReadingSeconds;
        var query = new Dictionary<string, string>
        {
            ["count"] = "3",
            ["find[date][$gt]"] = ((long)(after * 1000)).ToString(CultureInfo.InvariantCulture),
            ["find[type][$ne]"] = "cal",
        };
        var readings = DecodeEntries(await _rest!.GetAsync("/api/v1/entries.json", query, ct));
        var now = Swift.Unix(UtcNow());
        return readings is not null && readings.Any(r => r.Date > after && r.Date <= now + FutureToleranceSeconds);
    }

    /// Makes due what the socket's announcement of an upload makes due: BG, devicestatus and treatments.
    public void ReadingUploaded()
    {
        var now = UtcNow();
        lock (_lock)
        {
            _due[Endpoint.Bg] = now;
            _due[Endpoint.DeviceStatus] = now;
            _due[Endpoint.Treatments] = now;
        }
    }
}
