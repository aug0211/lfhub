using LFHub.Engine;

namespace LFHub.Tests.Nightscout;

/// <summary>
/// Fork: the readings a Mac's BG widget graphs (<see cref="LFHub.Engine.State.PatientState.WidgetReadings"/>):
/// those of <see cref="HubEngine.WidgetGraph"/>, oldest first, in Unix seconds and mg/dL.
/// </summary>
public partial class DexcomShareTests
{
    [Fact]
    public async Task WidgetReadings_AreTheGraphsReadings_OldestFirst()
    {
        var clock = new Clock();
        var readings = new List<(DateTime At, int Sgv)>
        {
            (clock.Now.AddMinutes(-200), 100),
            (clock.Now.AddMinutes(-10), 120),
            (clock.Now.AddMinutes(-5), 125),
            (clock.Now, 130),
        };
        var state = NightscoutOnly(clock, NightscoutOf(readings));
        await state.RefreshAsync(false, DeleteCt);

        var graph = state.WidgetReadings(clock.Now - HubEngine.WidgetGraph);
        Assert.Equal([120.0, 125.0, 130.0], graph.Select(r => r!["mgdl"]!.GetValue<double>()).ToList());
        Assert.Equal(Unix(clock.Now), graph[graph.Count - 1]!["date"]!.GetValue<double>(), 2);
    }

    [Fact]
    public void WidgetReadings_NoneBeforeAFetch()
    {
        var clock = new Clock();
        var state = NightscoutOnly(clock, NightscoutOf([]));
        Assert.Empty(state.WidgetReadings(clock.Now - HubEngine.WidgetGraph));
    }
}
