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
