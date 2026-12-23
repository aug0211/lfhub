using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LFHub.Apns;
using LFHub.Db;
using LFHub.Engine.State;

namespace LFHub.Engine;

/// <summary>
/// Fork: a meal reminder set on one device shows on all of the patient's devices. Each device lists
/// the reminders it set, once Trio confirmed them, in the <see cref="MealsSetKey"/> client setting,
/// as <c>[{"id", "dueAt" (Unix seconds), "carbs", "bolus"}]</c>; the hub joins the lists into one
/// (<see cref="SharedMeals"/>), which the bundle's "meals" part and <c>GET /v1/meals</c> give every
/// device, with who set each. Every device's Live Activity, and a Mac's BG widget, counts down the
/// one due soonest (<see cref="MealFor"/>).
///
/// Each device controls only itself. One that hid or answered a reminder lists it in
/// <see cref="MealsHiddenKey"/> and no longer shows it; the others still do. Nobody ends a reminder
/// for the others: it leaves the list when the device that set it no longer lists it (Trio reported
/// a failure, or that device set a newer one), or ten minutes after it is due. A device that turned
/// its own alarm on for a reminder another device set lists it in <see cref="MealAlarmsKey"/>, and
/// is told with a push when that reminder leaves the list before it is due
/// (<see cref="TellMealsWithdrawnAsync"/>), so the alarm comes off there with LoopFollow closed.
///
/// An app's notification service extension has no device key. It reports its device's lists with
/// the device's meal token (<see cref="MealToken"/>), which does that and nothing else, so a
/// reminder Trio confirms while LoopFollow is closed is shared at once.
/// </summary>
public sealed partial class HubEngine
{
    /// The client setting in which a device lists the meal reminders it set that Trio confirmed.
    internal const string MealsSetKey = "lfMealsSet";

    /// The client setting in which a device lists the ids of the reminders it hid or answered.
    internal const string MealsHiddenKey = "lfMealsHidden";

    /// The client setting in which a device lists the ids of others' reminders it rings its own alarm for.
    internal const string MealAlarmsKey = "lfMealAlarms";

    /// The most reminders a device lists as set; a list of ids holds three times as many.
    internal const int MaxMealsListed = 20;

    /// A reminder is due within the hour; one listed as due later than this cannot be right.
    internal static readonly TimeSpan MealMaxAhead = TimeSpan.FromHours(2);

    /// <param name="DueAt">Unix seconds.</param>
    /// <param name="Device">The device that set it.</param>
    /// <param name="By">Its user's name, as Pager shows it.</param>
    public sealed record SharedMeal(string Id, double DueAt, double Carbs, double Bolus, Guid Device, string By)
    {
        internal DateTime Due => DateTime.UnixEpoch.AddSeconds(DueAt);
    }

    /// Each patient's shared reminders as of the last pass.
    private readonly ConcurrentDictionary<Guid, IReadOnlyList<SharedMeal>> _mealsShared = new();

    /// The device's app lists the reminders it set: it shares them, and shows the others'.
    internal static bool ListsMeals(Device device) => device.ClientSettings[MealsSetKey] is JsonArray;

    /// <summary>
    /// The patient's meal reminders, soonest first: what each device lists as set, until
    /// <see cref="MealEatNowFor"/> after it is due. A device on a version that lists none shares the
    /// one its own Live Activity counts down (<see cref="MealReminderKey"/>). A watch is no source:
    /// its client settings are a copy of its iPhone's, which lists the reminders the watch sent.
    /// </summary>
    internal static List<SharedMeal> SharedMeals(List<Device> devices, DateTime now)
    {
        var watches = devices.Select(NamedWatch).OfType<Guid>().ToHashSet();
        var shared = new List<SharedMeal>();
        foreach (var device in devices)
        {
            if (IsWatchApp(device) || watches.Contains(device.Id)) continue;
            foreach (var meal in MealsSetOn(device))
            {
                var due = MealDue(meal);
                if (now >= due + MealEatNowFor || due > now + MealMaxAhead) continue;
                var id = meal["id"]!.GetValue<string>();
                if (shared.Any(m => m.Id == id)) continue;
                shared.Add(new SharedMeal(id, meal["dueAt"]!.GetValue<double>(), meal["carbs"]!.GetValue<double>(),
                    meal["bolus"]!.GetValue<double>(), device.Id, SetterName(device, devices)));
            }
        }
        return shared.OrderBy(m => m.DueAt).ThenBy(m => m.Id, StringComparer.Ordinal).ToList();
    }

