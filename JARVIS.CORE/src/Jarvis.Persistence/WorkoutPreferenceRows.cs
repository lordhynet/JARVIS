using System.Text.Json;
using Jarvis.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

// ADR 0091 slice 2: the owner's training preferences, one row per owner. The revision is a column and a concurrency token; the
// preferences themselves are bounded JSON (checked by WorkoutPlanner.Normalise before every save).
public sealed class WorkoutPreferenceRow
{
    public string OwnerScope { get; set; } = "";
    public int Revision { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string Json { get; set; } = "{}";
    public StoredWorkoutPreferences Contract()
    {
        var stored = JsonSerializer.Deserialize<StoredWorkoutPreferences>(Json) ?? throw new InvalidDataException("Null persisted training preferences.");
        if (stored.OwnerScope != OwnerScope || stored.Revision != Revision || stored.UpdatedAt != UpdatedAt)
            throw new InvalidDataException("Training preferences differ from their row.");
        return stored;
    }
    public void Apply(StoredWorkoutPreferences stored)
    {
        OwnerScope = stored.OwnerScope; Revision = stored.Revision; UpdatedAt = stored.UpdatedAt; Json = JsonSerializer.Serialize(stored);
    }
    public static void Configure(ModelBuilder model) => model.Entity<WorkoutPreferenceRow>(b =>
    {
        b.ToTable("WorkoutPreferences"); b.HasKey(x => x.OwnerScope);
        b.Property(x => x.OwnerScope).HasMaxLength(80);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.Property(x => x.Json).HasColumnType("jsonb");
    });
}
