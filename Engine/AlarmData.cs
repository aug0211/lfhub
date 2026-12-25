namespace LFHub.Engine;

// Mirrors LoopFollow's alarm input (Alarm/AlarmData.swift and its element
// types). All times are UTC; series are oldest first.

/// <param name="RawSgv">Fork: the raw CGM reading when Sgv is Trio's smoothed value; null when unknown.</param>
public sealed record GlucoseValue(int Sgv, DateTime Date, int? RawSgv = null);

public sealed record BolusEntry(double Units, DateTime Date);

public sealed record CarbSample(double Grams, DateTime Date);

public sealed record BatterySample(double Level, DateTime Timestamp);

public sealed record AlarmData
{
    /// The latest 24 readings.
    public required IReadOnlyList<GlucoseValue> BgReadings { get; init; }
    /// The forward series the low alarm looks ahead in, at 5-minute spacing.
    public required IReadOnlyList<GlucoseValue> PredictionData { get; init; }
    public DateTime? ExpireDate { get; init; }
    public DateTime? LastLoopTime { get; init; }
    public DateTime? LatestOverrideStart { get; init; }
    public DateTime? LatestOverrideEnd { get; init; }
    public DateTime? LatestTempTargetStart { get; init; }
    public DateTime? LatestTempTargetEnd { get; init; }
    /// Scheduled end of the active override, when known in advance.
    public DateTime? ActiveOverrideEnd { get; init; }
    /// Scheduled end of the active temp target, when known in advance.
    public DateTime? ActiveTempTargetEnd { get; init; }
    public double? RecBolus { get; init; }
    public double? Cob { get; init; }
    public DateTime? SageInsertTime { get; init; }
    public DateTime? PumpInsertTime { get; init; }
    public double? LatestPumpVolume { get; init; }
    public double? Iob { get; init; }
    public required IReadOnlyList<BolusEntry> RecentBoluses { get; init; }
    public double? LatestBattery { get; init; }
    public bool? LatestBatteryIsCharging { get; init; }
    public double? LatestPumpBattery { get; init; }
    public required IReadOnlyList<BatterySample> BatteryHistory { get; init; }
    public required IReadOnlyList<CarbSample> RecentCarbs { get; init; }
    public double? DbSizePercentage { get; init; }
    /// <summary>Fork: the check the Calibration Opportunity alarm reads, one for all the patient's devices; null without data for it.</summary>
    public LFHub.Engine.Alarms.CalibrationCheck? Calibration { get; init; }
    /// <summary>
    /// Fork: Trio smooths glucose: its latest devicestatus says so, or recent readings are smoothed. With
    /// it on and the newest reading's raw value unknown, the Urgent Low rule raises its limit.
    /// </summary>
    public bool SmoothingOn { get; init; }
    /// <summary>
    /// Fork: whether this data can tell if Trio smooths: a devicestatus said, or recent readings carry
    /// Trio's sgvKind. When it cannot, the check uses what it last knew (UrgentLow.Remember).
    /// </summary>
    public bool SmoothingKnown { get; init; }
    /// <summary>
    /// Fork: when Trio last changed the sensor it loops from; null when it never did. The step from a
    /// reading before it to one from it on is no change in glucose (<see cref="SensorChange"/>).
    /// </summary>
    public DateTime? SensorChangedAt { get; init; }
    /// The unit the BG alarms compare in: true for mmol/L, false for mg/dL.
    public bool Mmol { get; init; }

    /// <summary>Fork: whether the step from <paramref name="previous"/> to <paramref name="newest"/> goes from one of Trio's sensors to the other.</summary>
    public bool IsAcrossSensors(GlucoseValue previous, GlucoseValue newest) =>
        SensorChange.IsBetween(previous.Date, newest.Date, SensorChangedAt);

    /// Rounds a mg/dL value to the precision shown in the alarm's unit, so a
    /// threshold and a reading that display the same compare equal.
    public double ToDisplayPrecision(double mgdl) => GlucoseConversion.ToDisplayPrecision(mgdl, Mmol);
}

/// GlucoseConversion.swift.
public static class GlucoseConversion
{
    public const double MmolToMgdl = 18.01559;
    public const double MgdlToMmol = 1.0 / MmolToMgdl;

    /// Rounds a mg/dL value to the precision it is shown at: whole mg/dL, or one-decimal mmol/L.
    /// Lines picked in mmol/L are stored as fractional mg/dL, so both units need rounding.
    public static double ToDisplayPrecision(double mgdl, bool mmol) => mmol
        ? Math.Round(mgdl * MgdlToMmol * 10, MidpointRounding.AwayFromZero) / 10
        : Math.Round(mgdl, MidpointRounding.AwayFromZero);
}
