namespace LFHub.Db;

public partial interface IHubStore
{
    /// <summary>Fork: the alarm handled on the device, as POST /v1/device/alarm/{id}/handled writes it.</summary>
    Task AlarmHandledAsync(Guid deviceId, Guid alarmId);

    /// <summary>
    /// Fork: a snooze of <paramref name="alarmId"/> begun on the device's watch, until
    /// <paramref name="until"/>, kept with the device's alarm state
    /// (<see cref="LFHub.Engine.Alarms.AlarmState.WatchSnoozes"/>). The alarm revision moves.
    /// </summary>
    Task WatchSnoozeAsync(Guid deviceId, Guid alarmId, DateTime until);

    /// <summary>
    /// Fork: the delivery receipt, by its hash, is kept and not used up yet: the push that carried
    /// it is unconfirmed.
    /// </summary>
    Task<bool> ReceiptOutstandingAsync(string tokenHash);
}
