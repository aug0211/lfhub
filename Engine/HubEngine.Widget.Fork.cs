using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LFHub.Db;

namespace LFHub.Engine;

/// <summary>
/// Fork: what a Mac's BG widget shows, fetched by the widget itself each time macOS reloads it, so it
/// stays current while LoopFollow is closed on that Mac. The widget keeps no device key: it reads with
/// a widget token (<see cref="WidgetToken"/>), which reads <c>GET /v1/widget</c> and nothing else.
/// </summary>
public sealed partial class HubEngine
{
    /// <summary>The client setting an iPhone keeps its Live Activity card's look in.</summary>
    internal const string CardSettingKey = "laCard";

    /// <summary>How far back the widget's graph reaches, as LoopFollow's LARecentReadings keeps it.</summary>
    internal static readonly TimeSpan WidgetGraph = TimeSpan.FromMinutes(190);

    /// <summary>
    /// The device whose Live Activity card a device's widget shows: for a Mac, the iPhone that
    /// claimed it; otherwise the device itself. Null for a Mac no iPhone claimed.
    /// </summary>
    internal static Device? CardSource(Device device, List<Device> devices) =>
        !IsMac(device) ? device
        : MacClaims(devices).FirstOrDefault(m => m.Id == device.Id)?.ClaimedBy is { } phone
            ? devices.FirstOrDefault(d => d.Id == phone)
            : null;

    /// <summary>
    /// The widget's view: the Live Activity snapshot the hub builds for the iPhone whose card it shows
    /// (with that phone's settings, as its unit), the readings of its graph, that phone's card look, and
    /// the meal reminder the device itself counts down, of those the patient's devices set
    /// (<see cref="MealFor"/>). Null while the hub has no snapshot for the patient.
    /// </summary>
    public JsonObject? WidgetBody(Device device, List<Device> devices)
    {
        if (!_runtimes.TryGetValue(device.PatientId, out var rt)) return null;
        var source = CardSource(device, devices);
        var now = UtcNow;
        if (rt.State.BuildSnapshot(ClientSettingsFor(source ?? device), now) is not { } snapshot) return null;
        var body = new JsonObject
        {
            ["snapshot"] = snapshot,
            ["readings"] = rt.State.WidgetReadings(now - WidgetGraph),
        };
        if (source?.ClientSettings[CardSettingKey] is JsonObject card) body["card"] = card.DeepClone();
        if (MealFor(device, SharedMeals(devices, now), now) is { } meal) body["meal"] = meal;
        return body;
    }

    /// <summary>
    /// A device's widget token: its id and an HMAC of it keyed by the hash the hub keeps of the device's
    /// key. It changes when the key does, and the hub stores nothing more for it.
    /// </summary>
    internal static string WidgetToken(Guid deviceId, string keyHash)
    {
        var id = deviceId.ToString();
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(keyHash), Encoding.UTF8.GetBytes("lfhub-widget:" + id));
        return id + "." + Convert.ToHexStringLower(mac);
    }

    /// <summary>The device id a widget token names, when it has the form of one.</summary>
    internal static Guid? WidgetTokenDevice(string token)
    {
        var dot = token.IndexOf('.', StringComparison.Ordinal);
        return dot > 0 && Guid.TryParse(token.AsSpan(0, dot), out var id) ? id : null;
    }

    /// <summary>Whether <paramref name="token"/> is the widget token of the device with this key hash.</summary>
    internal static bool WidgetTokenMatches(string token, Guid deviceId, string keyHash) =>
        CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(WidgetToken(deviceId, keyHash)), Encoding.UTF8.GetBytes(token));
}
