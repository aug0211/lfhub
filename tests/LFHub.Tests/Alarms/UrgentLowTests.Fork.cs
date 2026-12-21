using LFHub.Engine;
using LFHub.Engine.Alarms;
using static LFHub.Tests.Alarms.AlarmTestKit;

namespace LFHub.Tests.Alarms;

/// <summary>
/// Fork: the Urgent Low rule of a Low alarm with "Use raw BG too": it fires when the smoothed value or
/// the raw reading is low; with smoothing on and the newest raw reading unknown, it checks the smoothed
/// value against a limit 10 mg/dL (0.6 mmol/L) higher; without smoothing it is a plain Low alarm.
/// </summary>
public class UrgentLowTests
{
    private static Alarm Low(double below = 55, bool useRaw = true, Action<Alarm>? edit = null) => A(AlarmType.Low, a =>
    {
        a.Name = "Urgent Low";
        a.BelowBG = below;
        a.UseRawBG = useRaw;
        edit?.Invoke(a);
    });

    /// Readings oldest first, the newest a minute ago, each with its raw value (null: unknown).
    private static AlarmData Readings(int[] sgv, int?[] raw, bool smoothingOn = true) =>
        Data(T0, sgv, d => d with
        {
            SmoothingOn = smoothingOn,
            BgReadings = d.BgReadings.Select((g, i) => g with { RawSgv = raw[i] }).ToList(),
        });

    [Fact]
    public void FiresOnTheRawReading_WhileTheSmoothedValueIsAboveTheLimit()
    {
        var urgent = Low();
        var data = Readings([70, 61], [66, 52]);

        var fire = Eval([urgent], data, T0).Fire;
        Assert.NotNull(fire);
        Assert.Equal(urgent.Id, fire.AlarmId);
        Assert.Equal("Urgent Low: raw 52, smoothed 61", fire.Body);
        Assert.Equal("Urgent Low", fire.Title); // its own name (AlarmTitle)
    }

    [Fact]
    public void APlainLowAlarm_ChecksOnlyTheSmoothedValue()
    {
        var plain = Low(useRaw: false);
        Assert.Null(Eval([plain], Readings([70, 61], [66, 52]), T0).Fire);
        Assert.True(Fires(Eval([plain], Readings([70, 54], [66, 52]), T0), plain));
        Assert.Null(Eval([plain], Readings([70, 54], [66, 52]), T0).Fire!.Body);
    }

    [Fact]
    public void FiresOnTheSmoothedValue_WhileTheRawReadingIsAboveTheLimit()
    {
        var urgent = Low();
        var fire = Eval([urgent], Readings([70, 54], [66, 58]), T0).Fire;
        Assert.NotNull(fire);
        Assert.Equal("Urgent Low: raw 58, smoothed 54", fire.Body);
    }

    [Fact]
    public void RawUnavailable_ChecksTheSmoothedValueAgainstALimit10Higher()
    {
        var urgent = Low();
        var fire = Eval([urgent], Readings([70, 63], [66, null]), T0).Fire;
        Assert.NotNull(fire);
        Assert.Equal("Urgent Low: smoothed 63, raw BG unavailable, limit raised by 10 mg/dL", fire.Body);

        Assert.True(Fires(Eval([urgent], Readings([70, 65], [66, null]), T0), urgent));
        Assert.Null(Eval([urgent], Readings([70, 66], [66, null]), T0).Fire);
        // The raw reading before the newest one does not count: only the smoothed values are checked.
        Assert.Null(Eval([urgent], Readings([70, 66], [40, null]), T0).Fire);
    }

    [Fact]
    public void RawUnavailable_InMmol_RaisesTheLimitBy0Point6()
    {
        // 55 mg/dL reads 3.1 mmol/L; raised by 0.6 it is 3.7, which 66 and 67 mg/dL read as, and 68 does not.
        var urgent = Low();
        var fire = Eval([urgent], Readings([80, 66], [80, null]), T0, mmol: true).Fire;
        Assert.NotNull(fire);
        Assert.Equal("Urgent Low: smoothed 3.7, raw BG unavailable, limit raised by 0.6 mmol/L", fire.Body);
        Assert.True(Fires(Eval([urgent], Readings([80, 67], [80, null]), T0, mmol: true), urgent));
        Assert.Null(Eval([urgent], Readings([80, 68], [80, null]), T0, mmol: true).Fire);
    }

