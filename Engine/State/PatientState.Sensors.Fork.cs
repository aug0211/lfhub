namespace LFHub.Engine.State;

public sealed partial class PatientState
{
    /// <summary>
    /// Fork: Trio's word on its sensors counts while Trio is the app that loops, as LoopFollow's
    /// SensorSwapRemote.trioSensors: with another app's devicestatus the sensor's age and the delta are
    /// Nightscout's own.
    /// </summary>
    private bool TrioNamesItsSensors => _status.Device == "Trio";

    /// <summary>
    /// Fork: Storage.sageInsertTime, Unix seconds, 0 when unset. When Trio's devicestatus says when the
    /// session of the sensor it loops from started, that: Nightscout's newest Sensor Start is the other
    /// sensor's after a swap back (SAge.swift). To the second, as LoopFollow reads it.
    /// </summary>
    private double SageInsertTime =>
        TrioNamesItsSensors && _status.SensorSessionStart is { } start ? Math.Floor(start) : _treatments.SageInsertTime;

    /// <summary>
    /// Fork: when Trio last changed the sensor it loops from, Unix seconds; null when it never did. No
    /// delta is taken from a reading before it to one from it on (<see cref="SensorChange"/>).
    /// </summary>
    private double? SensorChangedAt => TrioNamesItsSensors ? _status.SensorChangedAt : null;
}
