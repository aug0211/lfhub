using System.Globalization;
using System.Text.Json.Nodes;
using LFHub.Db;

namespace LFHub.Apns;

public sealed partial class ApnsClient
{
    /// Fork: a widget push held longer than this would reload for a reading a newer push covers.
    private static readonly TimeSpan WidgetPushLifetime = TimeSpan.FromMinutes(5);

    public Task<PushResult> SendWidgetsAsync(ApnsConfig cfg, string token, string topic, string priority,
        CancellationToken ct)
    {
        var expires = _time.GetUtcNow().Add(WidgetPushLifetime).ToUnixTimeSeconds();
        var headers = new Dictionary<string, string>
        {
            ["apns-expiration"] = expires.ToString(CultureInfo.InvariantCulture),
        };
        var payload = new JsonObject { ["aps"] = new JsonObject { ["content-changed"] = true } };
        return SendAsync(cfg, token, topic, payload, "widgets", priority, ct, headers);
    }

    /// Fork: the Pager beep, four quick walkie-talkie beeps, in the LoopFollow app and in its watch app.
    internal const string PageSound = "Pager_Beep.wav";

    /// Fork: the notification category of a page, in the LoopFollow app and in its watch app: Done,
    /// then Quick Replies.
    internal const string PageCategory = "lfhub-page";

    /// Fork: the notification category of a reply, a tapback or a page marked done, about no page still
    /// open: Reply…, and Clear on an iPhone.
    internal const string PageReplyCategory = "lfhub-reply";

    /// Fork: the notification category of a page's update once it is done, canceled, replaced or
    /// expired: Clear and Clear All Finished on an iPhone; the watch has its own Dismiss.
    internal const string PageUpdateCategory = "lfhub-done";

    /// Fork: the notification category of a reply or a tapback to a page's sender while the page is
    /// open: ✅ Done, which closes it, then Reply…, and Clear on an iPhone.
    internal const string PageAnswerCategory = "lfhub-answer";

    /// Fork: the notification category of a question, as "feel low?", and of a reply or a tapback about
    /// one still open, to one it went to: 👍 Yes and 👎 No, a Quick Reply, then Reply….
    internal const string PageQuestionCategory = "lfhub-question";

    /// Fork: the notification category of an ask open until someone takes it: I'm on it, then Reply.
    internal const string PageAskCategory = "lfhub-ask";

    /// Fork: a page not delivered within this is not delivered late.
    private static readonly TimeSpan PagePushLifetime = PagePush.Lifetime;

