using System.Text.Json;
using Jarvis.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

// ADR 0053 §3-§4: one saved ordering of Lab topics. Keyed by owner and revision; the request id is unique per owner. Topic keys and
// counts only, never card text.
public sealed class LabPlanRevisionRow
{
    public string OwnerScope { get; set; } = "";
    public int Revision { get; set; }
    public Guid RequestId { get; set; }
    public string InputHash { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public string OrderJson { get; set; } = "[]";
    public string PinsJson { get; set; } = "[]";
    public string SkipsJson { get; set; } = "[]";
    public string EvidenceJson { get; set; } = "[]";
    private static LearningDomain[] Topics(string json) => JsonSerializer.Deserialize<LearningDomain[]>(json) ?? [];
    public LabPlanRevisionRecord Contract() => new(OwnerScope, Revision, RequestId, InputHash, At, Topics(OrderJson), Topics(PinsJson), Topics(SkipsJson), EvidenceJson);
    public static LabPlanRevisionRow From(LabPlanRevisionRecord r) => new()
    {
        OwnerScope = r.OwnerScope, Revision = r.Revision, RequestId = r.RequestId, InputHash = r.InputHash, At = r.At,
        OrderJson = JsonSerializer.Serialize(r.Order), PinsJson = JsonSerializer.Serialize(r.Pins), SkipsJson = JsonSerializer.Serialize(r.Skips),
        EvidenceJson = r.EvidenceJson
    };
    public static void Configure(ModelBuilder model) => model.Entity<LabPlanRevisionRow>(b =>
    {
        b.ToTable("LabPlanRevisions"); b.HasKey(x => new { x.OwnerScope, x.Revision });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.InputHash).HasMaxLength(64);
        b.HasIndex(x => new { x.OwnerScope, x.RequestId }).IsUnique();
    });
}
