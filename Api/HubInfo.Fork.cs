using System.Diagnostics.CodeAnalysis;

namespace LFHub.Api;

public static partial class HubInfo
{
    /// <summary>
    /// Fork: the hub sends a phone's alarm pushes to the watch the phone names, and an alarm handled
    /// on either one is handled on both (<see cref="Engine.HubEngine.LinkedAlarmHandledAsync"/>).
    /// </summary>
    public const string WatchLink = "watchLink";

    /// <summary>
    /// Fork: a phone of any role invites its watch (POST /v1/device/watch-invite), which joins at
    /// POST /v1/join/watch, and the watch app may push with its iPhone app's key.
    /// </summary>
    public const string WatchInvite = "watchInvite";

    /// <summary>
    /// Fork: the patient's users, each with their devices and a name Pager shows everywhere
    /// (GET /v1/users, PUT /v1/users/{id}/name).
    /// </summary>
    public const string Users = "users";

    /// <summary>
    /// Fork: GET /v1/patient/bundle/changes gives only the bundle's parts that changed since the
    /// version an app has, and GET /v1/pager/messages waits for a change to Pager.
    /// </summary>
    public const string BundleChanges = "bundleChanges";

    /// <summary>Fork: tapbacks on Pager's messages (POST /v1/pager/react/{id}), as Messages has them.</summary>
    public const string Tapbacks = "tapbacks";

    /// <summary>Fork: an admin renames any of the patient's devices (PUT /v1/devices/{id}/name).</summary>
    public const string DeviceNames = "deviceNames";

    /// <summary>
    /// Fork: an app that reports this has a notification category of its own for each alarm, with its two
    /// snoozes and Acknowledge; the hub names it on the alarm's pushes ("lfhub-alarm-" and its id). The
    /// watch's Snooze can carry its length (<c>units</c>).
    /// </summary>
    public const string QuickSnooze = "quickSnooze";

    /// <summary>
    /// Fork: a meal reminder set on one device shows on all of the patient's devices: the bundle's
    /// "meals" part, GET /v1/meals, and PUT /v1/device/meals with the device's meal token.
    /// </summary>
    public const string Meals = "meals";

    [SuppressMessage("Performance", "CA1810:Initialize reference type static fields inline",
        Justification = "Adds the fork's features to the list in HubInfo.cs without changing its line.")]
    /// <summary>
    /// The CGM calibrations the patient's devices sent show on all of them: the bundle's
    /// "calibrations" part, from each device's "lfCalibrations" client setting.
    /// </summary>
    public const string Calibrations = "calibrations";

    static HubInfo() => Features = [.. Features, WatchLink, WatchInvite, Users, BundleChanges, Tapbacks, DeviceNames, QuickSnooze, Meals, Calibrations];
}
