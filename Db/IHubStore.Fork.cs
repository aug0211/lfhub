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

    /// <summary>
    /// Fork: uses a delivery receipt up, as POST /v1/receipt/{token} does, and marks its alarm
    /// delivered; for a Mac, whose alarms count as delivered once APNs takes them. Null for a receipt
    /// that is unknown, used or expired.
    /// </summary>
    Task<(Guid DeviceId, Guid AlarmId, bool Recorded)?> RedeemReceiptAsync(string tokenHash, DateTime at);

    /// <summary>
    /// Fork: keeps a Pager page or reply, and lets go of the patient's that were sent before
    /// <paramref name="keepSince"/>.
    /// </summary>
    Task AddPagerMessageAsync(PagerMessage message, DateTime keepSince);

    /// <summary>Fork: the patient's Pager pages and replies sent after <paramref name="since"/>, oldest first.</summary>
    Task<List<PagerMessage>> PagerMessagesAsync(Guid patientId, DateTime since);

    /// <summary>Fork: one of the patient's Pager pages or replies; null when there is none.</summary>
    Task<PagerMessage?> PagerMessageAsync(Guid patientId, Guid id);

    /// <summary>
    /// Fork: marks the patient's page <paramref name="id"/> done by <paramref name="by"/>, unless it is a
    /// reply, or done or canceled already; true when this marked it.
    /// </summary>
    Task<bool> PagerMessageDoneAsync(Guid patientId, Guid id, Guid by, string byName, DateTime at);

    /// <summary>
    /// Fork: marks the patient's page <paramref name="id"/> canceled, by its sender, unless it is a
    /// reply, or done or canceled already; true when this marked it.
    /// </summary>
    Task<bool> PagerMessageCancelAsync(Guid patientId, Guid id, DateTime at);
}

/// <summary>
/// Fork: a Pager page, or a reply to one, as LF Hub keeps it, for a day. A page is open until one
/// of the people it went to marks it done, or its sender cancels it; a reply is never done.
/// </summary>
/// <param name="FromId">The person who sent it: their phone's device id, or the watch's own with no phone naming it.</param>
/// <param name="FromName">That device's name on the hub, when it was sent.</param>
/// <param name="To">The person it went to; null for everyone.</param>
/// <param name="About">The page a reply answers; null for a page, and for a reply whose page is gone.</param>
/// <param name="Reply">A reply, not a page.</param>
/// <param name="Text">The short message; null for none. Kept sealed, and never logged.</param>
/// <param name="VoiceMs">The length of the voice message it came with; null for none.</param>
/// <param name="DoneBy">The person who marked it done; null while it is open.</param>
/// <param name="CanceledAt">When its sender canceled it; null unless they did.</param>
public sealed record PagerMessage(Guid Id, Guid PatientId, Guid FromId, string FromName, Guid? To, Guid? About,
    bool Reply, string? Text, int? VoiceMs, DateTime SentAt, Guid? DoneBy = null, string? DoneByName = null,
    DateTime? DoneAt = null, DateTime? CanceledAt = null)
{
    /// Leaves the message out, so one that is logged or printed never shows what it said.
    public override string ToString() =>
        $"PagerMessage {{ Id = {Id}, FromId = {FromId}, To = {To}, About = {About}, Reply = {Reply}, " +
        $"Text = {(Text is null ? "none" : "given")}, SentAt = {SentAt:O}, DoneBy = {DoneBy}, " +
        $"CanceledAt = {CanceledAt:O} }}";
}
