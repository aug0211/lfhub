using System.Text.Json.Nodes;

namespace LFHub.Engine;

public sealed partial class HubEngine
{
    /// <summary>
    /// Fork: the patient's bundle with only the parts that changed after <paramref name="since"/> of
    /// the copy <paramref name="epoch"/> (<see cref="State.PatientState.BundleChanges"/>); null until
    /// the patient is followed.
    /// </summary>
    public JsonObject? BundleChanges(Guid patientId, long since, string? epoch) =>
        _runtimes.TryGetValue(patientId, out var rt) ? rt.State.BundleChanges(since, epoch) : null;

    /// <summary>Fork: the copy of the patient's state the bundle's versions count in; null until followed.</summary>
    public string? BundleEpoch(Guid patientId) =>
        _runtimes.TryGetValue(patientId, out var rt) ? rt.State.BundleEpoch : null;
}
