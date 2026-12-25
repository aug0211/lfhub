using System.Globalization;
using System.Text.Json.Nodes;

namespace LFHub.Engine.State;

internal sealed partial class DeviceStatusState
{
    /// <summary>
    /// Fork: openaps.cgmSensors.activeSince of the latest Trio devicestatus, Unix seconds: when Trio
    /// last changed the Dexcom G6 sensor it loops from. Null when it never did, or reads another CGM.
    /// </summary>
    public double? SensorChangedAt { get; private set; }

    /// <summary>
    /// Fork: openaps.cgmSensors.activeSessionStart, Unix seconds: when the session of the sensor Trio
    /// loops from started. Null when Trio does not say.
    /// </summary>
    public double? SensorSessionStart { get; private set; }

    /// <summary>Fork: read from every openaps document, a failed loop's included.</summary>
    private void NoteSensors(JsonObject openaps)
    {
        var sensors = Swift.Obj(openaps, "cgmSensors");
        SensorChangedAt = IsoSeconds(Swift.Str(sensors, "activeSince"));
        SensorSessionStart = IsoSeconds(Swift.Str(sensors, "activeSessionStart"));
    }

    /// <summary>An ISO 8601 date as Trio writes it, with or without fractions of a second (SensorChange.isoDate).</summary>
    internal static double? IsoSeconds(string? text) =>
        text is not null && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)
            ? (date.UtcDateTime - DateTime.UnixEpoch).TotalSeconds
            : null;
}