    /// <summary>
    /// Fork: a page with the Pager beep, a critical alert where the device allows those, else time
    /// sensitive. `mutable-content` routes it through the
    /// watch app's notification service extension, which names the sender as the watch's Pager
    /// does and readies the button that pages them back; `lfPage` carries who paged and when. A page
    /// with a voice clip says so in its body, and `lfPage.voice` names the clip: its id, its length in
    /// milliseconds and the token that fetches it. A page with a message puts it in the title
    /// ("Dad: take 1 tab"), and in the body as well when it is too long for the title
    /// (<see cref="PageAlertText"/>); `lfPage.text` carries it, for the watch to name the sender its way.
    /// A reply reads as a page with a message; `lfPage.kind` says "reply" and `lfPage.about` names the
    /// page it answers. A page marked done goes to its sender from the person who did it, "User: ✅ Done",
    /// as loud as a page. Every alert's collapse id is its page's, so a page's update, "✅ Dad: take
    /// 1 tab", "Done by User", takes the page's place in Notification Center, without a sound, and so
    /// does a page its sender canceled: "🚫 Dad: take 1 tab", "Canceled".
    /// </summary>
    public Task<PushResult> SendPageAsync(ApnsConfig cfg, PagePush page, bool critical, CancellationToken ct)
    {
        var (title, body) = page.Kind switch
        {
            PageKind.Done => PageAlertText.Done(page.FromName, page.Text, page.HadVoice, page.UntilTaken, page.Emoji),
            PageKind.Update => PageAlertText.Update(page.FromName, page.Text, page.DoneByName ?? "someone",
                page.UntilTaken, page.Emoji),
            PageKind.Cancel => page.Ended switch
            {
                PageEnd.Expired => PageAlertText.Expired(page.FromName, page.Text),
                PageEnd.Replaced => PageAlertText.Replaced(page.FromName, page.Text, page.ReplacedBy),
                _ => PageAlertText.Canceled(page.FromName, page.Text),
            },
            PageKind.Reaction => PageAlertText.Reaction(page.FromName, page.Text, page.Emoji, page.HadVoice),
            _ => PageAlertText.WithLines(PageAlertText.Build(page.FromName, page.Text, page.ToAll, page.Voice?.Seconds),
                page.Bg, page.Replaces),
        };
        var alert = new JsonObject { ["title"] = title };
        if (body is not null) alert["body"] = body;
        var lfPage = new JsonObject
        {
            ["id"] = page.PageId.ToString().ToUpperInvariant(),
            ["from"] = page.FromId.ToString().ToUpperInvariant(),
            ["fromName"] = page.FromName,
            ["all"] = page.ToAll,
            ["at"] = new DateTimeOffset(page.At, TimeSpan.Zero).ToUnixTimeSeconds(),
        };
        if (KindName(page.Kind) is { } kind) lfPage["kind"] = kind;
        if (page.About is { } about) lfPage["about"] = about.ToString().ToUpperInvariant();
        if (page.Kind == PageKind.Update && page.DoneBy is { } doneBy)
        {
            lfPage["doneBy"] = doneBy.ToString().ToUpperInvariant();
            lfPage["doneByName"] = page.DoneByName;
        }
        if (page.Text is { } text) lfPage["text"] = text;
        if (page.Emoji is { } emoji) lfPage["emoji"] = emoji;
        if (page.ExpiresAt is { } expiresAt)
            lfPage["expiresAt"] = new DateTimeOffset(expiresAt, TimeSpan.Zero).ToUnixTimeSeconds();
        if (page.UntilTaken) lfPage["untilTaken"] = true;
        if (page.Bg is { } bg) lfPage["bg"] = bg;
        if (page.Replaces is { } replaces) lfPage["replaces"] = replaces;
        if (page.Loud) lfPage["loud"] = true;
        if (page.Ended is { } ended)
        {
            lfPage["ended"] = ended == PageEnd.Expired ? "expired" : "replaced";
            if (page.ReplacedBy is { } replacedBy) lfPage["replacedBy"] = replacedBy;
        }
        if (page.Receipt is { } receipt) lfPage["receipt"] = receipt;
        if (page.Voice is { } voice)
        {
            lfPage["voice"] = new JsonObject
            {
                ["id"] = voice.Id.ToString().ToUpperInvariant(),
                ["ms"] = voice.Ms,
                ["token"] = voice.Token,
            };
        }
        JsonObject aps;
        if (page.Kind == PageKind.Reaction && !page.Loud)
        {
            // As Messages tells of a tapback: the default sound, never critical nor time sensitive.
            aps = new JsonObject
            {
                ["alert"] = alert,
                ["sound"] = "default",
                ["category"] = PageCategoryOf(page),
                ["thread-id"] = PageCategory,
                ["interruption-level"] = "active",
                ["mutable-content"] = 1,
            };
        }
        else if (page.Kind is PageKind.Update or PageKind.Cancel)
        {
            aps = new JsonObject
            {
                ["alert"] = alert,
                ["category"] = PageUpdateCategory,
                ["thread-id"] = PageCategory,
                ["interruption-level"] = "passive",
                ["mutable-content"] = 1,
            };
        }
        else
        {
            aps = new JsonObject
            {
                ["alert"] = alert,
                ["sound"] = critical
                    ? new JsonObject { ["critical"] = 1, ["name"] = PageSound, ["volume"] = 1.0 }
                    : PageSound,
                ["category"] = PageCategoryOf(page),
                ["thread-id"] = PageCategory,
                ["interruption-level"] = critical ? "critical" : "time-sensitive",
                ["mutable-content"] = 1,
            };
        }
        if (page.Quiet && page.Kind is not (PageKind.Update or PageKind.Cancel))
        {
            // Fork: a Mac's copy: shown, never heard.
            aps.Remove("sound");
            aps["interruption-level"] = "active";
        }
        var payload = new JsonObject { ["aps"] = aps, ["lfPage"] = lfPage };
        var lifetime = page.Kind is PageKind.Update or PageKind.Cancel ? PagePush.UpdateLifetime : PagePushLifetime;
        var headers = new Dictionary<string, string>
        {
            ["apns-expiration"] = _time.GetUtcNow().Add(lifetime).ToUnixTimeSeconds()
                .ToString(CultureInfo.InvariantCulture),
            ["apns-collapse-id"] = PageCollapseId(page.PageId),
        };
        return SendAsync(cfg, cfg.Token, cfg.BundleId, payload, "alert", "10", ct, headers);
    }

