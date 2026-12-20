using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using System.Text;
using System.Text.Json.Nodes;
using LFHub.Apns;
using LFHub.Db;
using LFHub.Engine.Alarms;

namespace LFHub.Engine;

/// <summary>
/// Fork: Pager. A family member pages one person or everyone, from the watch app. A person is one
/// of the patient's phones; the watch a phone names in its client settings is part of that person.
/// A page rings the person's phone, and iOS shows it there or on their watch, as it does any iPhone
/// app's alert: on the phone while it is unlocked, on the watch while the phone is locked and the watch
/// is worn and unlocked, near the phone or not. Fork: when the phone does not say it got the page within
/// <see cref="PhoneReceiptWait"/>, as one that is off, dead or out of reach does not, or the push to it
/// fails, the person's watch gets it (<see cref="WaitForPhoneAsync"/>). A ❓ nudge, which asks again, goes
/// to the phone and the watch at once. Their Macs get a quiet copy, a banner with no sound, that never
/// counts as delivered (<see cref="PageDeviceAsync"/>). A phone or watch that allows critical
/// alerts gets the page as one, so it sounds through silent mode. A page may bring a voice clip,
/// which the hub keeps for the people it went to (<see cref="TryGetVoiceClip"/>).
/// <para>
/// The hub keeps each page, and each reply to one, for a day (<see cref="MessageLifetime"/>). A page
/// is open until one of the people it went to marks it done (<see cref="PageDoneAsync"/>): its sender
/// then gets "User: ✅ Done", as loud as a page, and the page's alert, where the others got it, reads
/// as done. Until then its sender can cancel it (<see cref="PageCancelAsync"/>): where the people it
/// went to got it, its alert reads as canceled, quietly. A reply is never done.
/// </para>
/// </summary>
public sealed partial class HubEngine
{
    /// <param name="Me">The person who asked: the phone itself, or the phone that names the watch that asked.</param>
    /// <param name="HasWatch">A watch is named by the phone and takes pushes.</param>
    public sealed record PagerPerson(Guid Id, string Name, bool Me, bool HasWatch);

    /// <param name="Known">The person paged is one of the patient's; false for an unknown id or the sender.</param>
    /// <param name="Reached">The people whose watch or phone took the page.</param>
    /// <param name="People">The people it went to.</param>
    public sealed record PageOutcome(bool Known, int Reached, int People, DateTime At)
    {
        /// The page came from a Mac no one has claimed, which pages for no one.
        public bool Unclaimed { get; init; }
    }

    /// <summary>
    /// Fork: how long a page stays open: for its window, from a Pager preset ("Take 1 tab": 5 minutes),
    /// or, for an ask as "I need help", until someone takes it. Null for neither: open until done.
    /// </summary>
    /// <param name="Window">How long it is open for; null for no window.</param>
    /// <param name="UntilTaken">Open until someone takes it; never replaced, and with no window.</param>
    public sealed record PageLife(TimeSpan? Window, bool UntilTaken);

    /// <summary>A voice clip a page brings: AAC in an MP4 container, as the watch records it.</summary>
    /// <param name="Ms">How long it plays, in milliseconds, as the sender gave it.</param>
    public sealed record VoiceClip(ReadOnlyMemory<byte> Audio, int Ms);

    /// <param name="TokenHash">The SHA-256 of the clip's token; the token itself is not kept.</param>
    /// <param name="Order">When it was kept, among the clips, for dropping the oldest.</param>
    private sealed record HeldClip(ReadOnlyMemory<byte> Audio, int Ms, byte[] TokenHash, DateTime ExpiresAt, long Order);

    /// The most voice clips held at once; beyond it, the oldest go first.
    internal const int MaxVoiceClips = 200;

    /// <summary>
    /// Voice clips by id, in memory only, each for five minutes after its page
    /// (<see cref="PageVoice.Lifetime"/>). A restart of the hub, such as Heroku's daily dyno
    /// restart, drops them: a page whose clip is gone still rings, and its clip cannot be fetched.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, HeldClip> _voiceClips = new();

    private long _voiceClipOrder;

    /// Fork: how long the hub keeps pages and replies, for Pager's conversations and their Done.
    public static readonly TimeSpan MessageLifetime = TimeSpan.FromDays(1);

    public enum DoneOutcome
    {
        /// The page is now done, by the person who asked.
        Done,

        /// Someone had marked it done already; the message says who.
        AlreadyDone,

        /// No page with that id, or it is more than a day old, or it is a reply.
        Unknown,

        /// The person who asked is not one of those it went to.
        NotYours,

        /// Its sender canceled it.
        Canceled,

        /// A newer page replaced it, or its window ended: no longer one to act on.
        Ended,
    }

    public enum CancelOutcome
    {
        /// The page is now canceled.
        Canceled,

        /// It was canceled already.
        AlreadyCanceled,

        /// One of the people it went to had marked it done; the message says who.
        AlreadyDone,

        /// No page with that id, or it is more than a day old, or it is a reply.
        Unknown,

        /// The person who asked did not send it.
        NotYours,
    }

    /// <param name="Message">The page as it stands after; null when it is unknown.</param>
    public sealed record PageCancel(CancelOutcome Outcome, PagerMessage? Message);

    /// <param name="Message">The page as it stands after; null when it is unknown.</param>
    public sealed record PageDone(DoneOutcome Outcome, PagerMessage? Message);

    /// <param name="Me">The person who asked; null for a watch no phone names.</param>
    /// <param name="Messages">The pages that went to or came from them, or to everyone, and the replies to those, and to and from them, oldest first.</param>
    /// <param name="Receipts">How each of those went for each person it went to.</param>
    public sealed record PagerConversation(Guid? Me, IReadOnlyList<PagerMessage> Messages,
        IReadOnlyList<PagerReceipt>? Receipts = null, IReadOnlyList<PagerReaction>? Reactions = null);

    /// The patient's people: the phones, by their users' names, each with whether it names a watch.
    public async Task<List<PagerPerson>> PagerPeopleAsync(Device caller)
    {
        var devices = await _store.DevicesForPatientAsync(caller.PatientId);
        var me = PersonOf(caller, devices);
        var people = new List<PagerPerson>();
        foreach (var phone in Phones(devices))
            people.Add(new PagerPerson(phone.Id, UserName(phone), phone.Id == me, await LinkedWatchAsync(phone) is not null));
        return people;
    }

    /// <summary>
    /// Pages <paramref name="to"/>, or with null, everyone but the sender. The sender is the person
    /// of the device that asked (<see cref="PersonOf"/>), by their user's name (<see cref="UserName"/>).
    /// </summary>
    public Task<PageOutcome> PageAsync(Device sender, Guid? to, CancellationToken ct) =>
        PageAsync(sender, to, null, null, ct);

    /// <summary>
    /// Pages <paramref name="to"/>, or with null, everyone but the sender, as the overload without a
    /// clip does. With <paramref name="voice"/>, the hub keeps the clip and the page names it, with
    /// the token that fetches it, once the person paged is known.
    /// </summary>
    public Task<PageOutcome> PageAsync(Device sender, Guid? to, VoiceClip? voice, CancellationToken ct) =>
        PageAsync(sender, to, voice, null, ct);

    /// <summary>
    /// Pages <paramref name="to"/>, or with null, everyone but the sender, with a voice clip and a short
    /// message (<paramref name="text"/>, already cleaned) when they are given. The message is never logged.
    /// </summary>
    public Task<PageOutcome> PageAsync(Device sender, Guid? to, VoiceClip? voice, string? text,
        CancellationToken ct) =>
        PageAsync(sender, to, voice, text, null, ct);

    /// <summary>
    /// Pages as the overload without <paramref name="about"/> does; with it, the page is a reply to that
    /// page, which goes to one person (<paramref name="to"/>), or to everyone for a page to everyone (a
    /// nudge on it), and is never done. A reply to a page the hub no longer has still goes, on its own.
    /// </summary>
    public Task<PageOutcome> PageAsync(Device sender, Guid? to, VoiceClip? voice, string? text, Guid? about,
        CancellationToken ct) =>
        PageAsync(sender, to, voice, text, about, null, ct);

