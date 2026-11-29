using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Workflows;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// Paid work admitted inside the composite transaction uses the same shared reservation decision and ledgers as the ordinary
// path, and commits or rolls back with the rest of the composite operation. Synthetic limits; no provider call.
public sealed class CompositeReservationTests
{
    internal static readonly BudgetLimits Limits = new(5, 5, 5, 5, 5);
    internal static UsageReservationRequest Request(Guid id, string? programme = null) =>
        new(id, Guid.NewGuid(), "fixture", 0.01m, Limits, UsageLane.Interactive, ProviderIds.OpenAi, null, null, null, programme);
    internal static string Ledgers(RuntimeState s, Guid id) => JsonSerializer.Serialize(new
    {
        Reservation = s.UsageReservations.GetValueOrDefault(id), Commitment = s.GbpCommitments.GetValueOrDefault(id), Attempt = s.ProviderAttempts.GetValueOrDefault(id)
    });

    [Fact]
    public async Task A_composite_reservation_persists_the_same_ledgers_as_the_ordinary_path()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var services = host.Services; var store = services.GetRequiredService<IRuntimeStore>();
        var composite = Guid.NewGuid(); var ordinary = Guid.NewGuid();
        await services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => Task.FromResult(w.ReserveUsage(Request(composite))));
        await services.GetRequiredService<UsageBudget>().ReserveAsync(ordinary, Guid.NewGuid(), "fixture", 0.01m, Limits, default, UsageLane.Interactive, ProviderIds.OpenAi);
        var saved = await store.ReadAsync(s => s.UsageReservations[composite]);
        var reference = await store.ReadAsync(s => s.UsageReservations[ordinary]);
        Assert.Equal(reference with { Id = composite, RunId = saved.RunId, At = saved.At }, saved);
        Assert.True(await store.ReadAsync(s => s.GbpCommitments.ContainsKey(composite)));
    }

    [Fact]
    public async Task A_failure_later_in_the_composite_operation_leaves_no_reservation()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var services = host.Services; var id = Guid.NewGuid();
        await Assert.ThrowsAsync<DomainException>(() => services.GetRequiredService<ICoreTransaction>().ExecuteAsync<bool>(w =>
        {
            w.ReserveUsage(Request(id));
            throw new DomainException(409, "A later admission check failed.");
        }));
        Assert.Equal(Ledgers(new RuntimeState(), id), await services.GetRequiredService<IRuntimeStore>().ReadAsync(s => Ledgers(s, id)));
    }

    [Fact]
    public async Task A_composite_transaction_without_trusted_policy_refuses_paid_work()
    {
        var store = new InMemoryRuntimeStore(); var sessions = new InMemorySessionStore();
        var transaction = new MemoryCoreTransaction(store, sessions, new());
        var error = await Assert.ThrowsAsync<DomainException>(() => transaction.ExecuteAsync(w => Task.FromResult(w.ReserveUsage(Request(Guid.NewGuid())))));
        Assert.Equal(503, error.StatusCode);
        Assert.Empty(await store.ReadAsync(s => s.UsageReservations));
    }
}

public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Composite_reservation_commits_with_the_transaction_and_rolls_back_with_it()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString);
        var services = host.Services; var transaction = services.GetRequiredService<ICoreTransaction>(); var store = services.GetRequiredService<IRuntimeStore>();
        var kept = Guid.NewGuid(); var rolledBack = Guid.NewGuid();
        await transaction.ExecuteAsync(w => Task.FromResult(w.ReserveUsage(CompositeReservationTests.Request(kept))));
        await Assert.ThrowsAsync<DomainException>(() => transaction.ExecuteAsync<bool>(w =>
        {
            w.ReserveUsage(CompositeReservationTests.Request(rolledBack));
            throw new DomainException(409, "A later admission check failed.");
        }));
        Assert.True(await store.ReadAsync(s => s.UsageReservations.ContainsKey(kept) && s.GbpCommitments.ContainsKey(kept)));
        Assert.Equal(CompositeReservationTests.Ledgers(new RuntimeState(), rolledBack), await store.ReadAsync(s => CompositeReservationTests.Ledgers(s, rolledBack)));
    }
}
