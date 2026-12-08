using System.Reflection;
using System.Text.Json.Serialization;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Tests;

/// <summary>ADR 0075 slice 1: every mapped table and every persisted runtime property has exactly one retention class.</summary>
public sealed class RetentionCatalogTests
{
    // The compiled model includes internal sets and shared-type tables (the Forge protected tables and ProtectedMarkers).
    private static string[] MappedTables()
    {
        using var db = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql("Host=unused").Options);
        return db.Model.GetEntityTypes().Select(e => e.GetTableName()).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    // Every serialised property, not only collections: scalar and composite holders are stores too.
    private static string[] PersistedRuntimeProperties() => typeof(RuntimeState)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.GetIndexParameters().Length == 0 && p.GetMethod is not null && p.GetCustomAttribute<JsonIgnoreAttribute>() is null)
        .Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void Every_mapped_table_has_exactly_one_retention_class()
    {
        var tables = MappedTables();
        Assert.Contains("ProtectedMarkers", tables); Assert.Contains("ForgeCheckIns", tables); Assert.Contains("GeneratedPracticeQuestions", tables);
        Assert.Empty(tables.Except(RetentionCatalog.Tables.Keys));                   // unclassified
        Assert.Empty(RetentionCatalog.Tables.Keys.Except(tables));                   // stale entries
    }

    [Fact]
    public void Every_persisted_runtime_property_has_exactly_one_retention_class()
    {
        var properties = PersistedRuntimeProperties();
        Assert.Contains("AudioLease", properties); Assert.Contains("BudgetEpoch", properties);   // scalars count
        Assert.DoesNotContain("AreColdPropertiesLoaded", properties);
        Assert.Empty(properties.Except(RetentionCatalog.Runtime.Keys));
        Assert.Empty(RetentionCatalog.Runtime.Keys.Except(properties));
    }

    [Fact]
    public void Rules_are_complete_and_pending_work_points_at_an_adr_slice()
    {
        foreach (var (name, rule) in RetentionCatalog.Tables.Concat(RetentionCatalog.Runtime))
        {
            Assert.False(string.IsNullOrWhiteSpace(rule.Rule), name);
            Assert.True(rule.PendingSlice is null || rule.PendingSlice.StartsWith("2:", StringComparison.Ordinal) || rule.PendingSlice.StartsWith("3:", StringComparison.Ordinal), name);
        }
        // Replay records are never aged by row deletion (ADR75-M1); erasure is the only removal.
        Assert.All(RetentionCatalog.Tables.Where(x => x.Key is "LabMutationReceipts" or "LabOverlayDecisions"), x => Assert.Equal(RetentionClass.ReplayRecord, x.Value.Class));
        Assert.Equal(RetentionClass.Marker, RetentionCatalog.Tables["ProtectedMarkers"].Class);
    }
}
