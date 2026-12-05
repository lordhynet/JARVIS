using Jarvis.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

// ADR 0053 §3: a diagnostic receipt. The topic and the chosen card ids (comma-separated), never card text.
public sealed class LabDiagnosticRow
{
    public string OwnerScope { get; set; } = "";
    public Guid RequestId { get; set; }
    public int Topic { get; set; }
    public string CardIds { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public LabDiagnosticRecord Contract() => new(OwnerScope, RequestId, (LearningDomain)Topic,
        CardIds.Length == 0 ? [] : CardIds.Split(',').Select(Guid.Parse).ToArray(), At);
    public static LabDiagnosticRow From(LabDiagnosticRecord r) => new()
        { OwnerScope = r.OwnerScope, RequestId = r.RequestId, Topic = (int)r.Topic, CardIds = string.Join(',', r.CardIds.Select(x => x.ToString("D"))), At = r.At };
    public static void Configure(ModelBuilder model) => model.Entity<LabDiagnosticRow>(b =>
    {
        b.ToTable("LabDiagnostics"); b.HasKey(x => new { x.OwnerScope, x.RequestId });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.CardIds).HasMaxLength(LabDiagnosticLimits.Cards * 37);
        b.HasIndex(x => new { x.OwnerScope, x.At });
    });
}