    /// <summary>
    /// Fork: a meal reminder the device rings its own alarm for is no longer active. `mutable-content`
    /// routes it through the app's notification service extension, which takes the alarm off;
    /// `content-available` also hands it to the app where it runs, as on a Mac, which has no such
    /// extension. `lfMealEnded` names the reminder. It arrives as a passive notification, at
    /// priority 10 so it is not held back, and is not delivered once the reminder would have rung
    /// anyway (<paramref name="dueAt"/>).
    /// </summary>
    public Task<PushResult> SendMealEndedAsync(ApnsConfig cfg, string mealId, string by, DateTime dueAt,
        CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["aps"] = new JsonObject
            {
                ["alert"] = new JsonObject
                {
                    ["title"] = "Meal reminder ended",
                    ["body"] = $"{by}\u2019s meal reminder is no longer active, so its alarm on this device is off.",
                },
                ["thread-id"] = "lfhub-meal",
                ["interruption-level"] = "passive",
                ["mutable-content"] = 1,
                ["content-available"] = 1,
            },
            ["lfMealEnded"] = mealId,
        };
        var headers = new Dictionary<string, string>
        {
            ["apns-expiration"] = new DateTimeOffset(DateTime.SpecifyKind(dueAt, DateTimeKind.Utc)).ToUnixTimeSeconds()
                .ToString(CultureInfo.InvariantCulture),
        };
        return SendAsync(cfg, cfg.Token, cfg.BundleId, payload, "alert", "10", ct, headers);
    }

    /// <summary>
    /// Fork: the buttons on a Pager push's alert, as its category names them. A reply or a tapback about
    /// a page still open has the buttons of who gets it (<see cref="PagePush.OnOpenPage"/>).
    /// </summary>
    internal static string PageCategoryOf(PagePush page) => page.Kind switch
    {
        PageKind.Update or PageKind.Cancel => PageUpdateCategory,
        PageKind.Page => page.UntilTaken ? PageAskCategory
            : PageAlertText.IsQuestion(page.Text) ? PageQuestionCategory
            : PageCategory,
        _ => page.OnOpenPage switch
        {
            OpenPageRole.Recipient => PageCategory,
            OpenPageRole.AskRecipient => PageAskCategory,
            OpenPageRole.QuestionRecipient => PageQuestionCategory,
            OpenPageRole.Sender => PageAnswerCategory,
            _ => PageReplyCategory,
        },
    };

    /// Fork: `lfPage.kind`, for a push that is not a page.
    private static string? KindName(PageKind kind) => kind switch
    {
        PageKind.Reply => "reply",
        PageKind.Done => "done",
        PageKind.Update => "update",
        PageKind.Cancel => "cancel",
        PageKind.Reaction => "reaction",
        _ => null,
    };

    /// Fork: a page's alert's collapse id, which its update shares, and the id of its notification
    /// request on the device.
    internal static string PageCollapseId(Guid pageId) => $"lfhub-page-{pageId.ToString().ToUpperInvariant()}";
}

