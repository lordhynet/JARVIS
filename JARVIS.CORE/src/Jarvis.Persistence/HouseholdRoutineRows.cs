using System.Text.Json;
using Jarvis.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

// ADR 0086 §7: household routines in their own table, so no older build can drop them. The identity, revision and deletion are columns;
// the routine itself, with its ticks, is bounded JSON.
public sealed class HouseholdRoutineRow
{
    public string OwnerScope { get; set; } = "";
    public Guid Id { get; set; }
    public Guid RequestId { get; set; }
    public int Revision { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public string Json { get; set; } = "{}";
    public HouseholdRoutine Contract()
    {
        var routine = JsonSerializer.Deserialize<HouseholdRoutine>(Json) ?? throw new InvalidDataException("Null persisted household routine.");
        if (routine.OwnerScope != OwnerScope || routine.Id != Id || routine.RequestId != RequestId || routine.Revision != Revision ||
            routine.DeletedAt is null != DeletedAt is null) throw new InvalidDataException("A household routine differs from its row.");
        return routine;
    }
    public void Apply(HouseholdRoutine routine)
    {
        OwnerScope = routine.OwnerScope; Id = routine.Id; RequestId = routine.RequestId; Revision = routine.Revision; DeletedAt = routine.DeletedAt;
        Json = JsonSerializer.Serialize(routine);
    }
    public static void Configure(ModelBuilder model) => model.Entity<HouseholdRoutineRow>(b =>
    {
        b.ToTable("HouseholdRoutines"); b.HasKey(x => new { x.OwnerScope, x.Id });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Json).HasColumnType("jsonb");
        b.HasIndex(x => new { x.OwnerScope, x.RequestId }).IsUnique();
    });
}