    [Fact]
    public void WithoutSmoothing_AnUnknownRawReadingRaisesNothing()
    {
        // Dexcom Share without Trio smoothing: the value is the raw reading.
        var urgent = Low();
        Assert.Null(Eval([urgent], Readings([70, 60], [null, null], smoothingOn: false), T0).Fire);
        var fire = Eval([urgent], Readings([70, 55], [null, null], smoothingOn: false), T0).Fire;
        Assert.NotNull(fire);
        Assert.Null(fire.Body);
    }

    [Theory]
    [InlineData(new[] { 90, 78 })]
    [InlineData(new[] { 90, 85 })]
    [InlineData(new[] { 60, 56, 54 })]
    [InlineData(new[] { 50, 52 })]
    [InlineData(new[] { 70, 0 })]
    public void AnOlderTrio_FiresExactlyAsAPlainLowAlarm(int[] sgv)
    {
        // An older Trio uploads no rawSgv or sgvKind: each raw reading is its sgv, and smoothing is off.
        var raw = sgv.Select(v => (int?)v).ToArray();
        foreach (var edit in new Action<Alarm>[]
                 {
                     _ => { },
                     a => a.PersistentMinutes = 10,
                     a => a.SuppressIfRising = true,
                 })
        {
            var urgent = Low(80, edit: edit);
            var plain = Low(80, useRaw: false, edit: edit);
            plain.Id = urgent.Id;
            var withRule = Eval([urgent], Readings(sgv, raw, smoothingOn: false), T0).Fire;
            var without = Eval([plain], Readings(sgv, raw, smoothingOn: false), T0).Fire;
            Assert.Equal(without is null, withRule is null);
            if (withRule is not null) Assert.Equal(without!.Body, withRule.Body);
        }
    }

    [Fact]
    public void TheRawCheck_KeepsTheAlarmsPersistence()
    {
        var urgent = Low(edit: a => a.PersistentMinutes = 10);
        Assert.True(Fires(Eval([urgent], Readings([70, 62, 61], [66, 53, 52]), T0), urgent));
        Assert.Null(Eval([urgent], Readings([70, 62, 61], [66, 60, 52]), T0).Fire);
    }

    [Fact]
    public void TheRuleRunsOnlyWhenAsked()
    {
        var plain = A(AlarmType.Low, a => a.BelowBG = 55);
        Assert.Null(plain.UseRawBG);
        Assert.Null(Eval([plain], Readings([70, 63], [66, null]), T0).Fire);
    }

    private static AlarmState ClearedCurrent(AlarmState state)
    {
        var copy = state.Clone();
        copy.CurrentAlarmId = null;
        return copy;
    }

    [Fact]
    public void WhatTheCheckLastKnew_StandsInForADayWhenItCannotTell()
    {
        var urgent = Low();
        // A check that knows Trio smooths.
        var known = Eval([urgent], Data(T0, [90, 88], d => d with { SmoothingOn = true, SmoothingKnown = true }), T0);
        Assert.Null(known.Fire);
        Assert.True(known.State.RememberedSmoothingOn);

        // After a restart with Nightscout down, Share fills in: no devicestatus, no tags, no raw reading.
        AlarmData Share(DateTime now) => Data(now, [70, 63], d => d with
        {
            BgReadings = [.. d.BgReadings.Select(g => g with { RawSgv = null })],
        });
        var t1 = T0.AddHours(2);
        var restarted = Eval([urgent], Share(t1), t1, ClearedCurrent(known.State).Checked(t1));
        Assert.True(Fires(restarted, urgent));
        Assert.Equal("Urgent Low: smoothed 63, raw BG unavailable, limit raised by 10 mg/dL", restarted.Fire!.Body);

        var t2 = T0.AddHours(25);
        Assert.Null(Eval([urgent], Share(t2), t2, ClearedCurrent(known.State).Checked(t2)).Fire);
    }

    [Fact]
    public void UseRawBG_IsReadAndWritten_AndAbsentStaysUnset()
    {
        var urgent = Low();
        var json = AlarmSettingsJson.Serialize([urgent], new AlarmConfiguration(), "x");
        Assert.Contains("\"useRawBG\":true", json, StringComparison.Ordinal);
        Assert.True(AlarmSettingsJson.Parse(json).Alarms[0].UseRawBG);

        var plain = A(AlarmType.Low);
        var plainJson = AlarmSettingsJson.Serialize([plain], new AlarmConfiguration(), "x");
        Assert.DoesNotContain("useRawBG", plainJson, StringComparison.Ordinal);
        Assert.Null(AlarmSettingsJson.Parse(plainJson).Alarms[0].UseRawBG);
    }
}
