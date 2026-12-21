namespace LFHub.Engine.Alarms;

/// <summary>
/// Fork: an alert is titled with the name its alarm was given ("Stuck High BG Alert"), so two
/// alarms of one type read apart. An alarm still named for its type keeps the type's title, and
/// its phase title ("Override Ending Soon"). A renamed alarm's phase title leads its body.
/// LoopFollow does the same (AlarmTitle.swift).
/// </summary>
public static class AlarmTitle
{
    /// <summary>The name, when it is the alarm's own and not its type's.</summary>
    public static string? OwnName(Alarm alarm)
    {
        var name = alarm.Name.Trim();
        return string.IsNullOrEmpty(name) || name == alarm.Type.RawValue() ? null : name;
    }

    /// <summary>The alert's title.</summary>
    public static string Title(Alarm alarm, string? phaseTitle) =>
        OwnName(alarm) ?? phaseTitle ?? alarm.Type.RawValue();

    /// <summary>The alert's body: a renamed alarm's phase title first, on its own line.</summary>
    public static string? Body(Alarm alarm, string? phaseTitle, string? body) =>
        OwnName(alarm) is null || phaseTitle is null ? body
            : body is null ? phaseTitle : $"{phaseTitle}\n{body}";
}
