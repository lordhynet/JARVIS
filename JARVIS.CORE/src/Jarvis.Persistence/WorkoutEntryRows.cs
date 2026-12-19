using System.Text.Json;
using Jarvis.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

// ADR 0091 §3: what the owner said about training, in its own table. The identity, date and removal are columns, so the limit and the
// 14-day removal are plain queries; the entry itself is bounded JSON.
public sealed class WorkoutEntryRow
{
    public string OwnerScope { get; set; } = "";
    public Guid Id { get; set; }
    public Guid RequestId { get; set; }
    public DateOnly Date { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public string Json { get; set; } = "{}";
    public WorkoutEntry Contract()
    {
        var entry = JsonSerializer.Deserialize<WorkoutEntry>(Json) ?? throw new InvalidDataException("Null persisted training entry.");
        if (entry.OwnerScope != OwnerScope || entry.Id != Id || entry.RequestId != RequestId || entry.Date != Date || entry.DeletedAt is null != DeletedAt is null)
            throw new InvalidDataException("A training entry differs from its row.");
        return entry;
    }
    public void Apply(WorkoutEntry entry)
    {
        OwnerScope = entry.OwnerScope; Id = entry.Id; RequestId = entry.RequestId; Date = entry.Date; DeletedAt = entry.DeletedAt;
        Json = JsonSerializer.Serialize(entry);
    }
    public static void Configure(ModelBuilder model) => model.Entity<WorkoutEntryRow>(b =>
    {
        b.ToTable("WorkoutEntries"); b.HasKey(x => new { x.OwnerScope, x.Id });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Json).HasColumnType("jsonb");
        b.HasIndex(x => new { x.OwnerScope, x.RequestId }).IsUnique();
        b.HasIndex(x => new { x.OwnerScope, x.Date });
    });
}
