using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Workflows;

public sealed record SetTimerRequest(Guid RequestId, int Seconds, string? Label = null);
public sealed record TimerView(Guid Id, string Label, DateTimeOffset DueAt, string Status);

/// <summary>
/// ADR 0072: an owner timer is an outbox notice of category Timer. It is released when due even during quiet hours or an agent pause
/// (the owner set it explicitly), never if cancelled, and its push carries no label. It never acts on a device. No model call or cost.
/// </summary>
public static class Timers
{
    public const int MinimumSeconds = 10, MaximumSeconds = 24 * 60 * 60, MaximumActive = 20, MaximumLabel = 80;
    public const string DefaultLabel = "Timer";
    public static readonly TimeSpan Grace = TimeSpan.FromHours(1);

    public static bool IsTimer(AgentNotification n) => n.Category == NotificationCategories.Timer;
    public static bool Active(AgentNotification n, DateTimeOffset now) => IsTimer(n) && n.CancelledAt is null && !n.Delivered && n.ExpiresAt > now;
    public static bool Releasable(AgentNotification n, DateTimeOffset now) => Active(n, now) && n.DeliverAfter <= now;
    public static void Release(RuntimeState s, DateTimeOffset now)
    {
        foreach (var timer in s.AgentOutbox.Values.Where(n => Releasable(n, now)).ToList())
            s.AgentOutbox[timer.Id] = timer with { Delivered = true };
    }

    public static string Label(string? label)
    {
        var text = (label ?? "").Trim();
        if (text.Length == 0) return DefaultLabel;
        Guard.Require(text.Length <= MaximumLabel && !text.Any(char.IsControl), 400, "A timer label is plain text of at most 80 characters.");
        return text;
    }

    public static TimerView View(AgentNotification n, DateTimeOffset now) => new(n.Id, n.Title, n.DeliverAfter,
        n.CancelledAt is not null ? "cancelled" : n.Delivered ? "done" : n.ExpiresAt <= now ? "expired" : "running");

    public static TimerView Set(RuntimeState s, SetTimerRequest request, DateTimeOffset now)
    {
        Guard.Require(request.RequestId != Guid.Empty, 400, "A request ID is required.");
        Guard.Require(request.Seconds is >= MinimumSeconds and <= MaximumSeconds, 400, "A timer runs from 10 seconds to 24 hours.");
        var label = Label(request.Label);
        if (s.AgentOutbox.TryGetValue(request.RequestId, out var existing))
        {
            Guard.Require(IsTimer(existing) && existing.Title == label && (existing.DeliverAfter - existing.CreatedAt).TotalSeconds == request.Seconds, 409,
                "That request ID was already used for a different timer.");
            return View(existing, now);
        }
        Guard.Require(s.AgentOutbox.Values.Count(n => Active(n, now)) < MaximumActive, 409, "At most 20 timers can run at once.");
        var due = now.AddSeconds(request.Seconds);
        var timer = new AgentNotification(request.RequestId, Guid.Empty, label, now, due, due + Grace, Category: NotificationCategories.Timer);
        s.AgentOutbox.Add(timer.Id, timer);
        return View(timer, now);
    }

    public static TimerView Cancel(RuntimeState s, Guid id, DateTimeOffset now)
    {
        Guard.Require(s.AgentOutbox.TryGetValue(id, out var timer) && IsTimer(timer!), 404, "Timer not found.");
        if (timer!.CancelledAt is null && !timer.Delivered && timer.ExpiresAt > now)
            s.AgentOutbox[id] = timer = timer with { CancelledAt = now };
        return View(timer, now);   // after release this is a no-op that reports it already fired
    }

    public static IReadOnlyList<TimerView> List(RuntimeState s, DateTimeOffset now) =>
        s.AgentOutbox.Values.Where(n => Active(n, now)).OrderBy(n => n.DeliverAfter).ThenBy(n => n.Id).Select(n => View(n, now)).ToArray();
}

public sealed class TimerService(IRuntimeStore store, TimeProvider clock)
{
    public Task<TimerView> SetAsync(SetTimerRequest request, CancellationToken ct = default) => store.UpdateAsync(s => Timers.Set(s, request, clock.GetUtcNow()), ct);
    public Task<TimerView> CancelAsync(Guid id, CancellationToken ct = default) => store.UpdateAsync(s => Timers.Cancel(s, id, clock.GetUtcNow()), ct);
    public Task<IReadOnlyList<TimerView>> ListAsync(CancellationToken ct = default) => store.ReadAsync(s => Timers.List(s, clock.GetUtcNow()), ct);
}
