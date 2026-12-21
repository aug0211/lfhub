using System.Text.Json.Nodes;

namespace LFHub.Engine.State;

internal sealed partial class DeviceStatusState
{
    /// <summary>
    /// Fork: openaps.smoothGlucose from the latest Trio devicestatus: whether Trio doses from smoothed
    /// glucose. Null when the document does not say, as from a Trio before smoothing.
    /// </summary>
    public bool? SmoothGlucose { get; private set; }

    /// <summary>Fork: read from every openaps document, a failed loop's included.</summary>
    private void NoteSmoothing(JsonObject openaps) => SmoothGlucose = Swift.Bool(openaps, "smoothGlucose");
}
