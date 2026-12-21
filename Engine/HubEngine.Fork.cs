using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using LFHub.Apns;
using LFHub.Db;
using LFHub.Engine.Alarms;
using LFHub.Engine.State;

namespace LFHub.Engine;

public sealed partial class HubEngine
{
    /// <summary>
    /// Fork: an alarm that alerts per reading and turned itself off when it fired (Temporary) is
    /// left out of the check, so the evaluator never alerts it again. It alerts again here, once
    /// for each new reading and with that reading's BG line, until it is snoozed or handled.
    /// Returns the alarm to send, or null.
    /// </summary>
    private static ActiveAlarm? RepeatForNewReading(ActiveAlarm? active, AlarmState state, AlarmData? data,
        bool mmol, string? direction, DateTime now)
    {
        if (active is not { DisabledWhenFired: true, PerReading: true, ConditionCleared: false }
            || state.CurrentAlarmId != active.AlarmId
            || data is not { BgReadings: [.., var latest] }
            || (state.CurrentAlarmReading is { } alerted && latest.Date <= alerted))
            return null;
        state.CurrentAlarmReading = latest.Date;
        return active with { LastPushAt = now, Subtitle = AlarmEvaluator.Subtitle(data, mmol, direction) };
    }

    /// <summary>
    /// Fork: a repeat of a sounding alarm, with the BG line of the newest reading. Its first push read
    /// the reading it fired on; a repeat minutes later, and the watch's copy of it, would otherwise
    /// still show that one, though a newer reading has come.
    /// </summary>
    /// An Urgent Low alert's text (<paramref name="config"/>) says the newest raw and smoothed values too.
    private static ActiveAlarm WithNewestReading(ActiveAlarm alarm, AlarmData? data, bool mmol, string? direction,
        Alarm? config = null) =>
        data is { BgReadings.Count: > 0 }
            ? alarm with
            {
                Subtitle = AlarmEvaluator.Subtitle(data, mmol, direction),
                Body = config is { Type: AlarmType.Low, UseRawBG: true } ? UrgentLow.Body(config, data, mmol) : alarm.Body,
            }
            : alarm;

    /// Fork: the least time between two pushes to a watch complication token, so a CGM that
    /// reads every minute does not spend the watch's widget push budget five times as fast.
    private static readonly TimeSpan WatchPushGap = TimeSpan.FromMinutes(4);

    /// Fork: how long a token whose every topic was refused waits before it is tried again.
    private static readonly TimeSpan WatchTopicRetry = TimeSpan.FromHours(6);

    /// <summary>
    /// Fork: the reading each watch complication token was last pushed for, and when. By token, so a
    /// watch whose phone still relays its token and that sends its own gets one push per reading.
    /// </summary>
    private readonly ConcurrentDictionary<string, ComplicationPush> _complicationPushes = new();

    /// Fork: what APNs said about each watch complication token.
    private readonly ConcurrentDictionary<string, ComplicationToken> _complicationTokens = new();

    private sealed record ComplicationPush(DateTime Reading, DateTime At);

    /// <param name="Topic">The topic APNs took the token for; null until one has.</param>
    /// <param name="PausedUntil">Not pushed before this; the end of time for a token APNs says is gone.</param>
    /// <param name="LastStatus">The last failure logged, so a failure that repeats is logged once.</param>
    private sealed record ComplicationToken(string? Topic, string Priority, DateTime? PausedUntil, string? LastStatus);