    /// <summary>
    /// Pages as the overload without <paramref name="life"/> does. Fork: a page (not a reply) is open
    /// for its window, or until someone takes it; one with words or a voice message replaces the open
    /// pages it supersedes (<see cref="ReplaceOpenAsync"/>), and its alert says so. Each person's alert
    /// carries their newest reading.
    /// </summary>
    public async Task<PageOutcome> PageAsync(Device sender, Guid? to, VoiceClip? voice, string? text,
        Guid? about, PageLife? life, CancellationToken ct)
    {
        var devices = await _store.DevicesForPatientAsync(sender.PatientId);
        var phones = Phones(devices);
        var from = PersonOf(sender, devices);
        var fromDevice = devices.FirstOrDefault(d => d.Id == from) ?? sender;
        var at = UtcNow;
        if (from is null && IsMac(sender)) return new PageOutcome(false, 0, 0, at) { Unclaimed = true };

        List<Device> targets;
        if (to is { } id)
        {
            if (id == from || phones.FirstOrDefault(p => p.Id == id) is not { } person)
                return new PageOutcome(false, 0, 0, at);
            targets = [person];
        }
        else
        {
            targets = phones.Where(p => p.Id != from).ToList();
        }

        var held = voice is null ? null : HoldVoiceClip(voice, at);
        Guid? replyTo = null;
        PagerMessage? answeredPage = null;
        if (about is { } aboutId)
        {
            // A reply to a reply answers the page that began it.
            var answered = await StoredMessageAsync(sender.PatientId, aboutId, at);
            replyTo = answered is null ? null : answered.About ?? answered.Id;
            answeredPage = answered is { About: { } pageId } ? await StoredMessageAsync(sender.PatientId, pageId, at) : answered;
        }
        var fromName = UserName(fromDevice);
        var untilTaken = about is null && life?.UntilTaken == true;
        DateTime? expiresAt = about is null && !untilTaken && life?.Window is { } window ? at + window : null;
        var page = new PagePush(Guid.NewGuid(), fromDevice.Id, fromName, to is null, at, held, text)
        {
            Kind = about is null ? PageKind.Page : PageKind.Reply,
            About = replyTo,
            ExpiresAt = expiresAt,
            UntilTaken = untilTaken,
        };
        await KeepMessageAsync(new PagerMessage(page.PageId, sender.PatientId, fromDevice.Id, fromName, to,
            replyTo, about is not null, text, held?.Ms, at, ExpiresAt: expiresAt, UntilTaken: untilTaken));
        if (voice is not null) await KeepVoiceAsync(page.PageId, voice);
        // Only a page from an app that gives it a window replaces, so an older app's pages go as before.
        if (about is null && life is { UntilTaken: false } && (text is not null || held is not null))
            page = page with { Replaces = await ReplaceOpenAsync(sender.PatientId, page, to, fromDevice.Id, devices, at, ct) };
        var receipts = await KeepReceiptsAsync(page.PageId, targets);
        var results = await Task.WhenAll(targets.Select(p => PagePersonAsync(p,
            (receipts.TryGetValue(p.Id, out var receipt) ? page with { Receipt = receipt } : page) with
            {
                Bg = PagerBg(p, at),
                OnOpenPage = RoleOn(answeredPage, p.Id, at),
            }, devices, ct)));
        RepageLater(sender.PatientId, page, receipts, targets.Select(t => t.Id).ToList()); // Fork: still unread a minute on, it goes again
        // A reply reads the page it answers.
        if (replyTo is { } answeredId && from is { } replier) await ReadQuietlyAsync(sender.PatientId, replier, answeredId, at);
        PagerChanged(sender.PatientId);
        var reached = results.Count(r => r);
        if (held is null)
            _log.LogInformation("Page {Page} from {Device} to {Target}: {Reached} of {Count} reached", page.PageId,
                sender.Id, to is null ? "everyone" : "one person", reached, targets.Count);
        else
            _log.LogInformation("Page {Page} from {Device} to {Target}: {Reached} of {Count} reached, with voice, {Seconds} s",
                page.PageId, sender.Id, to is null ? "everyone" : "one person", reached, targets.Count, held.Seconds);
        if (text is not null)
            _log.LogInformation("Page {Page} carried a message", page.PageId);
        if (about is not null)
            _log.LogInformation("Page {Page} replied to {About}", page.PageId, replyTo?.ToString() ?? "a page that is gone");
        return new PageOutcome(true, reached, targets.Count, at);
    }

    /// <summary>
    /// Fork: a newer page replaces the open pages it supersedes, so there is only ever one to act on: to
    /// one person, every open page to them, whoever sent it; to everyone, the sender's own open pages to
    /// everyone. An ask open until someone takes it is never replaced. Where the people those went to got
    /// them, each alert reads as replaced, quietly. The newest replaced one's message, or "a voice
    /// message", for the new page's alert; null when it replaced none with either.
    /// </summary>
    private async Task<string?> ReplaceOpenAsync(Guid patientId, PagePush page, Guid? to, Guid from,
        List<Device> devices, DateTime now, CancellationToken ct)
    {
        List<PagerMessage> all;
        try
        {
            all = await _store.PagerMessagesAsync(patientId, now - MessageLifetime);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Pages to replace by {Page} could not be read: {Message}", page.PageId, ex.Message);
            return null;
        }
        var older = all.Where(m => m.Id != page.PageId && m.IsOpen(now) && !m.UntilTaken
                && (to is { } person ? m.To == person : m.To is null && m.FromId == from))
            .OrderByDescending(m => m.SentAt).ToList();
        var by = page.Text ?? (page.Voice is not null ? "a voice message" : null);
        var phones = Phones(devices);
        string? replaced = null;
        foreach (var old in older)
        {
            if (!await _store.PagerMessageReplacedAsync(patientId, old.Id, page.PageId, now)) continue;
            replaced ??= old.Text ?? (old.VoiceMs is not null ? "a voice message" : null);
            var people = old.To is { } one ? phones.Where(p => p.Id == one) : phones.Where(p => p.Id != old.FromId);
            var push = new PagePush(old.Id, old.FromId, old.FromName, old.To is null, now, null, old.Text)
            {
                Kind = PageKind.Cancel,
                About = old.Id,
                Ended = PageEnd.Replaced,
                ReplacedBy = by,
            };
            foreach (var person in people.ToList())
                await UpdatePersonAsync(person, push, Guid.Empty, devices, ct);
            _log.LogInformation("Page {Page} replaced by {Newer}", old.Id, page.PageId);
        }
        return replaced;
    }

    /// <summary>Fork: a reading older than this is left out of a page's alert.</summary>
    private static readonly TimeSpan PagerBgFresh = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Fork: the patient's newest reading for a page's alert to <paramref name="phone"/>'s person, "BG 68
    /// ↓ -4", in their units, as their alarms show it; null without a fresh one.
    /// </summary>
    private string? PagerBg(Device phone, DateTime now)
    {
        if (!_runtimes.TryGetValue(phone.PatientId, out var rt) || rt.State.LatestReading is not { } reading
            || now - reading.At > PagerBgFresh)
            return null;
        var settings = ClientSettingsFor(phone);
        return rt.State.BuildAlarmData(settings, now) is { BgReadings.Count: > 0 } data
            ? $"BG {AlarmEvaluator.Subtitle(data, settings.Mmol, rt.State.LatestDirection).TrimEnd()}"
            : null;
    }

