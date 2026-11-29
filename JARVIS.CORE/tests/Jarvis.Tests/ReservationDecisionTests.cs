using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;

namespace Jarvis.Tests;

// The shared reservation decision (UsageBudget.Reserve) is the exact rule set the store path runs, so a composite transaction
// can admit work under its own lock without a second ledger. Fixture policy converts 1 USD to 1 GBP. No provider call.
public sealed class ReservationDecisionTests
{
    private static readonly ModelRoute Route = new("openai", "realtime-fixture", "Realtime", "policy-1", "rates-1", new DateOnly(2026, 11, 1), 1, 1, 100);
    private static BudgetLimits Limits(decimal? forge = 50) => new(10000, 10000, 10000, 10000, 10000, ForgeMonthlyGbp: forge);

    private static (InMemoryRuntimeStore Store, UsageBudget Budget, BudgetClock Clock, MutableBudgetSource Source) Create()
    {
        var clock = new BudgetClock(); var store = new InMemoryRuntimeStore();
        var source = new MutableBudgetSource(MutableBudgetSource.Fixture(clock.Now, "Production"));
        return (store, new UsageBudget(store, clock, source), clock, source);
    }

    private static string Records(RuntimeState s) => JsonSerializer.Serialize(new
    {
        Reservations = s.UsageReservations.Values.OrderBy(x => x.Id), Commitments = s.GbpCommitments.OrderBy(p => p.Key).Select(p => p.Value),
        Attempts = s.ProviderAttempts.Values.OrderBy(x => x.Id)
    });

    [Theory]
    [InlineData(null)]
    [InlineData(UsageProgrammes.Forge)]
    public async Task The_shared_decision_writes_exactly_what_the_store_path_writes(string? programme)
    {
        var (viaStore, budget, clock, source) = Create();
        var (direct, _, _, _) = Create();
        var id = Guid.NewGuid(); var session = Guid.NewGuid();
        await budget.ReserveAsync(id, session, Route, VoiceMode.Everyday, 3m, Limits(), default, programme: programme);
        await direct.UpdateAsync(s => UsageBudget.Reserve(s,
            new(id, session, Route.Model, 3m, Limits(), UsageLane.Voice, Route.Provider, VoiceMode.Everyday, Route, null, programme), ((IBudgetPolicySource)source).Read(s), clock.GetUtcNow()));
        Assert.Equal(await viaStore.ReadAsync(Records), await direct.ReadAsync(Records));
    }

    [Fact]
    public async Task The_shared_decision_enforces_the_Forge_sub_allowance_and_a_refusal_writes_nothing()
    {
        var (store, _, clock, source) = Create();
        UsageReservation Reserve(RuntimeState s, decimal amount) => UsageBudget.Reserve(s,
            new(Guid.NewGuid(), Guid.NewGuid(), "fixture", amount, Limits(forge: 5), UsageLane.Interactive, ProviderIds.OpenAi, null, null, null, UsageProgrammes.Forge),
            ((IBudgetPolicySource)source).Read(s), clock.GetUtcNow());
        await store.UpdateAsync(s => Reserve(s, 4m));
        var before = await store.ReadAsync(Records);
        var error = await Assert.ThrowsAsync<DomainException>(() => store.UpdateAsync(s => Reserve(s, 2m)));
        Assert.Equal(429, error.StatusCode); Assert.Equal(UsageProgrammes.ForgeAllowanceReached, error.Code);
        Assert.Equal(before, await store.ReadAsync(Records));
    }

    [Fact]
    public async Task The_shared_decision_refuses_a_replayed_dispatch_identity()
    {
        var (store, budget, clock, source) = Create();
        var id = Guid.NewGuid();
        await budget.ReserveAsync(id, Guid.NewGuid(), "fixture", 1m, Limits(), default, UsageLane.Interactive, ProviderIds.OpenAi);
        var error = await Assert.ThrowsAsync<DomainException>(() => store.UpdateAsync(s => UsageBudget.Reserve(s,
            new(id, Guid.NewGuid(), "fixture", 1m, Limits(), UsageLane.Interactive, ProviderIds.OpenAi, null, null, null, null), ((IBudgetPolicySource)source).Read(s), clock.GetUtcNow())));
        Assert.Equal(409, error.StatusCode);
    }
}