    /// <summary>
    /// Fork: a WidgetKit push to the device's watch complication for each new reading Nightscout
    /// has, so the watch reloads the complication within seconds of the reading instead of on its
    /// own refresh budget. The complication reads Nightscout itself when it reloads, so the push
    /// waits for Nightscout to have the reading. Each reading is tried once: watchOS budgets these
    /// pushes and may drop some, and the watch's own refresh stays the fallback.
    /// </summary>
    private async Task WatchComplicationAsync(Device device, PatientState state, CancellationToken ct)
    {
        if (device.Apns is not { } apns
            || WatchComplication.From(device.ClientSettings, apns.BundleId) is not { } watch) return;
        var now = UtcNow;
        if (state.NightscoutNewest is not { } newest || now - newest > RecentReading) return;
        if (_complicationPushes.TryGetValue(watch.Token, out var last)
            && (newest <= last.Reading || now - last.At < WatchPushGap)) return;
        var known = _complicationTokens.GetValueOrDefault(watch.Token);
        if (known?.PausedUntil is { } until && now < until) return;
        _complicationPushes[watch.Token] = new ComplicationPush(newest, now);

        var priority = known?.Priority ?? "10";
        IReadOnlyList<string> topics = known?.Topic is { } worked
            ? [worked, .. watch.Topics.Where(t => t != worked)]
            : watch.Topics;
        var cfg = apns with { Token = watch.Token };
        PushResult? result = null;
        foreach (var topic in topics)
        {
            result = await _apns.SendWidgetsAsync(cfg, watch.Token, topic, priority, ct);
            if (!result.Delivered && priority != "5" && result.Status.EndsWith(" BadPriority", StringComparison.Ordinal))
            {
                priority = "5";
                result = await _apns.SendWidgetsAsync(cfg, watch.Token, topic, priority, ct);
            }
            if (result.Delivered)
            {
                if (known?.Topic != topic)
                    _log.LogInformation("Watch complication pushes for {Device} go to {Topic}", device.Id, topic);
                _complicationTokens[watch.Token] = new ComplicationToken(topic, priority, null, null);
                return;
            }
            // The topic is the watch app's bundle ID by Apple's docs; the others are tried in case.
            if (!NotForTopic(result.Status)) break;
        }
        if (result is null) return;

        var status = result.Status;
        var log = known?.LastStatus != status;
        DateTime? pause = null;
        if (result.TokenGone)
        {
            pause = DateTime.MaxValue;
            if (log)
                _log.LogWarning("Watch complication token for {Device} is gone ({Status}); waiting for a new one from the watch",
                    device.Id, status);
        }
        else if (NotForTopic(status))
        {
            pause = now + WatchTopicRetry;
            if (log)
                _log.LogWarning("Watch complication pushes for {Device} are refused for every topic ({Status}); trying again in {Hours} hours",
                    device.Id, status, WatchTopicRetry.TotalHours);
        }
        else if (log)
        {
            _log.LogWarning("Watch complication push for {Device} failed: {Status}", device.Id, status);
        }
        _complicationTokens[watch.Token] = new ComplicationToken(known?.Topic, priority, pause, status);
    }

    private static bool NotForTopic(string status) =>
        status.EndsWith(" DeviceTokenNotForTopic", StringComparison.Ordinal)
        || status.EndsWith(" TopicDisallowed", StringComparison.Ordinal);

    /// <summary>
    /// Fork: the watch complication's WidgetKit push token and the topics to try, from the
    /// <c>lfWatchWidgetPush</c> client setting the phone uploads for its watch: the watch app's
    /// bundle ID first, then the widget extension's, then the phone app's.
    /// </summary>
    internal sealed record WatchComplication(string Token, IReadOnlyList<string> Topics)
    {
        internal const string Key = "lfWatchWidgetPush";

        internal static WatchComplication? From(JsonObject clientSettings, string phoneBundleId)
        {
            if (clientSettings[Key] is not JsonObject push) return null;
            if (push["active"] is JsonValue flag && flag.TryGetValue<bool>(out var active) && !active) return null;
            if (Text(push["token"]) is not { } token || !IsToken(token)) return null;
            var ids = new[] { Text(push["appBundleId"]), Text(push["widgetBundleId"]), phoneBundleId };
            var topics = ids.OfType<string>().Where(IsBundleId).Distinct(StringComparer.Ordinal)
                .Select(id => $"{id}.push-type.widgets").ToList();
            return topics.Count == 0 ? null : new WatchComplication(token.ToLowerInvariant(), topics);
        }

        private static string? Text(JsonNode? node) =>
            node is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : null;

        private static bool IsToken(string token) =>
            token.Length is >= 32 and <= 400 && token.Length % 2 == 0 && token.All(char.IsAsciiHexDigit);

        private static bool IsBundleId(string id) =>
            id.Length is > 0 and <= 155 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-');
    }
}
