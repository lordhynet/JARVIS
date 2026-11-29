using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// Only canonically Preparing, unsettled voice work may be discarded at zero; anything that may have been sent keeps its hold.
public sealed class UndispatchedDiscardTests
{
    private static readonly ModelRoute Route = new("openai", "realtime-fixture", "Realtime", "policy-1", "rates-1", new DateOnly(2026, 11, 1), 1, 1, 100);

    private static async Task<(IServiceProvider Services, UsageBudget Budget, IRuntimeStore Store, Guid Id)> Reserved(ProviderFactory host)
    {
        var services = host.Services; var budget = services.GetRequiredService<UsageBudget>(); var id = Guid.NewGuid();
        await budget.ReserveAsync(id, Guid.NewGuid(), Route, VoiceMode.Everyday, 0.01m, new(5, 5, 5, 5, 5), default);
        return (services, budget, services.GetRequiredService<IRuntimeStore>(), id);
    }

    [Fact]
    public async Task A_preparing_unsettled_window_is_discarded_at_zero_and_marked_refused()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (_, budget, store, id) = await Reserved(host);
        Assert.True(await budget.DiscardUndispatchedAsync(id, default));
        Assert.Equal(0m, await store.ReadAsync(s => s.UsageReservations[id].ActualUsd));
        Assert.Equal(ProviderAttemptOutcome.Refused, await store.ReadAsync(s => s.ProviderAttempts[id].Outcome));
    }

    public static TheoryData<string> NotDiscardable => new() { "dispatched", "uncertain", "settled", "missing" };

    [Theory]
    [MemberData(nameof(NotDiscardable))]
    public async Task Work_that_may_have_been_sent_or_was_settled_is_never_discarded(string state)
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (_, budget, store, id) = await Reserved(host);
        switch (state)
        {
            case "dispatched": await budget.MarkVoiceDispatchedAsync(id, default); break;
            case "uncertain": await budget.MarkVoiceDispatchedAsync(id, default); await budget.MarkVoiceUncertainAsync(id, default); break;
            case "settled": await budget.SettleAsync(id, 0.004m, 10, 10, default); break;
            default: id = Guid.NewGuid(); break;
        }
        var before = await store.ReadAsync(s => (s.UsageReservations.GetValueOrDefault(id), s.ProviderAttempts.GetValueOrDefault(id)?.Outcome));
        Assert.False(await budget.DiscardUndispatchedAsync(id, default));
        Assert.Equal(before, await store.ReadAsync(s => (s.UsageReservations.GetValueOrDefault(id), s.ProviderAttempts.GetValueOrDefault(id)?.Outcome)));
    }
}
