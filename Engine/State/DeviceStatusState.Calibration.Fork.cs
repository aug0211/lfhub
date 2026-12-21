using System.Text.Json.Nodes;
using LFHub.Engine.Alarms;

namespace LFHub.Engine.State;

internal sealed partial class DeviceStatusState
{
    /// <summary>
    /// Fork: the latest loop as the Calibration Opportunity alarm reads it: insulin activity, ISF and
    /// the forecast Trio uses. Kept through a loop that failed, which ages out of the check.
    /// </summary>
    public CalibrationLoop? CalibrationLoop { get; private set; }

    /// <summary>Fork: CGMCalibrationInputs.recordLoop: openaps.iob.activity, the determination's ISF and its UAM, COB or IOB forecast.</summary>
    private void NoteCalibrationLoop(JsonObject openaps, JsonObject determination, double? updatedTime)
    {
        if (updatedTime is not { } at) return;
        var activity = Swift.Dbl(Swift.Obj(openaps, "iob"), "activity");
        var isf = Swift.Dbl(determination, "ISF") is { } value && value > 0 ? value : (double?)null;
        string? name = null;
        List<double> forecast = [];
        if (Swift.Obj(determination, "predBGs") is { } predBGs)
        {
            foreach (var type in (ReadOnlySpan<string>)["UAM", "COB", "IOB"])
            {
                if (Swift.Dbls(predBGs[type]) is { Count: > 0 } values)
                {
                    name = type;
                    forecast = values;
                    break;
                }
            }
        }
        CalibrationLoop = new CalibrationLoop(Swift.FromUnix(at), activity, isf, name, forecast);
    }
}
