namespace LFHub.Engine.Alarms;

public sealed partial class AlarmState
{
    /// <summary>
    /// Fork: snoozes begun on the device's watch, by alarm, with when each ends. Each check applies
    /// them until the phone's own alarm upload carries them (HubEngine.ApplyWatchSnoozes). Replaced,
    /// never changed in place, since <see cref="Clone"/> shares it.
    /// </summary>
    public Dictionary<Guid, DateTime>? WatchSnoozes { get; set; }

    /// <summary>Fork: when the Calibration Opportunity alarm last fired.</summary>
    public DateTime? LastCalibrationOpportunityNotified { get; set; }
}
