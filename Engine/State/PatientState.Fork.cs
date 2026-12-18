namespace LFHub.Engine.State;

public sealed partial class PatientState
{
    private DateTime? _nightscoutNewest;

    /// <summary>
    /// Fork: the time of the newest reading Nightscout has returned. The LoopFollow watch
    /// complication reads Nightscout itself, so this is the newest reading it can show.
    /// </summary>
    public DateTime? NightscoutNewest
    {
        get
        {
            lock (_lock) return _nightscoutNewest;
        }
    }

    /// <summary>
    /// Fork: the bundle's "pager" part, which moves whenever Pager's conversations change, so an open
    /// app's long poll ends at once and it reads them again. <paramref name="change"/> only ever grows.
    /// </summary>
    internal void KeepPagerPart(long change) =>
        KeepBundlePart("pager", new System.Text.Json.Nodes.JsonObject { ["change"] = change });

    /// <summary>
    /// Fork: the bundle's "people" part, which moves whenever a user's name or photo changes, so an
    /// open app reads the users again at once. <paramref name="change"/> only ever grows.
    /// </summary>
    internal void KeepPeoplePart(long change) =>
        KeepBundlePart("people", new System.Text.Json.Nodes.JsonObject { ["change"] = change });

    private void NoteNightscoutNewest(List<Reading> nsData)
    {
        if (nsData.Count == 0) return;
        var newest = Swift.FromUnix(nsData.Max(r => r.Date));
        lock (_lock)
        {
            if (_nightscoutNewest is not { } known || newest > known) _nightscoutNewest = newest;
        }
    }
}
