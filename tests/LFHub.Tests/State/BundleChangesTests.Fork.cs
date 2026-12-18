using System.Text.Json.Nodes;
using LFHub.Engine.State;
using Microsoft.Extensions.Logging.Abstractions;

namespace LFHub.Tests.State;

/// <summary>
/// Fork: the bundle's changes since a version (<see cref="PatientState.BundleChanges"/>), which an open
/// app's long poll takes instead of every part again.
/// </summary>
public class BundleChangesTests
{
    private static readonly HttpClient Http = new();

    private static PatientState NewState() => new(Http, "https://ns.example.org", null, NullLogger.Instance);

    private static JsonObject Parts(JsonObject bundle) => bundle["parts"]!.AsObject();

    [Fact]
    public void Changes_SinceAVersion_GiveOnlyThePartsThatChangedAfterIt()
    {
        using var state = NewState();
        state.KeepPagerPart(1);
        state.KeepPeoplePart(1);
        var first = state.BundleChanges(0, null);
        Assert.True(first["full"]!.GetValue<bool>());
        Assert.Equal(2, Parts(first).Count);
        var version = first["version"]!.GetValue<long>();
        var epoch = first["epoch"]!.GetValue<string>();

        state.KeepPagerPart(2);
        var changes = state.BundleChanges(version, epoch);
        Assert.False(changes["full"]!.GetValue<bool>());
        Assert.Equal("pager", Assert.Single(Parts(changes)).Key);
        Assert.Equal(2, Parts(changes)["pager"]!["data"]!["change"]!.GetValue<long>());

        Assert.Empty(Parts(state.BundleChanges(changes["version"]!.GetValue<long>(), epoch)));
    }

    [Fact]
    public void Changes_NoRequestSaw_StillGo()
    {
        using var state = NewState();
        state.KeepPagerPart(1);
        state.KeepPeoplePart(1);
        var first = state.BundleChanges(0, null);
        var version = first["version"]!.GetValue<long>();

        state.KeepPeoplePart(2);
        state.KeepPeoplePart(3);
        state.KeepPagerPart(4);
        var changes = state.BundleChanges(version, first["epoch"]!.GetValue<string>());
        Assert.Equal(2, Parts(changes).Count);
        Assert.Equal(3, Parts(changes)["people"]!["data"]!["change"]!.GetValue<long>());
    }

    [Fact]
    public void Changes_ForAnotherCopy_OrAVersionNotReached_GiveEveryPart()
    {
        using var state = NewState();
        using var other = NewState();
        state.KeepPagerPart(1);
        state.KeepPeoplePart(1);
        var version = state.BundleVersion;
        Assert.NotEqual(state.BundleEpoch, other.BundleEpoch);

        var otherCopy = state.BundleChanges(version, other.BundleEpoch);
        Assert.True(otherCopy["full"]!.GetValue<bool>());
        Assert.Equal(2, Parts(otherCopy).Count);
        var ahead = state.BundleChanges(version + 5, state.BundleEpoch);
        Assert.True(ahead["full"]!.GetValue<bool>());
        Assert.Equal(2, Parts(ahead).Count);
    }
}
