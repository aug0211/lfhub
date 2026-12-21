namespace LFHub.Engine.State;

/// <summary>
/// Fork: a refresh fetches readings, devicestatus and treatments side by side instead of one
/// after another, so a new reading's fetch takes about as long as the slowest of them. Each lane
/// keeps <see cref="FetchOrder"/> within it: the profile goes before devicestatus, whose values read
/// the profile in effect. Every fetch changes this state under the lock only.
/// </summary>
public sealed partial class PatientState
{
    private static readonly Endpoint[][] FetchLanes =
    [
        [Endpoint.Bg],
        [Endpoint.Profile, Endpoint.DeviceStatus],
        [Endpoint.Treatments, Endpoint.DbSize],
    ];

    /// <summary>Fetches what is due of <paramref name="lane"/>, in <see cref="FetchOrder"/>.</summary>
    private async Task FetchLaneAsync(Endpoint[] lane, bool force, CancellationToken ct)
    {
        foreach (var endpoint in FetchOrder.Where(lane.Contains))
        {
            if (endpoint != Endpoint.Bg && _rest is null) continue;
            bool due;
            lock (_lock) due = force || UtcNow() >= _due[endpoint];
            if (!due) continue;
            if (endpoint == Endpoint.Bg) LastBgCheck = UtcNow();
            if (endpoint == Endpoint.DeviceStatus) LastDeviceStatusCheck = UtcNow();
            await (endpoint switch
            {
                Endpoint.Bg => FetchBgAsync(ct),
                Endpoint.Profile => FetchProfileAsync(ct),
                Endpoint.DeviceStatus => FetchDeviceStatusAsync(ct),
                Endpoint.Treatments => FetchTreatmentsAsync(ct),
                _ => FetchDbSizeAsync(ct),
            });
        }
    }
}
