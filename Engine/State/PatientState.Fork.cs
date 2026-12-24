namespace LFHub.Engine.State;

public sealed partial class PatientState
{
    private DateTime? _nightscoutNewest;

    /// <summary>
    /// Fork: the time of the newest reading Nightscout has returned. The LoopFollow watch
    /// complication reads Nightscout itself, so this is the newest reading it can show.
    /// </summary>
    public DateTime? NightscoutNewest
    {
        get
        {
            lock (_lock) return _nightscoutNewest;
        }
    }

    /// <summary>
    /// Fork: the bundle's "pager" part, which moves whenever Pager's conversations change, so an open
    /// app's long poll ends at once and it reads them again. <paramref name="change"/> only ever grows.
    /// </summary>
    internal void KeepPagerPart(long change) =>
        KeepBundlePart("pager", new System.Text.Json.Nodes.JsonObject { ["change"] = change });

    /// <summary>
    /// Fork: the bundle's "people" part, which moves whenever a user's name or photo changes, so an
    /// open app reads the users again at once. <paramref name="change"/> only ever grows.
    /// </summary>
    internal void KeepPeoplePart(long change) =>
        KeepBundlePart("people", new System.Text.Json.Nodes.JsonObject { ["change"] = change });

    /// <summary>
    /// Fork: the bundle's "meals" part: the meal reminders the patient's devices set, for all of them
    /// to show (HubEngine.MealSharing.Fork.cs). It moves when one appears, changes or ends, so an
    /// open app takes it at once.
    /// </summary>
    internal void KeepMealsPart(System.Text.Json.Nodes.JsonObject meals) => KeepBundlePart("meals", meals);

    /// <summary>
    /// Fork: the bundle's "calibrations" part: the CGM calibrations the patient's devices sent in the
    /// last day and where each stands, for all of them to show (HubEngine.CalibrationSharing.Fork.cs).
    /// </summary>
    internal void KeepCalibrationsPart(System.Text.Json.Nodes.JsonObject calibrations) =>
        KeepBundlePart("calibrations", calibrations);

    /// <summary>
    /// Fork: this copy of the patient's state, new whenever the hub starts following them, as after a
    /// restart: a version counts only with the copy it came from.
    /// </summary>
    public string BundleEpoch { get; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Fork: each part as a changes request last saw it, and the version it was first seen at then.
    /// </summary>
    private readonly Dictionary<string, (string Json, long Version)> _partsSeen = new();

    /// <summary>
    /// Fork: the bundle with only the parts that changed after version <paramref name="since"/> of
    /// this copy (<paramref name="epoch"/>), so an open app's long poll takes a Pager change, or a new
    /// reading, without every other part again. A part counts as changed at the version a changes
    /// request first saw it at, never before it did change, so an app that took a changes answer at
    /// <paramref name="since"/> misses nothing: at worst a part goes again. Another copy's epoch, none,
    /// or a version this copy hasn't reached gets every part, with "full" true.
    /// </summary>
    public System.Text.Json.Nodes.JsonObject BundleChanges(long since, string? epoch)
    {
        lock (_lock)
        {
            var full = epoch != BundleEpoch || since <= 0 || since > BundleVersion;
            var parts = new System.Text.Json.Nodes.JsonObject();
            foreach (var (name, part) in _bundle)
            {
                if (!_partsSeen.TryGetValue(name, out var seen) || seen.Json != part.Json)
                    _partsSeen[name] = seen = (part.Json, BundleVersion);
                if (full || seen.Version > since)
                    parts[name] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["fetchedAt"] = part.FetchedAt,
                        ["data"] = part.Data?.DeepClone(),
                    };
            }
            return new System.Text.Json.Nodes.JsonObject
            {
                ["version"] = BundleVersion,
                ["epoch"] = BundleEpoch,
                ["full"] = full,
                ["generatedAt"] = UtcNow(),
                ["parts"] = parts,
            };
        }
    }

    private void NoteNightscoutNewest(List<Reading> nsData)
    {
        if (nsData.Count == 0) return;
        var newest = Swift.FromUnix(nsData.Max(r => r.Date));
        lock (_lock)
        {
            if (_nightscoutNewest is not { } known || newest > known)
            {
                _nightscoutNewest = newest;
                // When the hub had it, from which the next one is looked for (PatientState.Probe.Fork.cs).
                _nightscoutNewestSeenAt = UtcNow();
            }
        }
    }
}