    /// <summary>
    /// Fork: the patient's pages whose window has ended with no one marking them done: each is marked
    /// expired and, where the people it went to got it, its alert reads "Expired. Don't act on it.",
    /// quietly. Run on each engine tick; never throws.
    /// </summary>
    internal async Task ExpirePagesAsync(Guid patientId, CancellationToken ct)
    {
        try
        {
            var now = UtcNow;
            var due = (await _store.PagerMessagesAsync(patientId, now - MessageLifetime))
                .Where(m => !m.Reply && m.ExpiresAt <= now && m.DoneBy is null && m.CanceledAt is null
                    && m.ReplacedBy is null && m.ExpiredAt is null)
                .ToList();
            if (due.Count == 0) return;
            var devices = await _store.DevicesForPatientAsync(patientId);
            var phones = Phones(devices);
            foreach (var page in due)
            {
                if (!await _store.PagerMessageExpiredAsync(patientId, page.Id, now)) continue;
                var people = page.To is { } one ? phones.Where(p => p.Id == one) : phones.Where(p => p.Id != page.FromId);
                var push = new PagePush(page.Id, page.FromId, page.FromName, page.To is null, now, null, page.Text)
                {
                    Kind = PageKind.Cancel,
                    About = page.Id,
                    Ended = PageEnd.Expired,
                };
                foreach (var person in people.ToList())
                    await UpdatePersonAsync(person, push, Guid.Empty, devices, ct);
                _log.LogInformation("Page {Page} expired with no one marking it done", page.Id);
            }
            PagerChanged(patientId);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Expiring pages failed: {Message}", ex.Message);
        }
    }

    /// <summary>
    /// Keeps a page or reply for a day. A page goes out even when it cannot be kept: it then has no
    /// Done, and its conversation does not show it.
    /// </summary>
    private async Task KeepMessageAsync(PagerMessage message)
    {
        try
        {
            await _store.AddPagerMessageAsync(message, message.SentAt - MessageLifetime);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Page {Page} could not be kept: {Message}", message.Id, ex.Message);
        }
    }

    /// <summary>
    /// Fork: keeps the page's voice clip with it for its day, so the chat plays it on any of the
    /// devices of the people who see it (<see cref="PagerVoiceAsync"/>). The page goes out even when
    /// its clip cannot be kept; its alert's clip comes from memory (<see cref="TryGetVoiceClip"/>).
    /// </summary>
    private async Task KeepVoiceAsync(Guid pageId, VoiceClip voice)
    {
        try
        {
            await _store.SetPagerVoiceAsync(pageId, voice.Audio);
        }
        catch (Exception ex)
        {
            _log.LogWarning("The voice clip of page {Page} could not be kept: {Message}", pageId, ex.Message);
        }
    }

    /// <summary>
    /// Fork: the voice clip of page or reply <paramref name="id"/>, for the person of
    /// <paramref name="caller"/> when their conversation shows it (<see cref="PagerConversationAsync"/>);
    /// null for one they do not see, one without a clip, and after its day.
    /// </summary>
    public async Task<byte[]?> PagerVoiceAsync(Device caller, Guid id)
    {
        var conversation = await PagerConversationAsync(caller);
        if (!conversation.Messages.Any(m => m.Id == id && m.VoiceMs is not null)) return null;
        return await _store.PagerVoiceAsync(caller.PatientId, id);
    }

    /// The patient's page or reply, while the hub keeps it; null after a day.
    private async Task<PagerMessage?> StoredMessageAsync(Guid patientId, Guid id, DateTime now) =>
        await _store.PagerMessageAsync(patientId, id) is { } message && message.SentAt > now - MessageLifetime
            ? message
            : null;

    /// <summary>
    /// Fork: Pager's tapbacks, on any message: ✅, which marks an open page done; ❓, which nudges, as
    /// loud as a page: whoever sent it, or, on one's own, those it went to; and 👍 and 👎, yes and no,
    /// which answer an open page from one it went to, as Done does (<see cref="Answers"/>).
    /// </summary>
    public static readonly IReadOnlyList<string> Tapbacks = ["✅", "❓", "👍", "👎"];

    /// <summary>
    /// Fork: the tapbacks that answer a page, yes or no, as "feel low?" asks: from one of the people an
    /// open page went to, one marks it done with the answer, and its sender is told it as loud as a
    /// Done, "User: 👍 Yes". Not on an ask, which only taking it ends.
    /// </summary>
    public static readonly IReadOnlyList<string> Answers = ["👍", "👎"];

    /// <summary>The tapback <paramref name="raw"/> is, its variation selector or not; null for none.</summary>
    public static string? Tapback(string raw)
    {
        var bare = raw.Trim().Replace("\uFE0F", "", StringComparison.Ordinal);
        return Tapbacks.FirstOrDefault(t => t.Replace("\uFE0F", "", StringComparison.Ordinal) == bare);
    }

    public enum ReactOutcome
    {
        Reacted,
        Removed,
        Unknown,
        NotYours,
    }

    /// <summary>
    /// The person of <paramref name="caller"/> puts tapback <paramref name="emoji"/> on page or reply
    /// <paramref name="id"/>, one they can see, in place of any of theirs there; null takes theirs off.
    /// As in Messages, whoever sent the message is told, or, on one's own, those it went to. Fork: ✅ on
    /// an open page marks it done instead, by whoever put it there; ❓ is a nudge, as loud as a page.
    /// </summary>
    public async Task<ReactOutcome> ReactAsync(Device caller, Guid id, string? emoji, CancellationToken ct)
    {
        var devices = await _store.DevicesForPatientAsync(caller.PatientId);
        var now = UtcNow;
        if (await StoredMessageAsync(caller.PatientId, id, now) is not { } message) return ReactOutcome.Unknown;
        if (PersonOf(caller, devices) is not { } me || message.FromId != me && message.To is { } to && to != me)
            return ReactOutcome.NotYours;
        var myName = UserName(devices.FirstOrDefault(d => d.Id == me) ?? caller);
        await _store.SetPagerReactionAsync(id, me, myName, emoji, now);
        PagerChanged(caller.PatientId);
        if (emoji is null) return ReactOutcome.Removed;

        if (emoji == "✅" && message.IsOpen(now))
        {
            if (message.FromId != me) await PageDoneAsync(caller, id, ct);
            else _ = await DoneBySenderAsync(caller, message, me, myName, devices, now, ct);
            return ReactOutcome.Reacted;
        }
        if (Answers.Contains(emoji) && message.IsOpen(now) && message.FromId != me && !message.UntilTaken)
        {
            await PageDoneAsync(caller, id, emoji, ct);
            return ReactOutcome.Reacted;
        }

        var phones = Phones(devices);
        var people = message.FromId != me ? phones.Where(p => p.Id == message.FromId)
            : message.To is { } one ? phones.Where(p => p.Id == one)
            : phones.Where(p => p.Id != me);
        var push = new PagePush(Guid.NewGuid(), me, myName, message.To is null, now, null, message.Text)
        {
            Kind = PageKind.Reaction,
            About = message.Id,
            Emoji = emoji,
            HadVoice = message.VoiceMs is not null,
            Loud = emoji == "❓",
        };
        foreach (var person in people.ToList())
            await PagePersonAsync(person, push with { OnOpenPage = RoleOn(message, person.Id, now) }, devices, ct);
        _log.LogInformation("Page {Page} got a tapback from {Device}", id, caller.Id);
        return ReactOutcome.Reacted;
    }

    /// <summary>
    /// Fork: the sender marks their own open page done with ✅, as when User's "I need help" is over:
    /// where the people it went to got it, its alert reads "Done by User", quietly.
    /// </summary>
    private async Task<bool> DoneBySenderAsync(Device caller, PagerMessage page, Guid me, string myName,
        List<Device> devices, DateTime now, CancellationToken ct)
    {
        if (!await _store.PagerMessageDoneAsync(caller.PatientId, page.Id, me, myName, now)) return false;
        PagerChanged(caller.PatientId);
        var phones = Phones(devices);
        var people = page.To is { } one ? phones.Where(p => p.Id == one) : phones.Where(p => p.Id != me);
        foreach (var person in people.ToList())
        {
            var update = new PagePush(page.Id, page.FromId, page.FromName, page.To is null, now, null, page.Text)
            {
                Kind = PageKind.Update,
                About = page.Id,
                DoneBy = me,
                DoneByName = myName,
            };
            await UpdatePersonAsync(person, update, caller.Id, devices, ct);
        }
        _log.LogInformation("Page {Page} done by its sender {Device}", page.Id, caller.Id);
        return true;
    }

