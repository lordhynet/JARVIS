using System.Text.Json;
using Jarvis.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

// ADR 0091 §1: work shifts in their own table. The identity, revision, times and deletion are columns, so overlaps, the limit and the
// 14-day removal are plain queries; the shift itself is bounded JSON.
public sealed class WorkShiftRow
{
    public string OwnerScope { get; set; } = "";
    public Guid Id { get; set; }
    public Guid RequestId { get; set; }
    public int Revision { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public string Json { get; set; } = "{}";
    public WorkShift Contract()
    {
        var shift = JsonSerializer.Deserialize<WorkShift>(Json) ?? throw new InvalidDataException("Null persisted shift.");
        if (shift.OwnerScope != OwnerScope || shift.Id != Id || shift.RequestId != RequestId || shift.Revision != Revision ||
            shift.StartsAt != StartsAt || shift.EndsAt != EndsAt || shift.DeletedAt is null != DeletedAt is null) throw new InvalidDataException("A shift differs from its row.");
        return shift;
    }
    public void Apply(WorkShift shift)
    {
        OwnerScope = shift.OwnerScope; Id = shift.Id; RequestId = shift.RequestId; Revision = shift.Revision; StartsAt = shift.StartsAt; EndsAt = shift.EndsAt;
        DeletedAt = shift.DeletedAt; Json = JsonSerializer.Serialize(shift);
    }
    public static void Configure(ModelBuilder model) => model.Entity<WorkShiftRow>(b =>
    {
        b.ToTable("WorkShifts"); b.HasKey(x => new { x.OwnerScope, x.Id });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Json).HasColumnType("jsonb");
        b.HasIndex(x => new { x.OwnerScope, x.RequestId }).IsUnique();
        b.HasIndex(x => new { x.OwnerScope, x.EndsAt });
    });
}
