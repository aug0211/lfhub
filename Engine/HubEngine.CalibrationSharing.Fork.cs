using System.Text.Json.Nodes;
using LFHub.Db;
using LFHub.Engine.State;

namespace LFHub.Engine;

/// <summary>
/// Fork: a CGM calibration sent from one device shows as a calibration on all of the patient's
/// devices. Trio answers only the device that sent it, so that device lists its calibrations of the
/// last day, with where each stands, in the <see cref="CalibrationsKey"/> client setting, as
/// <c>[{"id", "at" (the finger stick, Unix seconds), "mgdl", "status", "statusAt", "sentAt"}]</c>,
/// each with its status changes (<c>"events"</c>) and the warnings its sender saw (<c>"flags"</c>).
/// The hub joins the lists into the bundle's "calibrations" part, with who sent each. The hub only
/// passes them on: it sends no calibration and judges none.
/// </summary>
public sealed partial class HubEngine
{
    /// The client setting in which a device lists the calibrations it sent.
    internal const string CalibrationsKey = "lfCalibrations";

    /// The most calibrations a device lists.
    internal const int MaxCalibrationsListed = 12;

    /// A calibration is shared this long after its finger stick.
    internal static readonly TimeSpan CalibrationSharedFor = TimeSpan.FromHours(26);

    /// Where a calibration can stand, as the app names it.
    private static readonly HashSet<string> CalibrationStatuses = new(StringComparer.Ordinal)
    {
        "sent", "not_sent", "refused", "queued", "accepted", "rejected", "expired", "replaced", "unknown",
    };

    /// <summary>
    /// The patient's calibrations of the last day, oldest first, as the bundle's "calibrations" part
    /// gives them: what each phone or Mac lists, with its user's name. A watch is no source: its
    /// client settings are a copy of its iPhone's.
    /// </summary>
    internal static JsonObject CalibrationsPart(List<Device> devices, DateTime now)
    {
        var watches = devices.Select(NamedWatch).OfType<Guid>().ToHashSet();
        var shared = new List<(double At, string Id, JsonObject Entry)>();
        foreach (var device in devices)
        {
            if (IsWatchApp(device) || watches.Contains(device.Id)) continue;
            if (device.ClientSettings[CalibrationsKey] is not JsonArray listed) continue;
            foreach (var node in listed.Take(MaxCalibrationsListed))
            {
                if (ParseCalibration(node, now) is not { } entry) continue;
                var id = entry["id"]!.GetValue<string>();
                if (shared.Any(s => s.Id == id)) continue;
                entry["by"] = SetterName(device, devices);
                shared.Add((entry["at"]!.GetValue<double>(), id, entry));
            }
        }
        var calibrations = new JsonArray();
        foreach (var (_, _, entry) in shared.OrderBy(s => s.At).ThenBy(s => s.Id, StringComparer.Ordinal))
        {
            calibrations.Add((JsonNode)entry);
        }
        return new JsonObject { ["calibrations"] = calibrations };
    }

    /// One listed calibration, checked and copied field by field; null when anything is off or it is too old.
    private static JsonObject? ParseCalibration(JsonNode? node, DateTime now)
    {
        if (node is not JsonObject listed) return null;
        if (listed["id"] is not JsonValue idValue || !idValue.TryGetValue<string>(out var id)
            || id.Length is 0 or > 64)
            return null;
        if (listed["status"] is not JsonValue statusValue || !statusValue.TryGetValue<string>(out var status)
            || !CalibrationStatuses.Contains(status))
            return null;
        if (Swift.Dbl(listed["at"]) is not (> 0 and < 4_102_444_800 and var at)) return null;
        if (Swift.Dbl(listed["mgdl"]) is not (>= 20 and <= 600 and var mgdl)) return null;
        var measured = DateTime.UnixEpoch.AddSeconds(at);
        if (now - measured > CalibrationSharedFor || measured > now.AddMinutes(10)) return null;
        var sentAt = Swift.Dbl(listed["sentAt"]) is > 0 and < 4_102_444_800 and var sent ? sent : at;
        var statusAt = Swift.Dbl(listed["statusAt"]) is > 0 and < 4_102_444_800 and var changed ? changed : sentAt;
        return new JsonObject
        {
            ["id"] = id,
            ["at"] = at,
            ["mgdl"] = Math.Round(mgdl),
            ["status"] = status,
            ["statusAt"] = statusAt,
            ["sentAt"] = sentAt,
            ["events"] = CalibrationEvents(listed["events"]),
            ["flags"] = CalibrationFlags(listed["flags"]),
        };
    }

    /// The most status changes or warnings passed on with one calibration.
    private const int MaxCalibrationDetails = 12;

    /// A calibration's status changes, <c>[{"status", "at", "reason", "local"}]</c>: those that are well formed.
    private static JsonArray CalibrationEvents(JsonNode? node)
    {
        var events = new JsonArray();
        if (node is not JsonArray listed) return events;
        foreach (var item in listed.Take(MaxCalibrationDetails))
        {
            if (item is not JsonObject e || ShortText(e["status"], 20) is not { } status
                || !CalibrationStatuses.Contains(status)
                || Swift.Dbl(e["at"]) is not (> 0 and < 4_102_444_800 and var at))
                continue;
            var copy = new JsonObject { ["status"] = status, ["at"] = at, ["local"] = Swift.Dbl(e["local"]) is 1 };
            if (ShortText(e["reason"], 300) is { } reason) copy["reason"] = reason;
            events.Add((JsonNode)copy);
        }
        return events;
    }

    /// The warnings a calibration was sent with, <c>[{"id", "title", "detail", "blocks"}]</c>.
    private static JsonArray CalibrationFlags(JsonNode? node)
    {
        var flags = new JsonArray();
        if (node is not JsonArray listed) return flags;
        foreach (var item in listed.Take(MaxCalibrationDetails))
        {
            if (item is not JsonObject f || ShortText(f["id"], 40) is not { } id
                || ShortText(f["title"], 160) is not { } title)
                continue;
            flags.Add((JsonNode)new JsonObject
            {
                ["id"] = id,
                ["title"] = title,
                ["detail"] = ShortText(f["detail"], 500) ?? "",
                ["blocks"] = Swift.Dbl(f["blocks"]) is 1,
            });
        }
        return flags;
    }

    /// A text of at most <paramref name="limit"/> characters, and not empty; else null.
    private static string? ShortText(JsonNode? node, int limit) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 && text.Length <= limit
            ? text
            : null;

    /// Keeps the bundle's "calibrations" part for this pass; it ends the open apps' long polls when it changed.
    private Task ShareCalibrationsAsync(List<Device> devices, PatientState state)
    {
        state.KeepCalibrationsPart(CalibrationsPart(devices, UtcNow));
        return Task.CompletedTask;
    }
}
