using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0046 storage: the Lab-sources PIN record (hash and guessing state only), its revision guard, the Origin of a registry change,
// and privacy: the PIN is never exported and erasure removes it. The same scenario runs on the in-memory store and on PostgreSQL.
public sealed class LabSourcePinStorageTests
{
    private const string Owner = "owner";
    private static readonly DateTimeOffset At = new(2026, 12, 2, 23, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Hash = Enumerable.Range(1, 32).Select(x => (byte)x).ToArray();
    private static readonly byte[] Salt = Enumerable.Range(101, 16).Select(x => (byte)x).ToArray();

    internal static LabSourcePinRecord Pin(long revision, int failures = 0, DateTimeOffset? lockedUntil = null, bool enabled = true) =>
        new(Owner, Hash, Salt, 600_000, failures, lockedUntil, enabled, At, revision);

    private static void AssertSame(LabSourcePinRecord expected, LabSourcePinRecord? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal((expected.OwnerScope, Convert.ToHexString(expected.Hash), Convert.ToHexString(expected.Salt), expected.Iterations, expected.Failures,
                expected.LockedUntil, expected.Enabled, expected.SetAt, expected.Revision),
            (actual.OwnerScope, Convert.ToHexString(actual.Hash), Convert.ToHexString(actual.Salt), actual.Iterations, actual.Failures,
                actual.LockedUntil, actual.Enabled, actual.SetAt, actual.Revision));
    }

    internal static async Task Scenario(ICoreTransaction store)
    {
        await store.ExecuteAsync(async w =>
        {
            Assert.Null(await w.ReadLabSourcePinAsync(Owner));
            await w.SaveLabSourcePinAsync(Pin(1));
            AssertSame(Pin(1), await w.ReadLabSourcePinAsync(Owner));                                      // staged values are seen at once
            return 0;
        });
        await store.ExecuteAsync(async w =>
        {
            AssertSame(Pin(1), await w.ReadLabSourcePinAsync(Owner));
            Assert.Null(await w.ReadLabSourcePinAsync("someone-else"));
            return 0;
        });
        // Each save advances the revision by exactly one: a repeat, a skip and a first save over an existing PIN are all refused.
        foreach (var stale in new[] { Pin(1, failures: 9), Pin(3), Pin(0) })
            Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() =>
                store.ExecuteAsync(async w => { await w.SaveLabSourcePinAsync(stale); return 0; }))).StatusCode);
        await store.ExecuteAsync(async w => { AssertSame(Pin(1), await w.ReadLabSourcePinAsync(Owner)); return 0; });
        // The guessing state is updated in place, twice in one transaction.
        await store.ExecuteAsync(async w =>
        {
            await w.SaveLabSourcePinAsync(Pin(2, failures: 4));
            await w.SaveLabSourcePinAsync(Pin(3, failures: 5, lockedUntil: At.AddMinutes(15)));
            return 0;
        });
        await store.ExecuteAsync(async w => { AssertSame(Pin(3, failures: 5, lockedUntil: At.AddMinutes(15)), await w.ReadLabSourcePinAsync(Owner)); return 0; });
        // A failed transaction leaves the PIN as it was.
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ExecuteAsync<int>(async w =>
        {
            await w.SaveLabSourcePinAsync(Pin(4, enabled: false));
            throw new InvalidOperationException("rolled back");
        }));
        await store.ExecuteAsync(async w => { Assert.Equal(3, (await w.ReadLabSourcePinAsync(Owner))!.Revision); return 0; });
        // A stored PIN deleted in a transaction can't be set again in that transaction, whatever the revision; nothing changes.
        foreach (var again in new[] { Pin(1), Pin(4) })
            Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => store.ExecuteAsync(async w =>
            {
                await w.DeleteLabSourcePinAsync(Owner);
                Assert.Null(await w.ReadLabSourcePinAsync(Owner));
                await w.SaveLabSourcePinAsync(again);
                return 0;
            }))).StatusCode);
        await store.ExecuteAsync(async w => { AssertSame(Pin(3, failures: 5, lockedUntil: At.AddMinutes(15)), await w.ReadLabSourcePinAsync(Owner)); return 0; });
        // Removing the PIN: gone inside the transaction, can't be set again in the same one, and can be set afresh afterwards.
        await store.ExecuteAsync(async w =>
        {
            await w.DeleteLabSourcePinAsync(Owner);
            Assert.Null(await w.ReadLabSourcePinAsync(Owner));
            await w.DeleteLabSourcePinAsync(Owner);                                                        // removing nothing is fine
            return 0;
        });
        Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => store.ExecuteAsync(async w =>
        {
            await w.SaveLabSourcePinAsync(Pin(1)); await w.DeleteLabSourcePinAsync(Owner); await w.SaveLabSourcePinAsync(Pin(1));
            return 0;
        }))).StatusCode);
        // The same holds when there was no PIN to delete.
        Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => store.ExecuteAsync(async w =>
        {
            await w.DeleteLabSourcePinAsync(Owner); await w.SaveLabSourcePinAsync(Pin(1));
            return 0;
        }))).StatusCode);
        await store.ExecuteAsync(async w =>
        {
            Assert.Null(await w.ReadLabSourcePinAsync(Owner));
            await w.SaveLabSourcePinAsync(Pin(1, failures: 0));
            return 0;
        });
        // Wrong guesses counted from many callers at once are never lost.
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.ExecuteAsync(async w =>
        {
            var current = (await w.ReadLabSourcePinAsync(Owner))!;
            await w.SaveLabSourcePinAsync(current with { Failures = current.Failures + 1, Revision = current.Revision + 1 });
            return 0;
        })));
        await store.ExecuteAsync(async w =>
        {
            var pin = (await w.ReadLabSourcePinAsync(Owner))!;
            Assert.Equal((8, 9L), (pin.Failures, pin.Revision));
            // A registry change records where it came from; the browser leaves it empty.
            await w.SaveLabSourceAsync(LabSourceStorageTests.Source());
            await w.AddLabSourceChangeAsync(LabSourceStorageTests.Change(1));
            await w.AddLabSourceChangeAsync(LabSourceStorageTests.Change(2) with { Origin = "device-7" });
            return 0;
        });
    }

    internal static void AssertExport(CoreDataExport export)
    {
        Assert.Equal([null, "device-7"], export.LabSourceChanges!.OrderBy(x => x.Sequence).Select(x => x.Origin));
        // The PIN is never exported: not the record, the hash or the salt.
        var json = System.Text.Json.JsonSerializer.Serialize(export);
        Assert.DoesNotContain("SourcePin", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToBase64String(Hash), json);
        Assert.DoesNotContain(Convert.ToBase64String(Salt), json);
    }

    [Fact]
    public async Task The_PIN_record_is_stored_guarded_by_revision_and_never_exported()
    {
        using var host = new JarvisApiFactory();
        var store = host.Services.GetRequiredService<ICoreTransaction>();
        await Scenario(store);
        AssertExport(await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Erasure_removes_the_PIN()
    {
        using var host = new JarvisApiFactory();
        var store = host.Services.GetRequiredService<ICoreTransaction>();
        await store.ExecuteAsync(async w => { await w.SaveLabSourcePinAsync(Pin(1)); return 0; });
        // Core refuses transactions after erasure until it is reopened, so the store is inspected directly.
        var boundary = host.Services.GetRequiredService<MemoryPrivacyBoundary>();
        var pins = (System.Collections.ICollection)typeof(MemoryPrivacyBoundary)
            .GetProperty("LabSourcePins", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(boundary)!;
        Assert.Single(pins);
        await LabSourceStorageTests.Erase(host.CreateAuthorisedClient());
        Assert.Empty(pins);
    }
}

public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task The_Lab_sources_PIN_is_stored_relationally_survives_restart_and_is_erased()
    {
        await using var database = await TestDatabase.CreateAsync();
        using (var first = new PostgresApiFactory(database.ConnectionString))
            await LabSourcePinStorageTests.Scenario(first.Services.GetRequiredService<ICoreTransaction>());
        using var restarted = new PostgresApiFactory(database.ConnectionString);
        var store = restarted.Services.GetRequiredService<ICoreTransaction>();
        await store.ExecuteAsync(async w => { Assert.Equal((8, 9L), ((await w.ReadLabSourcePinAsync("owner"))!.Failures, (await w.ReadLabSourcePinAsync("owner"))!.Revision)); return 0; });
        LabSourcePinStorageTests.AssertExport(await restarted.Services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow));
        using var owner = restarted.AuthorisedClient();
        var factory = restarted.Services.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<Jarvis.Persistence.SessionDbContext>>();
        await using (var before = await factory.CreateDbContextAsync()) Assert.Equal(1, await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.CountAsync(before.LabSourcePins));
        await LabSourceStorageTests.Erase(owner);
        await using var db = await factory.CreateDbContextAsync();
        Assert.Equal(0, await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.CountAsync(db.LabSourcePins));
    }
}
