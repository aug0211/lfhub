using LFHub.Apns;
using LFHub.Db;

namespace LFHub.Tests.Fakes;

internal sealed partial class FakeApns
{
    public sealed record WidgetPush(string Token, string Topic, string Priority, string Environment);

    /// Fork: the watch complication pushes, in the order they went out.
    public List<WidgetPush> Widgets { get; } = [];

    /// Fork: answers each watch complication push; <see cref="Result"/> when unset.
    public Func<WidgetPush, PushResult>? WidgetResult { get; set; }

    /// Fork: the device token each alarm push went to, in the order of <see cref="Alarms"/>.
    public List<string> AlarmTokens { get; } = [];

    /// Fork: the device token each alarm stop went to, in the order of <see cref="Stops"/>.
    public List<string> StopTokens { get; } = [];

    public Task<PushResult> SendWidgetsAsync(ApnsConfig cfg, string token, string topic, string priority,
        CancellationToken ct)
    {
        var push = new WidgetPush(token, topic, priority, cfg.Environment);
        Widgets.Add(push);
        return Task.FromResult(WidgetResult?.Invoke(push) ?? Result);
    }

    /// Fork: the pushes that take a meal reminder's alarm off, with the device token each went to.
    public List<(string Token, string MealId, string By, DateTime DueAt)> MealsEnded { get; } = [];

    public Task<PushResult> SendMealEndedAsync(ApnsConfig cfg, string mealId, string by, DateTime dueAt,
        CancellationToken ct)
    {
        MealsEnded.Add((cfg.Token, mealId, by, dueAt));
        Sent.Add("mealended");
        return Task.FromResult(Result);
    }

    /// Fork: the pages, with the device token each went to, in the order they went out.
    public List<(string Token, PagePush Page, bool Critical)> Pages { get; } = [];

    /// Fork: answers each page push by its device token; <see cref="Result"/> when unset.
    public Func<string, PushResult>? PageResult { get; set; }

    /// Pages go to several people at once, some after an await, so they are recorded under a lock.
    public Task<PushResult> SendPageAsync(ApnsConfig cfg, PagePush page, bool critical, CancellationToken ct)
    {
        lock (Pages) Pages.Add((cfg.Token, page, critical));
        return Task.FromResult(PageResult?.Invoke(cfg.Token) ?? Result);
    }
}
