namespace LFHub.Engine;

/// <summary>
/// Fork: the moment Trio changed the Dexcom G6 sensor it loops from (openaps.cgmSensors.activeSince in
/// its devicestatus), as LoopFollow's SensorChange.swift. Two sensors on one person differ by a few
/// mg/dL at best and by tens at worst, so the step from one to the other is not a change in glucose:
/// no delta is taken across it. Every reading before that moment is the old sensor's, every reading
/// from it on the new one's.
/// </summary>
public static class SensorChange
{
    /// <summary>Shown in place of a delta where there is none (SensorChange.noDeltaText).</summary>
    public const string NoDeltaText = "—";

    /// <summary>
    /// Whether the step from the reading at <paramref name="previous"/> to the one at
    /// <paramref name="newest"/> goes from one sensor to the other. Unix seconds.
    /// </summary>
    public static bool IsBetween(double previous, double newest, double? changedAt) =>
        changedAt is { } changed && previous < changed && newest >= changed;

    public static bool IsBetween(DateTime previous, DateTime newest, DateTime? changedAt) =>
        changedAt is { } changed && previous < changed && newest >= changed;
}