    /// <summary>
    /// Fork: who <paramref name="person"/> is to <paramref name="page"/> while it is open, for the
    /// buttons on the alert of a reply or a tapback about it; <see cref="OpenPageRole.None"/> once it
    /// is not, or for a reply.
    /// </summary>
    private static OpenPageRole RoleOn(PagerMessage? page, Guid person, DateTime now) =>
        page is null || !page.IsOpen(now) ? OpenPageRole.None
        : page.FromId == person ? OpenPageRole.Sender
        : page.To is { } to && to != person ? OpenPageRole.None
        : page.UntilTaken ? OpenPageRole.AskRecipient
        : PageAlertText.IsQuestion(page.Text) ? OpenPageRole.QuestionRecipient
        : OpenPageRole.Recipient;

    /// Why a page could not be marked done after all, as the hub has it now.
    private static DoneOutcome LateOutcome(PagerMessage? current) => current switch
    {
        null => DoneOutcome.Unknown,
        { CanceledAt: not null } => DoneOutcome.Canceled,
        { DoneBy: null } => DoneOutcome.Ended,
        _ => DoneOutcome.AlreadyDone,
    };

    /// <summary>
    /// Marks page <paramref name="id"/> done, by the person of <paramref name="caller"/>, who must be one
    /// of those it went to. Its sender gets "User: ✅ Done" as they get a page, as loud; the people it
    /// went to get an update in place of its alert, quietly, except on the device that asked. Fork: its
    /// sender may close it too, as with ✅ on it (from the ✅ Done on a reply's alert).
    /// </summary>
    public Task<PageDone> PageDoneAsync(Device caller, Guid id, CancellationToken ct) =>
        PageDoneAsync(caller, id, null, ct);

    /// <summary>
    /// Marks page <paramref name="id"/> done as the overload without <paramref name="answer"/> does.
    /// Fork: with it, 👍 or 👎 (<see cref="Answers"/>), the page is answered yes or no, and its sender's
    /// Done and the others' updates say so.
    /// </summary>
    public async Task<PageDone> PageDoneAsync(Device caller, Guid id, string? answer, CancellationToken ct)
    {
        var devices = await _store.DevicesForPatientAsync(caller.PatientId);
        var now = UtcNow;
        if (await StoredMessageAsync(caller.PatientId, id, now) is not { Reply: false } page)
            return new PageDone(DoneOutcome.Unknown, null);
        if (PersonOf(caller, devices) is not { } me || page.FromId != me && page.To is { } to && to != me)
            return new PageDone(DoneOutcome.NotYours, page);
        if (page.DoneBy is not null) return new PageDone(DoneOutcome.AlreadyDone, page);
        if (page.CanceledAt is not null) return new PageDone(DoneOutcome.Canceled, page);
        if (!page.IsOpen(now)) return new PageDone(DoneOutcome.Ended, page);

        var myName = UserName(devices.FirstOrDefault(d => d.Id == me) ?? caller);
        if (page.FromId == me)
        {
            if (await DoneBySenderAsync(caller, page, me, myName, devices, now, ct))
                return new PageDone(DoneOutcome.Done, page with { DoneBy = me, DoneByName = myName, DoneAt = now });
            var latest = await StoredMessageAsync(caller.PatientId, id, now);
            return new PageDone(LateOutcome(latest), latest);
        }
        if (!await _store.PagerMessageDoneAsync(caller.PatientId, id, me, myName, now))
        {
            var current = await StoredMessageAsync(caller.PatientId, id, now);
            return new PageDone(LateOutcome(current), current);
        }
        var done = page with { DoneBy = me, DoneByName = myName, DoneAt = now };
        await ReadQuietlyAsync(caller.PatientId, me, id, now);
        PagerChanged(caller.PatientId);

        var toSender = false;
        if (devices.FirstOrDefault(d => d.Id == page.FromId) is { } sender)
        {
            var alert = new PagePush(Guid.NewGuid(), me, myName, false, now, null, page.Text)
            {
                Kind = PageKind.Done,
                About = page.Id,
                HadVoice = page.VoiceMs is not null,
                UntilTaken = page.UntilTaken,
                Emoji = answer,
            };
            toSender = await PagePersonAsync(sender, alert, devices, ct);
        }

        var phones = Phones(devices);
        var people = page.To is { } one ? phones.Where(p => p.Id == one) : phones.Where(p => p.Id != page.FromId);
        foreach (var person in people)
        {
            var update = new PagePush(page.Id, page.FromId, page.FromName, page.To is null, now, null, page.Text)
            {
                Kind = PageKind.Update,
                About = page.Id,
                DoneBy = me,
                DoneByName = person.Id == me ? "you" : myName,
                UntilTaken = page.UntilTaken,
                Emoji = answer,
            };
            await UpdatePersonAsync(person, update, caller.Id, devices, ct);
        }
        _log.LogInformation("Page {Page} done by {Device}; its sender {Reached}", page.Id, caller.Id,
            toSender ? "was told" : "could not be told");
        return new PageDone(DoneOutcome.Done, done);
    }

    /// <summary>
    /// Cancels page <paramref name="id"/>, which the person of <paramref name="caller"/> sent, while no one
    /// has marked it done. Where the people it went to got the page, its alert is replaced, quietly
    /// (the same collapse id), by "🚫 Dad: take 1 tab", "Canceled", so it no longer reads as one to act on.
    /// </summary>
    public async Task<PageCancel> PageCancelAsync(Device caller, Guid id, CancellationToken ct)
    {
        var devices = await _store.DevicesForPatientAsync(caller.PatientId);
        var now = UtcNow;
        if (await StoredMessageAsync(caller.PatientId, id, now) is not { Reply: false } page)
            return new PageCancel(CancelOutcome.Unknown, null);
        if ((PersonOf(caller, devices) ?? caller.Id) != page.FromId) return new PageCancel(CancelOutcome.NotYours, page);
        if (page.CanceledAt is not null) return new PageCancel(CancelOutcome.AlreadyCanceled, page);
        if (page.DoneBy is not null) return new PageCancel(CancelOutcome.AlreadyDone, page);
        if (!page.IsOpen(now)) return new PageCancel(CancelOutcome.AlreadyCanceled, page);
        if (!await _store.PagerMessageCancelAsync(caller.PatientId, id, now))
        {
            var current = await StoredMessageAsync(caller.PatientId, id, now);
            var outcome = current switch
            {
                null => CancelOutcome.Unknown,
                { DoneBy: not null } => CancelOutcome.AlreadyDone,
                _ => CancelOutcome.AlreadyCanceled,
            };
            return new PageCancel(outcome, current);
        }

        var phones = Phones(devices);
        var people = page.To is { } one
            ? phones.Where(p => p.Id == one).ToList()
            : phones.Where(p => p.Id != page.FromId).ToList();
        var push = new PagePush(page.Id, page.FromId, page.FromName, page.To is null, now, null, page.Text)
        {
            Kind = PageKind.Cancel,
            About = page.Id,
        };
        PagerChanged(caller.PatientId);
        var results = await Task.WhenAll(people.Select(p => UpdatePersonAsync(p, push, Guid.Empty, devices, ct)));
        _log.LogInformation("Page {Page} canceled by {Device}: {Reached} of {Count} told", page.Id, caller.Id,
            results.Count(r => r), people.Count);
        return new PageCancel(CancelOutcome.Canceled, page with { CanceledAt = now });
    }