/// <summary>
/// Fork: the alert of a page, as LoopFollow builds it too (PagerText in its Shared/Pager.swift), so the
/// watch, which names the sender its own way, splits a message the same way. A page alone reads
/// "Dad paged you". With a message, the title is "Dad: take 1 tab" when that fits
/// <see cref="TitleLimit"/> characters, about a line on a 42 mm watch; when it does not, the title is
/// cut after the last whole word that fits, with "…", and the whole message is the first line of the
/// body. The body ends with "Paged everyone" or the voice clip's length, as a page without a message.
/// </summary>
public static class PageAlertText
{
    /// The most characters, the sender's name, ": " and "…" included, of a title that shows whole.
    public const int TitleLimit = 15;

    /// The longest message a page carries.
    public const int MaxLength = 100;

    public static (string Title, string? Body) Build(string name, string? text, bool toAll, int? voiceSeconds)
    {
        string? info = voiceSeconds is { } seconds
            ? (toAll ? $"Voice message to everyone, {seconds}s" : $"Voice message, {seconds}s")
            : toAll ? "Paged everyone" : null;
        if (string.IsNullOrEmpty(text)) return ($"{name} paged you", info);

        var title = $"{name}: {text}";
        var characters = Characters(title);
        if (characters.Count <= TitleLimit) return (title, info);

        // The longest whole-word start of the message that leaves room for "…"; the room itself when
        // the first word is longer.
        var room = TitleLimit - 1;
        var nameEnd = Characters(name).Count + 2;
        var cut = room;
        for (var i = room; i > nameEnd; i--)
        {
            if (characters[i] != " ") continue;
            cut = i;
            break;
        }
        var shown = string.Concat(characters.Take(cut)).TrimEnd() + "…";
        return (shown, info is null ? text : $"{text}\n{info}");
    }

    /// <summary>
    /// A page marked done, to its sender, from the person who did it: "User: ✅ Done", and what was
    /// done: the page's message, else "Voice message", else "Your page".
    /// </summary>
    /// <summary>
    /// A tapback, as Messages tells of one: the person, and what they did to the message, "Loved “take 1
    /// tab”"; "Liked a voice message", "Emphasized your page" without a message.
    /// </summary>
    public static (string Title, string? Body) Reaction(string name, string? text, string? emoji, bool hadVoice)
    {
        var verb = emoji switch
        {
            "❤️" => "Loved",
            "👍" => IsQuestion(text) ? "👍 Yes to" : "👍 Liked",
            "👎" => IsQuestion(text) ? "👎 No to" : "👎 Disliked",
            "😂" => "Laughed at",
            "‼️" => "Emphasized",
            "❓" => "❓ Asked about",
            "✅" => "✅ Checked",
            _ => "Reacted to",
        };
        var what = string.IsNullOrEmpty(text) ? (hadVoice ? "a voice message" : "a page") : $"“{text}”";
        return (name, $"{verb} {what}");
    }

    public static (string Title, string? Body) Done(string name, string? text, bool hadVoice, bool untilTaken = false,
        string? answer = null) =>
        (untilTaken ? $"{name} is on it" : answer is not null ? $"{name}: {Answered(answer)}" : $"{name}: ✅ Done",
            string.IsNullOrEmpty(text) ? (hadVoice ? "Voice message" : "Your page") : text);

    /// <summary>Fork: a question, as "feel low?", which 👍 Yes and 👎 No answer: its message ends with "?".</summary>
    public static bool IsQuestion(string? text) => text?.TrimEnd().EndsWith('?') == true;

    /// <summary>Fork: an answer as its alert says it: "👍 Yes", "👎 No".</summary>
    public static string Answered(string answer) => answer == "👎" ? "👎 No" : $"{answer} Yes";

