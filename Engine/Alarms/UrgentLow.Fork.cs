using System.Globalization;
using static LFHub.Engine.GlucoseConversion;

namespace LFHub.Engine.Alarms;

/// <summary>
/// Fork: the Urgent Low rule, for a Low alarm with "Use raw BG too" on. With Trio smoothing glucose,
/// smoothing lags a fast fall, so the alarm fires when the smoothed value OR the raw CGM reading is low.
/// When smoothing is on and the newest reading's raw value is unknown (it came from Dexcom Share, which
/// carries only the smoothed value), it checks the smoothed value against a limit raised by 10 mg/dL
/// (0.6 mmol/L). Every other setting of the alarm (persistence, forecast, rising) applies as it is.
/// Without smoothing the raw reading is the value, and the alarm works exactly as a plain Low alarm.
/// </summary>
internal static class UrgentLow
{
    public const double RaisedMgdl = 10;
    public const double RaisedMmol = 0.6;

    /// Smoothing is on, and the newest reading's raw value is unknown.
    public static bool RawUnavailable(AlarmData data) =>
        data.SmoothingOn && data.BgReadings is [.., { RawSgv: null }];

    /// The limit, in mg/dL, checked against the smoothed value while the raw reading is unavailable.
    public static double RaisedLimit(double belowMgdl, bool mmol) =>
        belowMgdl + (mmol ? RaisedMmol * MmolToMgdl : RaisedMgdl);

    /// How long what a check last knew about smoothing stands in for a check that cannot tell.
    public static readonly TimeSpan RememberFor = TimeSpan.FromHours(24);

    public static bool Evaluate(LowBGCondition low, Alarm alarm, AlarmData data, DateTime now, AlarmState state,
        out string? title)
    {
        var plain = alarm.Clone();
        plain.UseRawBG = false;
        if (RawUnavailable(data))
        {
            if (plain.BelowBG is { } below) plain.BelowBG = RaisedLimit(below, data.Mmol);
            return low.Evaluate(plain, data, now, state, out title);
        }
        if (low.Evaluate(plain, data, now, state, out title)) return true;
        return low.Evaluate(plain, OnRaw(data), now, state, out title);
    }

    /// <summary>
    /// The check's smoothing state: as the data says when it can tell, which is remembered; else, within
    /// 24 hours, as last remembered. A restart while Nightscout is down then still knows Trio smooths.
    /// </summary>
    public static AlarmData Remember(AlarmData data, AlarmState state, DateTime now)
    {
        if (data.SmoothingKnown)
        {
            state.RememberedSmoothingOn = data.SmoothingOn;
            state.RememberedSmoothingAt = now;
            return data;
        }
        return !data.SmoothingOn && state.RememberedSmoothingOn == true
            && state.RememberedSmoothingAt is { } at && now - at <= RememberFor
                ? data with { SmoothingOn = true }
                : data;
    }

    /// The readings with each raw value in place of the smoothed one, where it is known.
    public static AlarmData OnRaw(AlarmData data) => data with
    {
        BgReadings = data.BgReadings.Select(g => g.RawSgv is { } raw ? g with { Sgv = raw } : g).ToList(),
    };

    /// <summary>
    /// The alert's text, saying why it fired: "Urgent Low: raw 52, smoothed 61", or, while the raw reading
    /// is unavailable, "Urgent Low: smoothed 63, raw BG unavailable, limit raised by 10 mg/dL". Null without
    /// smoothing, where the raw reading is the value, so an older Trio's alert reads as it always has.
    /// </summary>
    public static string? Body(Alarm alarm, AlarmData data, bool mmol)
    {
        if (alarm is not { Type: AlarmType.Low, UseRawBG: true } || data.BgReadings is not [.., var latest]) return null;
        var name = string.IsNullOrWhiteSpace(alarm.Name) ? "Urgent Low" : alarm.Name;
        if (RawUnavailable(data))
        {
            var raised = mmol ? RaisedMmol.ToString("0.0", CultureInfo.InvariantCulture) + " mmol/L" : $"{RaisedMgdl:0} mg/dL";
            return $"{name}: smoothed {Units(latest.Sgv, mmol)}, raw BG unavailable, limit raised by {raised}";
        }
        if (latest.RawSgv is not { } raw || raw == latest.Sgv) return null;
        return $"{name}: raw {Units(raw, mmol)}, smoothed {Units(latest.Sgv, mmol)}";
    }

    /// Localizer.toDisplayUnits: mg/dL whole, mmol/L to one decimal.
    private static string Units(int mgdl, bool mmol) => mmol
        ? Math.Round(mgdl * MgdlToMmol, 1, MidpointRounding.ToEven).ToString("0.0", CultureInfo.InvariantCulture)
        : mgdl.ToString(CultureInfo.InvariantCulture);
}