    /// <summary>
    /// The page's update, or its cancel, where the person got the page: the devices of theirs it went
    /// to, as <see cref="UpdateWatchOrPhoneAsync"/> finds them, and their Macs; not to
    /// <paramref name="skip"/>, the device that marked it done, which dismissed the alert itself, nor to
    /// a device whose alert of it is gone (<see cref="AlertGone"/>). True when any of them took it, or
    /// had no alert left to replace.
    /// </summary>
    private async Task<bool> UpdatePersonAsync(Device phone, PagePush update, Guid skip, List<Device> devices,
        CancellationToken ct)
    {
        var reached = false;
        foreach (var mac in MacsOf(phone, devices).Where(m => m.Id != skip))
            reached |= AlertGone(update.PageId, mac.Id) || await PageDeviceAsync(mac, update, ct);
        try
        {
            reached |= await UpdateWatchOrPhoneAsync(phone, update, skip, ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning("The update of page {Page} to {Device} failed: {Message}", update.PageId, phone.Id,
                ex.Message);
        }
        return reached;
    }

    /// <summary>
    /// Fork: a page's update for the person, in place of its alert, quietly: to the phone, whose alert
    /// iOS may show on the watch too, and to the watch when the watch got the page itself, as when the
    /// phone did not take it in time. A device that marked it done, or whose alert of it is gone, gets
    /// nothing, so an update never adds an alert where there was none. When the hub does not know where
    /// the page went, as after a restart, to the phone, where a page goes.
    /// </summary>
    private async Task<bool> UpdateWatchOrPhoneAsync(Device phone, PagePush update, Guid skip, CancellationToken ct)
    {
        var watch = await LinkedWatchAsync(phone);
        bool Got(Guid device) => _pageCopies.ContainsKey((update.PageId, device));
        bool Leave(Guid device) => device == skip || AlertGone(update.PageId, device);
        var known = watch is not null && Got(watch.Id) || Got(phone.Id);
        var reached = false;
        if (watch is { Apns: { } watchApns } && Got(watch.Id))
        {
            if (Leave(watch.Id))
            {
                reached = true;
            }
            else
            {
                var toWatch = await _apns.SendPageAsync(watchApns, update, false, ct);
                await TrackPushAsync(watch.Id, toWatch, PushKind.Device);
                NoteWatchToken(watch, watchApns, toWatch);
                reached = toWatch.Delivered;
            }
        }
        if (known && !Got(phone.Id)) return reached;
        if (Leave(phone.Id)) return true;
        if (phone.Apns is not { } apns) return reached;
        var toPhone = IsMac(phone)
            ? await _apns.SendPageAsync(apns, ForMac(update), false, ct)
            : await _apns.SendPageAsync(apns, update, false, ct);
        await TrackPushAsync(phone.Id, toPhone, PushKind.Device);
        return reached | toPhone.Delivered;
    }

    /// <summary>
    /// Fork: the pages whose alert is gone from a device, for a day: opened or read there, as the app
    /// takes a read page's alert away, or cleared from Notification Center. Their updates and cancels
    /// skip that device, as they do the device that marked the page done. In memory: after a restart
    /// they go where the page went.
    /// </summary>
    private readonly ConcurrentDictionary<(Guid Page, Guid Device), DateTime> _alertsGone = new();

    /// Fork: the alert of page <paramref name="page"/> is gone from <paramref name="device"/>.
    private bool AlertGone(Guid page, Guid device) => _alertsGone.ContainsKey((page, device));

    /// Fork: notes that the device no longer shows these pages' alerts.
    private void NoteAlertsGone(Guid device, IEnumerable<Guid> pages)
    {
        var now = UtcNow;
        foreach (var old in _alertsGone.Where(g => g.Value < now - MessageLifetime).ToList())
            _alertsGone.TryRemove(old);
        foreach (var page in pages) _alertsGone[(page, device)] = now;
    }

    /// <summary>
    /// Fork: the person cleared these pages' alerts from the device's Notification Center without
    /// opening them (POST /v1/pager/cleared): not read, but their updates and cancels skip the device.
    /// </summary>
    public void PagerCleared(Device caller, IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0) return;
        NoteAlertsGone(caller.Id, ids);
        _log.LogInformation("Pager alerts cleared on {Device}: {Pages}", caller.Id, string.Join(",", ids.Take(5)));
    }

    /// <summary>
    /// The pages and replies of the last day that concern the person of <paramref name="caller"/>: the
    /// pages they sent, or that went to them or to everyone, the replies to those pages, and the replies
    /// they sent or got.
    /// </summary>
    public async Task<PagerConversation> PagerConversationAsync(Device caller)
    {
        var devices = await _store.DevicesForPatientAsync(caller.PatientId);
        if (PersonOf(caller, devices) is not { } me) return new PagerConversation(null, []);
        var all = await _store.PagerMessagesAsync(caller.PatientId, UtcNow - MessageLifetime);
        var pages = all.Where(m => !m.Reply && (m.FromId == me || m.To == me || m.To is null))
            .Select(m => m.Id).ToHashSet();
        var mine = all.Where(m => m.Reply
            ? m.About is { } a && pages.Contains(a) || m.FromId == me || m.To == me
            : pages.Contains(m.Id)).ToList();
        var ids = mine.Select(m => m.Id).ToHashSet();
        var receipts = (await _store.PagerReceiptsAsync(caller.PatientId, UtcNow - MessageLifetime))
            .Where(r => ids.Contains(r.PageId)).ToList();
        var reactions = (await _store.PagerReactionsAsync(caller.PatientId, UtcNow - MessageLifetime))
            .Where(r => ids.Contains(r.PageId)).ToList();
        return new PagerConversation(me, mine, receipts, reactions);
    }

    /// <summary>
    /// A delivery receipt for each person a page goes to, kept by its hash, as the alarm pushes' are;
    /// none when they cannot be kept, and the page goes without them.
    /// </summary>
    private async Task<Dictionary<Guid, string>> KeepReceiptsAsync(Guid pageId, List<Device> people)
    {
        var tokens = people.ToDictionary(p => p.Id, _ => AlarmReceipts.NewToken());
        try
        {
            await _store.AddPagerReceiptsAsync(pageId, people
                .Select(p => new PagerReceiptToken(p.Id, UserName(p), AlarmReceipts.Hash(tokens[p.Id]))).ToList());
            return tokens;
        }
        catch (Exception ex)
        {
            _log.LogWarning("Receipts for page {Page} could not be kept: {Message}", pageId, ex.Message);
            return new Dictionary<Guid, string>();
        }
    }

    /// <summary>
    /// The page or reply whose push carried <paramref name="token"/> reached its person: one of their
    /// devices posted it back. False for a token the hub does not know. The token is never logged.
    /// </summary>
    public async Task<bool> PageDeliveredAsync(string token)
    {
        var hash = AlarmReceipts.Hash(token);
        // Fork: a phone's own token, which stands in for its person's.
        if (_phoneCopies.TryGetValue(hash, out var copy))
        {
            if (copy.Arrived.TrySetResult())
            {
                _phonesAway.TryRemove(copy.PhoneId, out _);
                _log.LogInformation("Page {Page} reached the phone {Device} in {Ms} ms", copy.PageId, copy.PhoneId,
                    (int)(UtcNow - copy.SentAt).TotalMilliseconds);
            }
            if (copy.PersonTokenHash is not { } person) return true;
            hash = person;
        }
        var (known, patientId) = await _store.PagerDeliveredAsync(hash, UtcNow);
        if (patientId is { } patient) PagerChanged(patient);
        return known;
    }

    /// <summary>
    /// The person of <paramref name="caller"/> read these pages and replies that went to them: opened
    /// their alerts or saw them in the conversation. How many they had not read before. Fork: an alert
    /// merely shown, as a watch's long look, is not a read: one said to be ("alert") is ignored. A
    /// device that read them took their alerts away (<see cref="NoteAlertsGone"/>).
    /// </summary>
    public async Task<int> PagerReadAsync(Device caller, IReadOnlyCollection<Guid> ids, string? via = null)
    {
        if (ids.Count == 0) return 0;
        if (ReadVia(via) == "alert")
        {
            _log.LogInformation("Pager read on {Device} ignored: an alert on screen is not a read", caller.Id);
            return 0;
        }
        NoteAlertsGone(caller.Id, ids);
        var devices = await _store.DevicesForPatientAsync(caller.PatientId);
        if (PersonOf(caller, devices) is not { } me) return 0;
        await ReceiptsForWhatTheySeeAsync(caller, me, ids, devices);
        var read = await _store.PagerReadAsync(caller.PatientId, me, ids, UtcNow);
        if (read > 0) PagerChanged(caller.PatientId);
        // Fork: which device read what, and how (ReadVia), so a read that came too soon can be traced.
        if (read > 0)
            _log.LogInformation("Pager read on {Device}, {Via}: {Read} of {Pages}", caller.Id, ReadVia(via), read,
                string.Join(",", ids.Take(5)));
        return read;
    }