    /// <summary>
    /// A page's alert with the lines that follow its message: the person's newest reading, "BG 68 ↓
    /// -4", then what it replaces, "Replaces “Take 1 tab”", each on its own line, before the rest.
    /// </summary>
    public static (string Title, string? Body) WithLines((string Title, string? Body) alert, string? bg,
        string? replaces)
    {
        var lines = new List<string>();
        if (bg is not null) lines.Add(bg);
        if (replaces is not null) lines.Add($"Replaces “{replaces}”");
        if (lines.Count == 0) return alert;
        if (alert.Body is not null) lines.Add(alert.Body);
        return (alert.Title, string.Join('\n', lines));
    }

    /// <summary>
    /// A page whose window ended before anyone marked it done, in its alert's place, quietly: its title
    /// after "⏱ ", "⏱ Dad: take 1 tab", and "Expired. Don't act on it."
    /// </summary>
    public static (string Title, string? Body) Expired(string name, string? text) =>
        ($"⏱ {Build(name, text, false, null).Title}", "Expired. Don't act on it.");

    /// <summary>
    /// A page a newer one replaced, in its alert's place, quietly: "↻ Dad: take 1 tab", "Replaced by
    /// “Take 2 tabs”".
    /// </summary>
    public static (string Title, string? Body) Replaced(string name, string? text, string? replacedBy) =>
        ($"↻ {Build(name, text, false, null).Title}",
            replacedBy is null ? "Replaced by a newer message" : $"Replaced by “{replacedBy}”");

    /// <summary>
    /// A page its sender canceled, in its alert's place, quietly: its title after "🚫 ", "🚫 Dad: take 1
    /// tab", and "Canceled".
    /// </summary>
    public static (string Title, string? Body) Canceled(string name, string? text) =>
        ($"🚫 {Build(name, text, false, null).Title}", "Canceled");

    /// <summary>
    /// A page's alert once it is done: its title after "✅ ", "✅ Dad: take 1 tab", and who did it,
    /// "Done by User".
    /// </summary>
    public static (string Title, string? Body) Update(string name, string? text, string doneByName,
        bool untilTaken = false, string? answer = null) =>
        ($"{answer ?? "✅"} {Build(name, text, false, null).Title}",
            untilTaken ? (doneByName == "you" ? "You're on it" : $"{doneByName} is on it")
            : answer is not null ? (doneByName == "you" ? $"You said {Said(answer)}" : $"{doneByName} said {Said(answer)}")
            : $"Done by {doneByName}");

    private static string Said(string answer) => answer == "👎" ? "no" : "yes";

    /// <summary>
    /// A person's name on Pager: the part of their phone's name before a possessive, "Dad" from
    /// "Dad’s iPhone 17 Pro", so the alert's title has room for the message; the whole name without
    /// one. LoopFollow shortens names the same way (PagerText.shortName).
    /// </summary>
    public static string ShortName(string name)
    {
        var trimmed = name.Trim();
        for (var i = 1; i + 1 < trimmed.Length; i++)
        {
            if (trimmed[i] is not ('\'' or '\u2019') || trimmed[i + 1] is not ('s' or 'S')) continue;
            if (i + 2 < trimmed.Length && !char.IsWhiteSpace(trimmed[i + 2])) continue;
            var prefix = trimmed[..i].TrimEnd();
            if (prefix.Length > 0) return prefix;
        }
        return trimmed;
    }

    /// The characters a person sees: an emoji or an accented letter is one.
    private static List<string> Characters(string text)
    {
        var characters = new List<string>();
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext()) characters.Add(elements.GetTextElement());
        return characters;
    }

    /// The message a page carries: its words with single spaces, line breaks included; null for none.
    /// False when it is longer than <see cref="MaxLength"/>.
    public static bool TryClean(string? raw, out string? text)
    {
        text = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        var cleaned = string.Join(' ', raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (Characters(cleaned).Count > MaxLength) return false;
        text = cleaned;
        return true;
    }
}
