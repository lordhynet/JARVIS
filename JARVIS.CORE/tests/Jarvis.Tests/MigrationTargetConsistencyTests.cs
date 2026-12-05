using Jarvis.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Jarvis.Tests;

// E212-1: the newest migration's stored target model must describe the same schema as the model snapshot. A migration generated on a
// branch before another table merged can lack that table in its target even though the merged snapshot has it; HasPendingModelChanges
// compares only the snapshot with the code model, so it can't see this. No database is needed: both models come from the assembly.
public sealed class MigrationTargetConsistencyTests
{
    [Fact]
    public void The_latest_migration_target_matches_the_snapshot()
    {
        using var db = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql("Host=unused").Options);
        var assembly = db.GetService<IMigrationsAssembly>();
        var initializer = db.GetService<IModelRuntimeInitializer>();
        var differ = db.GetService<IMigrationsModelDiffer>();
        var latest = assembly.Migrations.OrderBy(m => m.Key, StringComparer.Ordinal).Last();
        var target = assembly.CreateMigration(latest.Value, db.Database.ProviderName!).TargetModel!;
        IRelationalModel Relational(IModel model) =>
            initializer.Initialize(model is IMutableModel mutable ? mutable.FinalizeModel() : model, designTime: true).GetRelationalModel();
        var differences = differ.GetDifferences(Relational(target), Relational(assembly.ModelSnapshot!.Model));
        Assert.True(differences.Count == 0, $"{latest.Key} target differs from the snapshot: " + string.Join("; ", differences.Select(d => d.GetType().Name)));
    }
}
