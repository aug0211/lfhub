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
    /// Fork: keeps the voice clip of the page or reply <paramref name="pageId"/> with it, sealed as its
    /// message is, for its day, so the chat plays it.
    /// </summary>
    Task SetPagerVoiceAsync(Guid pageId, ReadOnlyMemory<byte> audio);

    /// <summary>Fork: the voice clip kept with the patient's page or reply; null for none.</summary>
    Task<byte[]?> PagerVoiceAsync(Guid patientId, Guid pageId);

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

    /// <summary>
    /// Fork: marks the patient's open page <paramref name="id"/> replaced by the newer page
    /// <paramref name="by"/>; true when this marked it.
    /// </summary>
    Task<bool> PagerMessageReplacedAsync(Guid patientId, Guid id, Guid by, DateTime at);

    /// <summary>
    /// Fork: marks the patient's open page <paramref name="id"/> expired, its window having ended by
    /// <paramref name="at"/>; true when this marked it.
    /// </summary>
    Task<bool> PagerMessageExpiredAsync(Guid patientId, Guid id, DateTime at);

    /// <summary>
    /// Fork: a delivery receipt for each person the page <paramref name="pageId"/> went to, by the
    /// hash of the token its push carried; the page is kept already.
    /// </summary>
    Task AddPagerReceiptsAsync(Guid pageId, IReadOnlyList<PagerReceiptToken> receipts);

    /// <summary>
    /// Fork: the page whose push carried the receipt with this hash reached its person. Known is false
    /// for a receipt the hub does not have; PatientId is the page's patient when this marked it
    /// delivered, null when it was already.
    /// </summary>
    Task<(bool Known, Guid? PatientId)> PagerDeliveredAsync(string tokenHash, DateTime at);

    /// <summary>
    /// Fork: the person <paramref name="personId"/> read the patient's pages and replies
    /// <paramref name="pageIds"/> that went to them, and so got them; how many they had not read before.
    /// </summary>
    Task<int> PagerReadAsync(Guid patientId, Guid personId, IReadOnlyCollection<Guid> pageIds, DateTime at);

    /// <summary>Fork: the receipts of the patient's pages and replies sent after <paramref name="since"/>.</summary>
    Task<List<PagerReceipt>> PagerReceiptsAsync(Guid patientId, DateTime since);

    /// <summary>
    /// Fork: the person's tapback on the page or reply <paramref name="pageId"/>, in place of any they put
    /// there before; null takes theirs off.
    /// </summary>
    Task SetPagerReactionAsync(Guid pageId, Guid personId, string personName, string? emoji, DateTime at);

    /// <summary>Fork: the tapbacks on the patient's pages and replies sent after <paramref name="since"/>.</summary>
    Task<List<PagerReaction>> PagerReactionsAsync(Guid patientId, DateTime since);

    /// <summary>Fork: the user's photo, by their phone's id: a small JPEG, in place of any before.</summary>
    Task SetUserPhotoAsync(Guid personId, byte[] photo, DateTime at);

    /// <summary>Fork: removes the user's photo; true when they had one.</summary>
    Task<bool> DeleteUserPhotoAsync(Guid personId);

    /// <summary>Fork: the user's photo and when it was set; null for none.</summary>
    Task<(byte[] Photo, DateTime At)?> UserPhotoAsync(Guid personId);

    /// <summary>Fork: when each of the patient's users with a photo set it, by their phone's id.</summary>
    Task<Dictionary<Guid, DateTime>> UserPhotoTimesAsync(Guid patientId);
}

/// <summary>Fork: a receipt to keep for a person a page goes to: the hash of the token its push carries.</summary>
public sealed record PagerReceiptToken(Guid PersonId, string PersonName, string TokenHash);

/// <summary>
/// Fork: how a page or reply went for one person it went to: when one of their devices got it, and
/// when they read it: opened its alert, answered it, or saw it in the conversation.
/// </summary>
public sealed record PagerReceipt(Guid PageId, Guid PersonId, string PersonName, DateTime? DeliveredAt,
    DateTime? ReadAt);

/// <summary>Fork: a person's tapback on a page or reply, as Messages' are: one each, the latest.</summary>
public sealed record PagerReaction(Guid PageId, Guid PersonId, string PersonName, string Emoji, DateTime At);

/// <summary>
/// Fork: a Pager page, or a reply to one, as LF Hub keeps it, for a day. A page is open until one
/// of the people it went to marks it done, its sender cancels it, a newer page replaces it, or its
/// window ends; a reply is never done.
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
/// <param name="ExpiresAt">When its window ends; null for a page open until someone takes it, or with no window.</param>
/// <param name="UntilTaken">An ask, as "I need help": open until someone takes it, never replaced.</param>
/// <param name="ReplacedBy">The newer page that replaced it; null unless one did.</param>
/// <param name="ExpiredAt">When the hub found its window over and told the people it went to.</param>
public sealed record PagerMessage(Guid Id, Guid PatientId, Guid FromId, string FromName, Guid? To, Guid? About,
    bool Reply, string? Text, int? VoiceMs, DateTime SentAt, Guid? DoneBy = null, string? DoneByName = null,
    DateTime? DoneAt = null, DateTime? CanceledAt = null, DateTime? ExpiresAt = null, bool UntilTaken = false,
    Guid? ReplacedBy = null, DateTime? ReplacedAt = null, DateTime? ExpiredAt = null)
{
    /// <summary>
    /// A page still to act on at <paramref name="now"/>: not a reply, and neither done, canceled,
    /// replaced nor past its window.
    /// </summary>
    public bool IsOpen(DateTime now) => !Reply && DoneBy is null && CanceledAt is null && ReplacedBy is null
        && ExpiredAt is null && !(ExpiresAt <= now);

    /// Leaves the message out, so one that is logged or printed never shows what it said.
    public override string ToString() =>
        $"PagerMessage {{ Id = {Id}, FromId = {FromId}, To = {To}, About = {About}, Reply = {Reply}, " +
        $"Text = {(Text is null ? "none" : "given")}, SentAt = {SentAt:O}, DoneBy = {DoneBy}, " +
        $"CanceledAt = {CanceledAt:O}, ExpiresAt = {ExpiresAt:O}, UntilTaken = {UntilTaken}, " +
        $"ReplacedBy = {ReplacedBy}, ExpiredAt = {ExpiredAt:O} }}";
}