    /// <summary>
    /// Fork: how a device says its person read a page: "chat", in the conversation on screen, with them
    /// at it; "opened", its alert opened; "alert", a watch's alert shown in full, as older watch apps
    /// say, which is not a read; anything else, "other". Only these words are logged.
    /// </summary>
    internal static string ReadVia(string? via) => via switch
    {
        "chat" => "chat",
        "opened" => "opened",
        "alert" => "alert",
        null => "unsaid",
        _ => "other",
    };

    /// <summary>
    /// Fork: a message the person sees in a chat of theirs that did not go to them, as a Quick Reply to
    /// a page to everyone goes to its sender alone, gets a receipt for them as they read it, so every
    /// chat shows how far each person has read, as Messenger's faces do. Its token is never sent, so
    /// only reading marks it. A failure leaves it unread for them.
    /// </summary>
    private async Task ReceiptsForWhatTheySeeAsync(Device caller, Guid me, IReadOnlyCollection<Guid> ids,
        List<Device> devices)
    {
        try
        {
            var conversation = await PagerConversationAsync(caller);
            var asked = ids.ToHashSet();
            var theirs = (conversation.Receipts ?? []).Where(r => r.PersonId == me).Select(r => r.PageId).ToHashSet();
            var name = UserName(devices.FirstOrDefault(d => d.Id == me) ?? caller);
            foreach (var message in conversation.Messages.Where(m =>
                         asked.Contains(m.Id) && m.FromId != me && !theirs.Contains(m.Id)))
            {
                await _store.AddPagerReceiptsAsync(message.Id,
                    [new PagerReceiptToken(me, name, AlarmReceipts.Hash(AlarmReceipts.NewToken()))]);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning("Receipts for what {Device} read could not be kept: {Message}", caller.Id, ex.Message);
        }
    }

    /// Marks a page read by a person who answered it; a failure only leaves it unread.
    private async Task ReadQuietlyAsync(Guid patientId, Guid person, Guid pageId, DateTime at)
    {
        try
        {
            await _store.PagerReadAsync(patientId, person, [pageId], at);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Page {Page} could not be marked read: {Message}", pageId, ex.Message);
        }
    }

    private long _pagerChanges;

    /// <summary>
    /// Pager's conversations changed for the patient: the bundle's "pager" part moves, which ends the
    /// long polls of their open apps at once, so they read the conversations again.
    /// </summary>
    private void PagerChanged(Guid patientId)
    {
        var change = NotePagerChange(patientId);
        if (_runtimes.TryGetValue(patientId, out var rt)) rt.State.KeepPagerPart(change);
        PagerBadgesSoon(patientId);
    }

    /// <summary>
    /// Fork: the client setting in which a phone or a Mac says what its app's badge shows:
    /// <see cref="PagerBadgeShows"/>, its person's unread pages; anything else, or nothing, BG.
    /// </summary>
    internal const string BadgeShowsKey = "lfBadge";

    internal const string PagerBadgeShows = "pager";

    /// The patients with a device whose badge shows unread pages, as the checks found them.
    private readonly ConcurrentDictionary<Guid, bool> _pagerBadgePatients = new();

    private readonly Lock _pagerBadgesLock = new();
    private Task _pagerBadges = Task.CompletedTask;

    private static bool ShowsPagerBadge(Device device) =>
        device.ClientSettings[BadgeShowsKey] is JsonValue value && value.TryGetValue<string>(out var shows)
        && shows == PagerBadgeShows;

    /// <summary>
    /// Fork: the badge of a device whose app shows its person's unread pages
    /// (<see cref="BadgeShowsKey"/>), in place of BG: the pages and replies of the last day in their
    /// chats, from others, that they have not read, a page its sender canceled aside. Null for a device
    /// whose badge shows BG.
    /// </summary>
    private async Task<int?> PagerBadgeAsync(Device device)
    {
        if (!ShowsPagerBadge(device)) return null;
        _pagerBadgePatients[device.PatientId] = true;
        var conversation = await PagerConversationAsync(device);
        if (conversation.Me is not { } me) return 0;
        var read = (conversation.Receipts ?? []).Where(r => r.PersonId == me && r.ReadAt is not null)
            .Select(r => r.PageId).ToHashSet();
        return conversation.Messages.Count(m => m.FromId != me && m.CanceledAt is null && !read.Contains(m.Id));
    }

    /// <summary>
    /// Fork: on a change to Pager, the badges that show unread pages follow at once rather than at the
    /// next check, one patient's after another's, so a device's never go out of order.
    /// </summary>
    private void PagerBadgesSoon(Guid patientId)
    {
        if (!_pagerBadgePatients.ContainsKey(patientId)) return;
        lock (_pagerBadgesLock)
        {
            var before = _pagerBadges;
            _pagerBadges = Task.Run(() => UpdatePagerBadgesAsync(before, patientId));
        }
    }

    private async Task UpdatePagerBadgesAsync(Task before, Guid patientId)
    {
        await before;
        try
        {
            foreach (var device in await _store.DevicesForPatientAsync(patientId))
            {
                if (device.BadgeEnabled && device.Apns is not null && ShowsPagerBadge(device))
                    await BadgeAsync(device, null, device.Mmol, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning("The unread pages badges of patient {Patient} failed: {Message}", patientId, ex.Message);
        }
    }

    /// Fork: for tests: the unread pages badges sent on changes to Pager so far, done.
    internal Task PagerBadgesSentAsync()
    {
        lock (_pagerBadgesLock) return _pagerBadges;
    }

    /// The patient's last change to Pager, and the people on it; 0 before the first since the hub started.
    private readonly ConcurrentDictionary<Guid, long> _pagerChange = new();

    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, Channel<long>>> _pagerListeners = new();

    /// <summary>
    /// The patient's last change to Pager: a page, reply, Done, cancel, delivery or read, or a user's
    /// name or photo. It only grows while the hub runs, from 0.
    /// </summary>
    public long PagerChange(Guid patientId) => _pagerChange.TryGetValue(patientId, out var change) ? change : 0;

    /// <summary>
    /// The patient's changes to Pager as they come, for an open chat on a device without the live
    /// bundle, as the watch. Dispose the subscription when the listener goes away.
    /// </summary>
    public (ChannelReader<long> Changes, IDisposable Subscription) ListenForPager(Guid patientId)
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<long>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        _pagerListeners.GetOrAdd(patientId, _ => new())[id] = channel;
        return (channel.Reader, new Unsubscribe(() =>
        {
            if (_pagerListeners.TryGetValue(patientId, out var listeners)) listeners.TryRemove(id, out _);
            channel.Writer.TryComplete();
        }));
    }

    /// Notes a change to Pager for the patient and tells its listeners; the change.
    private long NotePagerChange(Guid patientId)
    {
        var change = Interlocked.Increment(ref _pagerChanges);
        _pagerChange[patientId] = change;
        if (_pagerListeners.TryGetValue(patientId, out var listeners))
        {
            foreach (var channel in listeners.Values) channel.Writer.TryWrite(change);
        }
        return change;
    }

    /// <summary>
    /// Keeps <paramref name="clip"/> until the push of the page sent <paramref name="at"/> expires,
    /// under a new id and a new token: 32 random bytes, base64url, of which the hub keeps only the
    /// SHA-256. Expired clips go first, then the oldest beyond <see cref="MaxVoiceClips"/>.
    /// </summary>
    private PageVoice HoldVoiceClip(VoiceClip clip, DateTime at)
    {
        PurgeVoiceClips(at);
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var id = Guid.NewGuid();
        _voiceClips[id] = new HeldClip(clip.Audio, clip.Ms, VoiceTokenHash(token), at + PageVoice.Lifetime,
            Interlocked.Increment(ref _voiceClipOrder));
        var over = _voiceClips.Count - MaxVoiceClips;
        if (over > 0)
        {
            foreach (var oldest in _voiceClips.OrderBy(c => c.Value.Order).Take(over).ToList())
                _voiceClips.TryRemove(oldest);
        }
        return new PageVoice(id, clip.Ms, token);
    }

    /// <summary>
    /// The audio of the voice clip <paramref name="id"/>, for the holder of its token; false for a
    /// clip that is unknown or expired, or a token that is missing or wrong. A clip stays until it
    /// expires, since a page to everyone has several people to fetch it.
    /// </summary>
    public bool TryGetVoiceClip(Guid id, string? token, out ReadOnlyMemory<byte> audio)
    {
        audio = ReadOnlyMemory<byte>.Empty;
        var now = UtcNow;
        PurgeVoiceClips(now);
        if (token is not { Length: > 0 and <= 128 } || !_voiceClips.TryGetValue(id, out var clip)
            || clip.ExpiresAt <= now
            || !CryptographicOperations.FixedTimeEquals(VoiceTokenHash(token), clip.TokenHash)) return false;
        audio = clip.Audio;
        return true;
    }

    private void PurgeVoiceClips(DateTime now)
    {
        foreach (var held in _voiceClips)
        {
            if (held.Value.ExpiresAt <= now) _voiceClips.TryRemove(held);
        }
    }

    private static byte[] VoiceTokenHash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    /// <summary>
    /// The person's phone, then their watch if the phone did not take the page, or did not say it got
    /// it in time (<see cref="PagePhoneThenWatchAsync"/>); and the Macs they claimed, which show it too.
    /// The person is reached when any of them takes it.
    /// </summary>
    private async Task<bool> PagePersonAsync(Device phone, PagePush page, List<Device> devices, CancellationToken ct)
    {
        var reached = await PagePhoneThenWatchAsync(phone, page, ct);
        foreach (var mac in MacsOf(phone, devices))
            reached |= await PageDeviceAsync(mac, page, ct);
        return reached;
    }

    /// <summary>
    /// One Mac's copy of a page, or of its update. Fork: quiet (<see cref="ForMac"/>): a Mac may be on
    /// in a room no one is in, so it never sounds, and it never says the page was delivered.
    /// </summary>
    private async Task<bool> PageDeviceAsync(Device mac, PagePush page, CancellationToken ct)
    {
        if (mac.Apns is not { } apns) return false;
        try
        {
            var result = await _apns.SendPageAsync(apns, ForMac(page), false, ct);
            await TrackPushAsync(mac.Id, result, PushKind.Device);
            if (!result.Delivered)
                _log.LogWarning("Page {Page} to the Mac {Mac} failed: {Status}", page.PageId, mac.Id, result.Status);
            return result.Delivered;
        }
        catch (Exception ex)
        {
            _log.LogWarning("Page {Page} to the Mac {Mac} failed: {Message}", page.PageId, mac.Id, ex.Message);
            return false;
        }
    }

    /// <summary>Fork: when each device's app last held LF Hub's bundle long poll, as an open app does.</summary>
    private readonly ConcurrentDictionary<Guid, DateTime> _appsOpen = new();

    /// <summary>Fork: how long after its last long poll an app counts as open: one poll's wait, and some.</summary>
    private static readonly TimeSpan AppOpenFor = TimeSpan.FromSeconds(40);

    /// <summary>
    /// Fork: the device's app is open, holding LF Hub's bundle long poll; or, <paramref name="open"/>
    /// false, it let one go, as it does on leaving the screen.
    /// </summary>
    public void NoteAppOpen(Guid deviceId, bool open)
    {
        if (open) _appsOpen[deviceId] = UtcNow;
        else _appsOpen.TryRemove(deviceId, out _);
    }

    private bool AppOpen(Guid deviceId) =>
        _appsOpen.TryGetValue(deviceId, out var at) && UtcNow - at < AppOpenFor;

    /// <summary>
    /// A person's page goes to their phone, which they carry, and iOS shows it there or on their watch.
    /// Fork: a page, reply or Done reaches the phone with a receipt token of the phone's own, which the
    /// phone posts back once it shows it. Without that within <see cref="PhoneReceiptWait"/>, the
    /// person's watch gets it too, and while that phone is away its person's pages go to both at once.
    /// When the push to the phone fails, the watch gets it at once. With LoopFollow open on the phone,
    /// its person is on it: no wait. A ❓ nudge asks again, so it goes to the phone and the watch at
    /// once, the same push to each, wherever the watch is.
    /// </summary>
    private async Task<bool> PagePhoneThenWatchAsync(Device phone, PagePush page, CancellationToken ct)
    {
        try
        {
            if (await LinkedWatchAsync(phone) is not { Apns: not null } watch) return await PagePhoneAsync(phone, page, ct);
            if (page.Loud)
            {
                _log.LogInformation("Nudge {Page} goes to {Device} and its watch {Watch} at once", page.PageId,
                    phone.Id, watch.Id);
                var toPhone = await PagePhoneAsync(phone, page, ct);
                return await PageWatchAsync(watch, page, ct) | toPhone;
            }
            var (token, copy) = PhoneCopyOf(phone, page);
            if (await PagePhoneAsync(phone, token is null ? page : page with { Receipt = token }, ct))
            {
                if (_phonesAway.ContainsKey(phone.Id))
                {
                    _log.LogInformation("Page {Page} goes to the watch {Watch} too: its phone {Device} missed the last one",
                        page.PageId, watch.Id, phone.Id);
                    await PageWatchAsync(watch, page, ct);
                }
                else if (copy is not null && !AppOpen(phone.Id))
                {
                    WaitForPhone(copy, phone, watch, page);
                }
                return true;
            }
            if (copy is not null) _phoneCopies.TryRemove(copy.Hash, out _);
            _log.LogWarning("Page {Page} to {Device} did not go; its watch {Watch} gets it", page.PageId, phone.Id,
                watch.Id);
            return await PageWatchAsync(watch, page, ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Page {Page} to {Device} failed: {Message}", page.PageId, phone.Id, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Fork: the person's watch's copy of a page, when their phone did not take it, with the person's
    /// own receipt token, so the watch showing it counts as delivered.
    /// </summary>
    private async Task<bool> PageWatchAsync(Device watch, PagePush page, CancellationToken ct)
    {
        if (watch.Apns is not { } apns) return false;
        var toWatch = await _apns.SendPageAsync(apns, page, CriticalPage(watch, page), ct);
        await TrackPushAsync(watch.Id, toWatch, PushKind.Device);
        NoteWatchToken(watch, apns, toWatch);
        if (!toWatch.Delivered)
        {
            _log.LogWarning("Page {Page} to the watch {Watch} failed: {Status}", page.PageId, watch.Id, toWatch.Status);
            return false;
        }
        NotePageCopy(page, watch.Id);
        return true;
    }

    /// The person's phone's copy of a page; quiet for a Mac that is a user of its own (<see cref="ForMac"/>).
    private async Task<bool> PagePhoneAsync(Device phone, PagePush page, CancellationToken ct)
    {
        if (phone.Apns is not { } apns) return false;
        var toPhone = IsMac(phone)
            ? await _apns.SendPageAsync(apns, ForMac(page), false, ct)
            : await _apns.SendPageAsync(apns, page, CriticalPage(phone, page), ct);
        await TrackPushAsync(phone.Id, toPhone, PushKind.Device);
        if (!toPhone.Delivered)
        {
            _log.LogWarning("Page {Page} to {Device} failed: {Status}", page.PageId, phone.Id, toPhone.Status);
            return false;
        }
        NotePageCopy(page, phone.Id);
        return true;
    }

    /// <summary>
    /// Fork: a Mac's copy of a page or anything about one: a banner with no sound, and no receipt
    /// token, so a Mac left on where no one is never rings out and never tells the sender the page was
    /// delivered. Its person reads it on the Mac only by acting on it there.
    /// </summary>
    internal static PagePush ForMac(PagePush page) => page with { Receipt = null, Quiet = true };

    /// <summary>
    /// Fork: a page, reply or Done goes to the device as a critical alert, which sounds through the
    /// silent switch and Focus, when the device allows those: a watch says so in its hub settings
    /// (<see cref="Device.CriticalAlerts"/>), an iPhone in its client settings
    /// (<see cref="CriticalAllowedKey"/>), as for its alarms. Each is logged, with why it is not one
    /// when it is not.
    /// </summary>
    private bool CriticalPage(Device device, PagePush page)
    {
        if (page.Kind is not (PageKind.Page or PageKind.Reply or PageKind.Done) && !page.Loud) return false;
        string? notCritical = (device.CriticalAlerts, CriticalAllowed(device)) switch
        {
            (true, _) or (_, true) => null,
            (_, false) => "the device does not allow critical alerts",
            _ => "the device has not said whether it allows critical alerts",
        };
        if (notCritical is null)
            _log.LogInformation("Page {Page} to {Device} goes as a critical alert", page.PageId, device.Id);
        else
            _log.LogInformation("Page {Page} to {Device} goes as time sensitive: {Reason}", page.PageId, device.Id,
                notCritical);
        return notCritical is null;
    }

    /// <summary>
    /// Fork: how long a phone has to say it got a page before the person's watch gets it too. A phone
    /// that is on and in reach of Wi-Fi or cellular posts its receipt within a few seconds, wherever its
    /// watch is; one that is off, dead, or out of reach does not.
    /// </summary>
    internal static readonly TimeSpan PhoneReceiptWait = TimeSpan.FromSeconds(30);

    /// <param name="Hash">The SHA-256 of the phone's token; the token itself is not kept.</param>
    /// <param name="PersonTokenHash">The hash of the receipt token of the person the page went to, which the phone's stands in for; null for a push without one.</param>
    /// <param name="Arrived">Set when the phone posts its token.</param>
    private sealed record PhoneCopy(Guid PhoneId, Guid PageId, string Hash, string? PersonTokenHash, DateTime SentAt,
        TaskCompletionSource Arrived);

    /// Fork: pages' pushes to phones with a watch, by the hash of each one's token, for a day.
    private readonly ConcurrentDictionary<string, PhoneCopy> _phoneCopies = new();

    /// Fork: phones that did not say they got their last page in time, with when; their next receipt clears them.
    private readonly ConcurrentDictionary<Guid, DateTime> _phonesAway = new();

    /// Fork: the watches and phones each page went to, for a day, so its update goes to each.
    private readonly ConcurrentDictionary<(Guid Page, Guid Device), DateTime> _pageCopies = new();

    /// Fork: the waits for phones' receipts under way, for tests to wait on.
    private readonly ConcurrentDictionary<Guid, Task> _watchWaits = new();

    /// <summary>
    /// Fork: a token of the phone's own for a page, reply or Done, the pushes whose watch copy waits on
    /// it, and what it stands for; none for the rest: a tapback, and a page's update.
    /// </summary>
    private (string? Token, PhoneCopy? Copy) PhoneCopyOf(Device phone, PagePush page)
    {
        if (page.Kind is not (PageKind.Page or PageKind.Reply or PageKind.Done)) return (null, null);
        var now = UtcNow;
        foreach (var old in _phoneCopies.Where(c => c.Value.SentAt < now - MessageLifetime).ToList())
            _phoneCopies.TryRemove(old);
        var token = AlarmReceipts.NewToken();
        var copy = new PhoneCopy(phone.Id, page.PageId, AlarmReceipts.Hash(token),
            page.Receipt is { } receipt ? AlarmReceipts.Hash(receipt) : null, now,
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        _phoneCopies[copy.Hash] = copy;
        return (token, copy);
    }

    /// Fork: notes that the page went to the device, so its update follows it there.
    private void NotePageCopy(PagePush page, Guid device)
    {
        if (page.Kind != PageKind.Page) return;
        var now = UtcNow;
        foreach (var old in _pageCopies.Where(c => c.Value < now - MessageLifetime).ToList())
            _pageCopies.TryRemove(old);
        _pageCopies[(page.PageId, device)] = now;
    }

    /// <summary>
    /// Fork: the watch gets the page too when the phone has not said it got it within
    /// <see cref="PhoneReceiptWait"/>, unless the page is done, canceled, or read by then.
    /// </summary>
    private void WaitForPhone(PhoneCopy copy, Device phone, Device watch, PagePush page)
    {
        var id = Guid.NewGuid();
        var wait = WaitForPhoneAsync(copy, phone, watch, page);
        _watchWaits[id] = wait;
        _ = wait.ContinueWith(_ => _watchWaits.TryRemove(new KeyValuePair<Guid, Task>(id, wait)), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task WaitForPhoneAsync(PhoneCopy copy, Device phone, Device watch, PagePush page)
    {
        // The receipt counts when it is in by the end of the wait, even at its very end.
        var arrived = copy.Arrived.Task;
        await Task.WhenAny(arrived, Task.Delay(PhoneReceiptWait, _time));
        if (arrived.IsCompleted) return;
        _phonesAway[copy.PhoneId] = UtcNow;
        try
        {
            if (!await StillWantedAsync(phone, page))
            {
                _log.LogInformation("Page {Page} did not reach the phone {Device} in {Seconds} s; its watch does not get it, as it is done, canceled or read",
                    page.PageId, phone.Id, (int)PhoneReceiptWait.TotalSeconds);
                return;
            }
            _log.LogWarning("Page {Page} did not reach the phone {Device} in {Seconds} s; its watch {Watch} gets it",
                page.PageId, phone.Id, (int)PhoneReceiptWait.TotalSeconds, watch.Id);
            await PageWatchAsync(watch, page, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Page {Page} to the watch {Watch} of {Device} failed: {Message}", page.PageId, watch.Id,
                phone.Id, ex.Message);
        }
    }

    /// <summary>
    /// Fork: the page still asks for the person: it is not done or canceled, and they have not read it
    /// on another device. A Done, and a page the hub could not keep, always do.
    /// </summary>
    private async Task<bool> StillWantedAsync(Device phone, PagePush page)
    {
        if (page.Kind is not (PageKind.Page or PageKind.Reply)) return true;
        if (await StoredMessageAsync(phone.PatientId, page.PageId, UtcNow) is not { } message) return true;
        if (message.DoneBy is not null || message.CanceledAt is not null) return false;
        var receipts = await _store.PagerReceiptsAsync(phone.PatientId, message.SentAt - TimeSpan.FromSeconds(1));
        return !receipts.Any(r => r.PageId == page.PageId && r.PersonId == phone.Id && r.ReadAt is not null);
    }

    /// Fork: for tests: the waits for phones' receipts under way, finished.
    internal Task WatchWaitsAsync() => Task.WhenAll(_watchWaits.Values);

    /// The devices that are people: not a watch any device names, nor a watch app's, nor a Mac, but
    /// for a Mac that is a user of its own, for testing (<see cref="IsOwnUser"/>).
    private static List<Device> Phones(List<Device> devices)
    {
        var watches = devices.Select(NamedWatch).OfType<Guid>().ToHashSet();
        return devices.Where(d => !watches.Contains(d.Id) && !IsWatchApp(d) && (!IsMac(d) || IsOwnUser(d))).ToList();
    }

    /// <summary>
    /// The device's person: the device, or the phone that names it as its watch, or the phone of the
    /// person who claimed it, for a Mac; null for a watch no phone names, and for a Mac no one claimed.
    /// </summary>
    private static Guid? PersonOf(Device device, List<Device> devices)
    {
        if (devices.FirstOrDefault(d => NamedWatch(d) == device.Id) is { } phone) return phone.Id;
        if (IsMac(device))
        {
            return ClaimedBy(device) is { } owner && (owner == device.Id || Phones(devices).Any(p => p.Id == owner))
                ? owner
                : null;
        }
        return IsWatchApp(device) ? null : device.Id;
    }

    private static bool IsWatchApp(Device device) =>
        device.Apns?.BundleId.EndsWith(".watchkitapp", StringComparison.Ordinal) == true;
}
