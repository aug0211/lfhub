using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LFHub.Db;

namespace LFHub.Engine;

/// <summary>
/// Fork: the meal reminder's countdown in the phone's Live Activity. The phone that sent a meal
/// or bolus with a reminder lists it in the <see cref="MealReminderKey"/> client setting, as
/// <c>{"id", "dueAt" (Unix seconds), "carbs", "bolus"}</c>, and drops the key once it has none.
/// Every Live Activity push to that phone carries it as <c>"meal"</c> in the content state, so
/// the countdown stays on the card as readings come in, until <see cref="MealEatNowFor"/> after
/// it is due. The card counts down on its own; the hub pushes again when the meal appears or
/// changes, when it falls due (the card then reads Eat now) and when it ends.
/// </summary>
public sealed partial class HubEngine
{
    /// The client setting in which a phone lists the meal reminder its Live Activity shows.
    internal const string MealReminderKey = "lfMealReminder";

    /// How long after it is due the card keeps the meal, reading Eat now.
    internal static readonly TimeSpan MealEatNowFor = TimeSpan.FromMinutes(10);

    /// Unix seconds before 2100: a due time past it cannot be right, and DateTime holds it.
    private const double LatestMealDueAt = 4_102_444_800;

    /// The longest command id the hub passes on.
    private const int MaxMealIdLength = 100;

    /// What each phone's Live Activity last showed of its meal, for the log.
    private readonly ConcurrentDictionary<Guid, string> _mealShown = new();

    /// <summary>
    /// The meal the phone's Live Activity shows now, as the content state carries it; null when it
    /// lists none, when the listing does not parse, or when it ended <see cref="MealEatNowFor"/>
    /// after it was due.
    /// </summary>
    internal static JsonObject? MealForLiveActivity(Device device, DateTime now) =>
        ParseMeal(device.ClientSettings[MealReminderKey]) is { } meal && now < MealDue(meal) + MealEatNowFor
            ? meal
            : null;

    /// <summary>The phone's listing with the four fields checked; null when one is missing or wrong.</summary>
    private static JsonObject? ParseMeal(JsonNode? node)
    {
        if (node is not JsonObject listed) return null;
        if (listed["id"] is not JsonValue idValue || !idValue.TryGetValue<string>(out var id) ||
            id.Length is 0 or > MaxMealIdLength)
            return null;
        if (!TryNumber(listed["dueAt"], out var dueAt) || dueAt is <= 0 or >= LatestMealDueAt) return null;
        if (!TryNumber(listed["carbs"], out var carbs) || carbs < 0) return null;
        if (!TryNumber(listed["bolus"], out var bolus) || bolus < 0) return null;
        return new JsonObject { ["id"] = id, ["dueAt"] = dueAt, ["carbs"] = carbs, ["bolus"] = bolus };
    }

    /// A JSON number, whatever type it was built from: parsed JSON, or a long or int set in code.
    private static bool TryNumber(JsonNode? node, out double number)
    {
        number = 0;
        return node is JsonValue value && value.GetValueKind() == JsonValueKind.Number &&
            double.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number) &&
            double.IsFinite(number);
    }

    private static DateTime MealDue(JsonObject meal) =>
        DateTime.UnixEpoch.AddSeconds(meal["dueAt"]!.GetValue<double>());

    /// "counting" until the meal is due, "due" after.
    private static string MealPhase(JsonObject meal, DateTime now) => now < MealDue(meal) ? "counting" : "due";

    /// <summary>
    /// What the meal adds to the Live Activity's fingerprint: the meal and its phase, so a meal
    /// that appears, changes, falls due or ends is pushed on the next pass. Empty without one.
    /// </summary>
    private static string MealFingerprint(JsonObject? meal, DateTime now) =>
        meal is null ? "" : " meal " + meal.ToJsonString() + " " + MealPhase(meal, now);

    /// The content state with the meal, when there is one.
    private static JsonObject WithMeal(JsonObject contentState, JsonObject? meal)
    {
        if (meal is not null) contentState["meal"] = meal.DeepClone();
        return contentState;
    }

    /// Logs what the phone's Live Activity shows of its meal, once for each change.
    private void NoteMealShown(Device device, JsonObject? meal, DateTime now)
    {
        var listed = device.ClientSettings[MealReminderKey];
        var malformed = meal is null && listed is not null && ParseMeal(listed) is null;
        var shown = malformed ? "malformed" : MealFingerprint(meal, now);
        var before = _mealShown.TryGetValue(device.Id, out var last) ? last : "";
        if (shown == before) return;
        _mealShown[device.Id] = shown;

        if (meal is not null)
        {
            var id = meal["id"]!.GetValue<string>();
            _log.LogInformation("Live Activity on {Device}: meal {Meal} due at {DueAt:HH:mm:ss} UTC, {Phase}",
                device.Id, id[..Math.Min(8, id.Length)], MealDue(meal), MealPhase(meal, now));
        }
        else if (malformed)
            _log.LogWarning("Live Activity on {Device}: the meal reminder it lists does not parse; it is left out",
                device.Id);
        else
            _log.LogInformation("Live Activity on {Device}: no meal countdown", device.Id);
    }
}
