using System.Text.Json.Nodes;
using LFHub.Db;
using LFHub.Engine;

namespace LFHub.Tests.Engine;

/// <summary>
/// Fork: the registrations a watch left behind, as when it joined the hub again, go once its phone
/// links the new one (HubEngine.StaleWatchesOf): watch app devices with its name, older than it, that
/// no phone links and that went unused for HubEngine.StaleWatchIdle; never the last admin device.
/// </summary>
public class StaleWatchTests
{
    private static readonly DateTime Now = new(2026, 12, 20, 2, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Patient = Guid.NewGuid();

    private static Device Watch(string name, DateTime created, DateTime? seen, string role = Roles.Member) => new()
    {
        Id = Guid.NewGuid(),
        PatientId = Patient,
        Name = name,
        Settings = new JsonObject(),
        Apns = new ApnsConfig("watch-token", "sandbox", "org.example.app.watchkitapp", "TEAM000000", "KEY0000000", "unused"),
        CreatedAt = created,
        LastSeenAt = seen,
        Role = role,
    };

    private static Device Phone(Device? watch, string role = Roles.Admin) => new()
    {
        Id = Guid.NewGuid(),
        PatientId = Patient,
        Name = "Dad's iPhone",
        Settings = new JsonObject(),
        Apns = new ApnsConfig("phone-token", "sandbox", "org.example.app", "TEAM000000", "KEY0000000", "unused"),
        CreatedAt = Now.AddDays(-30),
        Role = role,
        ClientSettings = watch is null ? new JsonObject() : new JsonObject { ["lfWatchDevice"] = watch.Id.ToString() },
    };

    [Fact]
    public void AnOlderUnlinkedWatchOfTheSameName_UnusedHalfAnHour_IsLeftOver()
    {
        var linked = Watch("Dad's Apple Watch Ultra", Now.AddHours(-1), Now);
        var old = Watch("Dad's Apple Watch Ultra", Now.AddDays(-3), Now - HubEngine.StaleWatchIdle);
        var phone = Phone(linked);
        Assert.Equal([old.Id], HubEngine.StaleWatchesOf(phone, [phone, linked, old], Now));
    }

    [Fact]
    public void OneStillInUse_ANewerOne_OrOneOfAnotherName_IsKept()
    {
        var linked = Watch("User's Apple Watch Series 11", Now.AddHours(-1), Now);
        var inUse = Watch("User's Apple Watch Series 11", Now.AddDays(-3), Now.AddMinutes(-10));
        var newer = Watch("User's Apple Watch Series 11", Now.AddMinutes(-30), Now.AddHours(-2));
        var other = Watch("Mom's Apple Watch", Now.AddDays(-3), Now.AddDays(-1));
        var phone = Phone(linked);
        Assert.Empty(HubEngine.StaleWatchesOf(phone, [phone, linked, inUse, newer, other], Now));
    }

    [Fact]
    public void OneAnotherPhoneLinks_IsKept()
    {
        var linked = Watch("Apple Watch", Now.AddHours(-1), Now);
        var theirs = Watch("Apple Watch", Now.AddDays(-3), Now.AddDays(-1));
        var phone = Phone(linked);
        var other = Phone(theirs);
        Assert.Empty(HubEngine.StaleWatchesOf(phone, [phone, other, linked, theirs], Now));
    }

    [Fact]
    public void ThePatientsLastAdmin_IsKept()
    {
        var linked = Watch("Dad's Apple Watch Ultra", Now.AddHours(-1), Now);
        var old = Watch("Dad's Apple Watch Ultra", Now.AddDays(-3), Now.AddDays(-1), Roles.Admin);
        var phone = Phone(linked, Roles.Member);
        Assert.Empty(HubEngine.StaleWatchesOf(phone, [phone, linked, old], Now));

        var admin = Phone(null);
        Assert.Equal([old.Id], HubEngine.StaleWatchesOf(phone, [phone, admin, linked, old], Now));
    }

    [Fact]
    public void APhoneThatLinksNoWatch_LeavesEveryoneBe()
    {
        var old = Watch("Dad's Apple Watch Ultra", Now.AddDays(-3), Now.AddDays(-1));
        var phone = Phone(null);
        Assert.Empty(HubEngine.StaleWatchesOf(phone, [phone, old], Now));
    }
}
