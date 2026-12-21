using LFHub.Engine.Alarms;
using static LFHub.Tests.Alarms.AlarmTestKit;

namespace LFHub.Tests.Alarms;

/// Fork: an alert carries the name its alarm was given (AlarmTitle).
public class AlarmTitleTests
{
    [Fact]
    public void RenamedAlarm_IsTitledWithItsName()
    {
        var stuck = A(AlarmType.High, a => a.Name = " Stuck High BG Alert ");
        var f = Eval([stuck], Data(T0, [195, 200]), T0).Fire!;
        Assert.Equal("Stuck High BG Alert", f.Title);
        Assert.Null(f.Body);
    }

    [Fact]
    public void AlarmNamedForItsType_KeepsTheTypeTitle()
    {
        Assert.Equal("High BG Alert", Eval([A(AlarmType.High)], Data(T0, [195, 200]), T0).Fire!.Title);
        var blank = A(AlarmType.High, a => a.Name = "  ");
        Assert.Equal("High BG Alert", Eval([blank], Data(T0, [195, 200]), T0).Fire!.Title);
    }

    [Fact]
    public void RenamedAlarm_PhaseTitleLeadsTheBody()
    {
        var ending = Data(T0, with: d => d with
        {
            LatestOverrideStart = T0.AddHours(-1),
            LatestOverrideEnd = null,
            ActiveOverrideEnd = T0.AddMinutes(10),
        });

        var named = A(AlarmType.OverrideEnd, a => { a.PredictiveMinutes = 15; a.Name = "Exercise override"; });
        var f = Eval([named], ending, T0).Fire!;
        Assert.Equal("Exercise override", f.Title);
        Assert.Equal("Override Ending Soon", f.Body);

        var unnamed = A(AlarmType.OverrideEnd, a => a.PredictiveMinutes = 15);
        var g = Eval([unnamed], ending, T0).Fire!;
        Assert.Equal("Override Ending Soon", g.Title);
        Assert.Null(g.Body);
    }

    [Fact]
    public void Body_PhaseTitleOnItsOwnLineBeforeTheRest()
    {
        var named = A(AlarmType.OverrideEnd, a => a.Name = "Mine");
        Assert.Equal("Soon\nRest", AlarmTitle.Body(named, "Soon", "Rest"));
        Assert.Equal("Rest", AlarmTitle.Body(named, null, "Rest"));
        Assert.Equal("Rest", AlarmTitle.Body(A(AlarmType.OverrideEnd), "Soon", "Rest"));
    }
}
