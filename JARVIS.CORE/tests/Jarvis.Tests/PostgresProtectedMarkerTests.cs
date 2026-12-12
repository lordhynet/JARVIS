using System.Security.Cryptography;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>ADR 0073 slice 1: the D1 marker and the read-only verification of a restored copy. Synthetic keys and databases only.</summary>
public sealed partial class PostgresSessionTests
{
    private static ProtectedRecordProtector MarkerKeys(string activeKeyId, params (string Id, byte[] Key)[] keys) =>
        new(() => new() { ActiveKeyId = activeKeyId, Keys = keys.ToDictionary(k => k.Id, k => Convert.ToBase64String(k.Key)) });

    private sealed class MarkerFactory(string connection) : IDbContextFactory<SessionDbContext>
    {
        public SessionDbContext CreateDbContext() => new(new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(connection).Options);
    }

    [PostgresFact]
    public async Task ProtectedMarker_written_with_the_live_key_verifies_with_the_retained_keys_and_fails_without_them()
    {
        await using var database = await TestDatabase.CreateAsync(prefix: "jarvis_restore_t");
        var factory = new MarkerFactory(database.ConnectionString);
        var key1 = RandomNumberGenerator.GetBytes(32); var key2 = RandomNumberGenerator.GetBytes(32);

        // Zero markers: no vacuous pass.
        await using (var db = factory.CreateDbContext())
        {
            var empty = await ProtectedMarkers.VerifyAsync(db, MarkerKeys("k1", ("k1", key1)));
            Assert.False(empty.Passed); Assert.Contains("no marker revision was present and decrypted", empty.Failures);
        }

        var first = await ProtectedMarkers.WriteAsync(factory, MarkerKeys("k1", ("k1", key1)), TimeProvider.System);
        Assert.Equal(new ProtectedMarkerWritten(1, "k1"), first);
        // A rotation is re-proved by writing again with the new active key.
        Assert.Equal(new ProtectedMarkerWritten(2, "k2"), await ProtectedMarkers.WriteAsync(factory, MarkerKeys("k2", ("k1", key1), ("k2", key2)), TimeProvider.System));

        await using (var db = factory.CreateDbContext())
        {
            var stored = await db.ProtectedMarkers.AsNoTracking().OrderBy(x => x.Revision).ToArrayAsync();
            Assert.Equal([1, 2], stored.Select(x => x.Revision));
            Assert.All(stored, x => { Assert.Equal(ProtectedMarkers.OwnerScope, x.OwnerScope); Assert.Equal(ProtectedMarkers.ScopeId, x.ProgrammeId); Assert.Equal(0, x.Epoch); });

            var retained = await ProtectedMarkers.VerifyAsync(db, MarkerKeys("k2", ("k1", key1), ("k2", key2)));
            Assert.True(retained.Passed, string.Join("; ", retained.Failures));
            var marker = Assert.Single(retained.Kinds, k => k.Kind == "marker");
            Assert.Equal(2, marker.Revisions); Assert.Equal(["k1", "k2"], marker.KeyIds);

            var missing = await ProtectedMarkers.VerifyAsync(db, MarkerKeys("k2", ("k2", key2)));      // the old key wasn't kept
            Assert.False(missing.Passed); Assert.Contains("marker revision 1 did not verify", missing.Failures);
            var wrong = await ProtectedMarkers.VerifyAsync(db, MarkerKeys("k1", ("k1", RandomNumberGenerator.GetBytes(32)), ("k2", key2)));
            Assert.False(wrong.Passed);
            Assert.Equal(2, await db.ProtectedMarkers.CountAsync());                                    // verification wrote nothing
        }

        // A changed epoch (an erased and reopened Core) no longer matches the marker's AAD.
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE \"PrivacyControls\" SET \"Epoch\"=\"Epoch\"+1 WHERE \"Id\"=1");
            Assert.False((await ProtectedMarkers.VerifyAsync(db, MarkerKeys("k2", ("k1", key1), ("k2", key2)))).Passed);
        }
    }

    // PM-L1: verification also decrypts every seeded Forge check-in and capacity revision, and fails when their key is missing.
    [PostgresFact]
    public async Task ProtectedMarker_verification_covers_seeded_forge_check_ins_and_capacity()
    {
        await using var database = await TestDatabase.CreateAsync(prefix: "jarvis_restore_t");
        using var root = new PostgresApiFactory(database.ConnectionString, manualAgents: true);
        using var host = root.WithWebHostBuilder(ForgeExportFixture.Configure);
        await ForgeExportFixture.Seed(host.Services);
        var factory = new MarkerFactory(database.ConnectionString);
        var markerKey = RandomNumberGenerator.GetBytes(32);
        await ProtectedMarkers.WriteAsync(factory, MarkerKeys("m", ("m", markerKey)), TimeProvider.System);
        await using var db = factory.CreateDbContext();
        // Retained keys: the Forge keys and the marker key.
        var retained = new ProtectedRecordProtector(() => new() { ActiveKeyId = "m", Keys = new Dictionary<string, string> {
            ["old"] = ForgeExportFixture.OldKey, ["new"] = ForgeExportFixture.NewKey, ["m"] = Convert.ToBase64String(markerKey) } });
        var all = await ProtectedMarkers.VerifyAsync(db, retained);
        Assert.True(all.Passed, string.Join("; ", all.Failures));
        Assert.Equal(2, all.Kinds.Single(k => k.Kind == "check-in").Revisions);
        Assert.Equal(2, all.Kinds.Single(k => k.Kind == "capacity").Revisions);
        // Only the marker key retained: the marker still opens, but every Forge revision fails.
        var markerOnly = await ProtectedMarkers.VerifyAsync(db, MarkerKeys("m", ("m", markerKey)));
        Assert.False(markerOnly.Passed);
        Assert.Equal(["check-in revision did not verify", "capacity revision did not verify"], markerOnly.Failures);
    }

    [PostgresFact]
    public async Task ProtectedMarker_verification_refuses_a_database_that_is_not_a_restored_copy()
    {
        await using var database = await TestDatabase.CreateAsync();   // jarvis_test_*
        await using var db = new MarkerFactory(database.ConnectionString).CreateDbContext();
        var error = await Assert.ThrowsAsync<DomainException>(() => ProtectedMarkers.VerifyAsync(db, MarkerKeys("k1", ("k1", RandomNumberGenerator.GetBytes(32)))));
        Assert.Equal(400, error.StatusCode);
        Assert.True(ProtectedMarkers.IsRestoreDatabase("jarvis_restore_drill_20261207231500"));
        Assert.False(ProtectedMarkers.IsRestoreDatabase("jarvis")); Assert.False(ProtectedMarkers.IsRestoreDatabase("jarvis_restore_"));
        Assert.False(ProtectedMarkers.IsRestoreDatabase("jarvis_restore_Drill")); Assert.False(ProtectedMarkers.IsRestoreDatabase("jarvis_restore_" + new string('a', 41)));
    }

    [PostgresFact]
    public async Task ProtectedMarker_is_never_exported_is_erased_without_keys_and_blocks_a_silent_rollback()
    {
        await using var database = await TestDatabase.CreateAsync();
        var factory = new MarkerFactory(database.ConnectionString);
        var key = RandomNumberGenerator.GetBytes(32);
        await ProtectedMarkers.WriteAsync(factory, MarkerKeys("k1", ("k1", key)), TimeProvider.System);

        // Down() refuses while the marker exists.
        await using (var db = factory.CreateDbContext())
        {
            await Assert.ThrowsAnyAsync<Exception>(() => db.GetService<IMigrator>().MigrateAsync("20261206044951_InterviewQuestionLineage"));
            // Later migrations (ADR 0078 HostingState, empty here) roll back before the refusal; restore the current schema.
            await db.GetService<IMigrator>().MigrateAsync();
            Assert.Equal(1, await db.ProtectedMarkers.CountAsync());
        }

        using var host = new PostgresApiFactory(database.ConnectionString, manualAgents: true);   // no protection keys configured
        var privacy = host.Services.GetRequiredService<IPrivacyStore>();
        var export = await privacy.ExportAsync(DateTimeOffset.UtcNow);                              // a marker alone needs no key and is not exported
        Assert.Null(export.ForgeProtectedRecords);
        Assert.DoesNotContain(ProtectedMarkers.OwnerScope, System.Text.Json.JsonSerializer.Serialize(export));

        var status = await privacy.StatusAsync();
        await privacy.EraseAsync(new(Guid.NewGuid(), status.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
        await using (var db = factory.CreateDbContext()) Assert.Equal(0, await db.ProtectedMarkers.CountAsync());
        // An erased Core refuses a new marker until it is reopened.
        Assert.Equal(503, (await Assert.ThrowsAsync<DomainException>(() => ProtectedMarkers.WriteAsync(factory, MarkerKeys("k1", ("k1", key)), TimeProvider.System))).StatusCode);
    }
}