    private static List<JsonObject> MealsSetOn(Device device)
    {
        if (device.ClientSettings[MealsSetKey] is JsonArray listed)
            return listed.Take(MaxMealsListed).Select(ParseMeal).OfType<JsonObject>().ToList();
        var meals = new List<JsonObject>();
        if (ParseMeal(device.ClientSettings[MealReminderKey]) is { } meal) meals.Add(meal);
        return meals;
    }

    /// The name of the device's user; for a Mac no one claimed, the Mac's own.
    private static string SetterName(Device device, List<Device> devices) =>
        PersonOf(device, devices) is { } person && devices.FirstOrDefault(d => d.Id == person) is { } phone
            ? UserName(phone)
            : PageAlertText.ShortName(device.Name);

    /// The ids the device lists under <paramref name="key"/>.
    private static HashSet<string> MealIds(Device device, string key)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (device.ClientSettings[key] is not JsonArray listed) return ids;
        foreach (var node in listed.Take(MaxMealsListed * 3))
        {
            if (node is JsonValue value && value.TryGetValue<string>(out var id)) ids.Add(id);
        }
        return ids;
    }

    /// <summary>
    /// The reminder the device counts down, as a Live Activity's content state and a BG widget carry
    /// it: of the shared ones it did not hide or answer, the soonest still counting, else the newest
    /// that is due. A device on a version that lists none keeps the one it lists itself.
    /// </summary>
    internal static JsonObject? MealFor(Device device, IReadOnlyList<SharedMeal> shared, DateTime now)
    {
        if (!ListsMeals(device) && ParseMeal(device.ClientSettings[MealReminderKey]) is { } own
            && now < MealDue(own) + MealEatNowFor)
            return own;
        var hidden = MealIds(device, MealsHiddenKey);
        var showing = shared.Where(m => !hidden.Contains(m.Id)).ToList();
        var meal = showing.Where(m => now < m.Due).MinBy(m => m.DueAt)
            ?? showing.Where(m => now >= m.Due).MaxBy(m => m.DueAt);
        if (meal is null) return null;
        return new JsonObject { ["id"] = meal.Id, ["dueAt"] = meal.DueAt, ["carbs"] = meal.Carbs, ["bolus"] = meal.Bolus };
    }

    /// The meal the device's Live Activity shows now, of the patient's shared reminders as of this pass.
    internal JsonObject? MealForLiveActivity(Device device, DateTime now) =>
        MealFor(device, _mealsShared.TryGetValue(device.PatientId, out var shared) ? shared : Array.Empty<SharedMeal>(),
            now);

    /// <summary>
    /// The shared reminders as <paramref name="caller"/> shows them: without those it hid or answered.
    /// A watch leaves out what its iPhone did.
    /// </summary>
    public static List<SharedMeal> MealsFor(Device caller, List<Device> devices, DateTime now)
    {
        var hidden = MealIds(devices.FirstOrDefault(d => NamedWatch(d) == caller.Id) ?? caller, MealsHiddenKey);
        return SharedMeals(devices, now).Where(m => !hidden.Contains(m.Id)).ToList();
    }

    /// The reminders as the bundle's "meals" part and GET /v1/meals give them.
    public static JsonObject MealsPart(IEnumerable<SharedMeal> shared)
    {
        var meals = new JsonArray();
        foreach (var meal in shared)
        {
            meals.Add((JsonNode)new JsonObject
            {
                ["id"] = meal.Id,
                ["dueAt"] = meal.DueAt,
                ["carbs"] = meal.Carbs,
                ["bolus"] = meal.Bolus,
                ["by"] = meal.By,
            });
        }
        return new JsonObject { ["meals"] = meals };
    }

    /// <summary>
    /// A reminder that left the list before it was due, kept until then: the devices that ring their
    /// own alarm for it are told, each once.
    /// </summary>
    private sealed class WithdrawnMeal(SharedMeal meal)
    {
        public SharedMeal Meal { get; } = meal;

        /// The devices APNs took the push for.
        public HashSet<Guid> Told { get; } = [];

        /// How often the push to a device failed.
        public Dictionary<Guid, int> Failed { get; } = [];

        /// When the push to a device last failed.
        public Dictionary<Guid, DateTime> FailedAt { get; } = [];
    }

    /// Each patient's reminders withdrawn before they were due, until they would have been.
    private readonly ConcurrentDictionary<Guid, List<WithdrawnMeal>> _mealsWithdrawn = new();

    /// A push that tells a device of a withdrawn reminder is tried this many times.
    private const int MealEndedTries = 5;

    /// The least time between two of those tries. A pass runs for every upload, several a second
    /// as the open apps answer a changed list, and APNs is not back that soon.
    private static readonly TimeSpan MealEndedRetryAfter = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Joins the devices' lists into the patient's shared reminders for this pass and keeps the
    /// bundle's "meals" part, which ends the long polls of the open apps when it changed. A reminder
    /// that left the list before it was due is noted as withdrawn, for
    /// <see cref="TellMealsWithdrawnAsync"/> at the end of the pass. Nothing here waits: it runs
    /// ahead of the devices' alarm checks.
    /// </summary>
    private Task ShareMealsAsync(Guid patientId, List<Device> devices, PatientState state)
    {
        var now = UtcNow;
        var shared = SharedMeals(devices, now);
        var known = _mealsShared.TryGetValue(patientId, out var before);
        _mealsShared[patientId] = shared;
        state.KeepMealsPart(MealsPart(shared));

        foreach (var meal in shared.Where(m => before is null || before.All(b => b.Id != m.Id)))
        {
            _log.LogInformation("Meal reminder {Meal}, set on {Device}, shows on the patient's devices; due at {DueAt:HH:mm:ss} UTC",
                ShortMealId(meal.Id), meal.Device, meal.Due);
        }

        // One that is listed again was not withdrawn after all; one past its time needs no telling.
        var withdrawn = _mealsWithdrawn.GetOrAdd(patientId, _ => []);
        withdrawn.RemoveAll(w => now >= w.Meal.Due || shared.Any(m => m.Id == w.Meal.Id));
        if (!known || before is null) return Task.CompletedTask;

        foreach (var gone in before.Where(b => shared.All(m => m.Id != b.Id)))
        {
            if (now >= gone.Due)
            {
                _log.LogInformation("Meal reminder {Meal} is over", ShortMealId(gone.Id));
            }
            else if (ListsAnotherOnAnOlderVersion(gone, devices))
            {
                // That device's version lists only the reminder its own card shows: this one may
                // still count down there, behind a sooner one. No push takes an alarm off for that,
                // so a device with LoopFollow closed keeps its alarm. An open app still sees the
                // reminder leave the list and ends it there, until that device lists it again; that
                // lasts only while a device is on that version.
                _log.LogInformation("Meal reminder {Meal} is no longer listed by {Device}, which lists another: not taken for withdrawn",
                    ShortMealId(gone.Id), gone.Device);
            }
            else
            {
                _log.LogInformation("Meal reminder {Meal} is withdrawn before it is due: {Device} no longer lists it",
                    ShortMealId(gone.Id), gone.Device);
                withdrawn.Add(new WithdrawnMeal(gone));
            }
        }
        return Task.CompletedTask;
    }

    /// The device that set the reminder is on a version that lists one reminder only, and lists another.
    private static bool ListsAnotherOnAnOlderVersion(SharedMeal gone, List<Device> devices) =>
        devices.FirstOrDefault(d => d.Id == gone.Device) is { } setter && !ListsMeals(setter)
        && ParseMeal(setter.ClientSettings[MealReminderKey]) is not null;

    /// <summary>
    /// Tells each device that rings its own alarm for a withdrawn reminder, so the alarm comes off
    /// there with LoopFollow closed: once, until the reminder would have been due. A device that
    /// lists the alarm only after the reminder was withdrawn is told then; a push APNs refused is
    /// tried again, <see cref="MealEndedRetryAfter"/> apart. It runs after every device's alarm
    /// check, so a slow push never delays those.
    /// </summary>
    private async Task TellMealsWithdrawnAsync(Guid patientId, List<Device> devices, CancellationToken ct)
    {
        if (!_mealsWithdrawn.TryGetValue(patientId, out var withdrawn) || withdrawn.Count == 0) return;
        var now = UtcNow;
        foreach (var gone in withdrawn)
        {
            if (now >= gone.Meal.Due) continue;
            foreach (var device in devices)
            {
                if (device.Apns is null || device.Id == gone.Meal.Device || gone.Told.Contains(device.Id)
                    || !MealIds(device, MealAlarmsKey).Contains(gone.Meal.Id))
                    continue;
                var failed = gone.Failed.TryGetValue(device.Id, out var times) ? times : 0;
                if (failed >= MealEndedTries) continue;
                if (gone.FailedAt.TryGetValue(device.Id, out var failedAt) && now - failedAt < MealEndedRetryAfter) continue;
                var result = await _apns.SendMealEndedAsync(device.Apns, gone.Meal.Id, gone.Meal.By, gone.Meal.Due, ct);
                await TrackPushAsync(device.Id, result, PushKind.Device);
                if (result.Delivered)
                {
                    gone.Told.Add(device.Id);
                    _log.LogInformation("Meal reminder {Meal}: {Device} told to take its alarm off",
                        ShortMealId(gone.Meal.Id), device.Id);
                }
                else
                {
                    gone.Failed[device.Id] = failed + 1;
                    gone.FailedAt[device.Id] = now;
                    _log.LogWarning("Meal reminder {Meal}: telling {Device} to take its alarm off failed: {Status}",
                        ShortMealId(gone.Meal.Id), device.Id, result.Status);
                }
            }
        }
    }

    private static string ShortMealId(string id) => id[..Math.Min(8, id.Length)];

    /// <summary>
    /// What a device reports of its reminders, checked: the three lists, each within its size, every
    /// reminder with its four fields and every id a string. Null when anything is missing or wrong.
    /// </summary>
    public static JsonObject? CheckedMealLists(JsonObject reported)
    {
        if (reported[MealsSetKey] is not JsonArray set || set.Count > MaxMealsListed) return null;
        var meals = new JsonArray();
        foreach (var node in set)
        {
            if (ParseMeal(node) is not { } meal) return null;
            meals.Add((JsonNode)meal);
        }
        if (CheckedMealIds(reported[MealsHiddenKey]) is not { } hidden) return null;
        if (CheckedMealIds(reported[MealAlarmsKey]) is not { } alarms) return null;
        return new JsonObject { [MealsSetKey] = meals, [MealsHiddenKey] = hidden, [MealAlarmsKey] = alarms };
    }

    private static JsonArray? CheckedMealIds(JsonNode? node)
    {
        if (node is not JsonArray listed || listed.Count > MaxMealsListed * 3) return null;
        var ids = new JsonArray();
        foreach (var entry in listed)
        {
            if (entry is not JsonValue value || !value.TryGetValue<string>(out var id)
                || id.Length is 0 or > MaxMealIdLength)
                return null;
            ids.Add((JsonNode)JsonValue.Create(id)!);
        }
        return ids;
    }

    /// <summary>
    /// A device's meal token: its id and an HMAC of it keyed by the hash the hub keeps of the device's
    /// key, as its widget token is, under another label. It reports the device's reminders with
    /// <c>PUT /v1/device/meals</c> and does nothing else.
    /// </summary>
    public static string MealToken(Guid deviceId, string keyHash)
    {
        var id = deviceId.ToString();
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(keyHash), Encoding.UTF8.GetBytes("lfhub-meal:" + id));
        return id + "." + Convert.ToHexStringLower(mac);
    }

    /// <summary>Whether <paramref name="token"/> is the meal token of the device with this key hash.</summary>
    public static bool MealTokenMatches(string token, Guid deviceId, string keyHash) =>
        CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(MealToken(deviceId, keyHash)), Encoding.UTF8.GetBytes(token));
}
