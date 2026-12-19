using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;

namespace Jarvis.Tests;

// Owner decision, 19 December 2026: with PaidAI:BudgetEnforced = false, prepaid provider credit is the only spending limit.
// Core then refuses no work for spending, but still records every reservation and keeps the pause and replay guards.
// Fixture policy converts 1 USD to 1 GBP with a £100 ceiling. No provider call.
public sealed class BudgetSwitchTests
{
    private static readonly ModelRoute Route = new("openai", "realtime-fixture", "Realtime", "policy-1", "rates-1", new DateOnly(2026, 11, 1), 1, 1, 100);

    private static (InMemoryRuntimeStore Store, UsageBudget Budget) Create()
    {
        var clock = new BudgetClock(); var store = new InMemoryRuntimeStore();
        return (store, new UsageBudget(store, clock, new MutableBudgetSource(MutableBudgetSource.Fixture(clock.Now, "Production"))));
    }

    // Tiny USD limits, a tiny Forge allowance and a tiny Serious cap: every one would refuse a $150 reservation.
    private static BudgetLimits Tiny(bool enforced) => new(1, 1, 1, 1, 1, VoiceSeriousDailyGbp: 1, ForgeMonthlyGbp: 1, Enforced: enforced);

    [Fact]
    public async Task With_enforcement_on_a_reservation_over_the_limits_is_refused()
    {
        var (store, budget) = Create();
        var error = await Assert.ThrowsAsync<DomainException>(() =>
            budget.ReserveAsync(Guid.NewGuid(), Guid.NewGuid(), Route, VoiceMode.Everyday, 150m, Tiny(true), default));
        Assert.Equal(429, error.StatusCode);
        Assert.Empty(await store.ReadAsync(s => s.UsageReservations.Values.ToArray()));
    }

    [Theory]
    [InlineData(VoiceMode.Everyday, null)]
    [InlineData(VoiceMode.Serious, null)]
    [InlineData(VoiceMode.Everyday, UsageProgrammes.Forge)]
    public async Task With_enforcement_off_spending_limits_refuse_nothing_and_usage_is_still_recorded(VoiceMode mode, string? programme)
    {
        var (store, budget) = Create();
        for (var i = 0; i < 2; i++)   // two windows, each above the £100 ceiling and every USD, Serious and Forge limit
            await budget.ReserveAsync(Guid.NewGuid(), Guid.NewGuid(), Route, mode, 150m, Tiny(false), default, programme: programme);
        var (reservations, commitments, attempts) = await store.ReadAsync(s =>
            (s.UsageReservations.Count, s.GbpCommitments.Count, s.ProviderAttempts.Values.Count(a => a.Outcome == ProviderAttemptOutcome.Preparing)));
        Assert.Equal((2, 2, 2), (reservations, commitments, attempts));
    }

    [Fact]
    public async Task With_enforcement_off_a_text_reservation_over_the_limits_is_admitted()
    {
        var (store, budget) = Create();
        await budget.ReserveAsync(Guid.NewGuid(), Guid.NewGuid(), "fixture", 150m, Tiny(false), default, UsageLane.Background, ProviderIds.Anthropic);
        Assert.Single(await store.ReadAsync(s => s.UsageReservations.Values.ToArray()));
    }

    [Fact]
    public async Task With_enforcement_off_the_global_pause_and_replay_guards_still_refuse()
    {
        var (store, budget) = Create();
        var id = Guid.NewGuid();
        await budget.ReserveAsync(id, Guid.NewGuid(), "fixture", 1m, Tiny(false), default, UsageLane.Interactive, ProviderIds.OpenAi);
        var replay = await Assert.ThrowsAsync<DomainException>(() =>
            budget.ReserveAsync(id, Guid.NewGuid(), "fixture", 1m, Tiny(false), default, UsageLane.Interactive, ProviderIds.OpenAi));
        Assert.Equal(409, replay.StatusCode);
        await store.UpdateAsync(s => { s.AgentControls = s.AgentControls with { PaidAiPaused = true }; return true; });
        var paused = await Assert.ThrowsAsync<DomainException>(() =>
            budget.ReserveAsync(Guid.NewGuid(), Guid.NewGuid(), "fixture", 1m, Tiny(false), default, UsageLane.Interactive, ProviderIds.OpenAi));
        Assert.Equal(503, paused.StatusCode);
    }

    [Fact]
    public void The_switch_defaults_to_enforced() => Assert.True(new BudgetLimits(1, 1, 1).Enforced);
}
