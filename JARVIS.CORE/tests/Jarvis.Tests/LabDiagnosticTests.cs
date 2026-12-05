using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0053 §3 diagnostic: up to 8 Lab cards of a topic, never-reviewed first then least recently reviewed; idempotent per request id;
// nothing is rescheduled; the receipt is in the export, goes with erasure, and is bounded. Memory and PostgreSQL.
public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Lab_diagnostics_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString);
        await LabDiagnosticTests.Exercise(host.Services);
    }
}

public sealed class LabDiagnosticTests
{
    private static readonly LabProvenance Lab = new(Guid.NewGuid(), "Google SRE book", "Google", "CC BY-NC-ND 4.0", true);

    [Fact]
    public async Task Lab_diagnostics_in_memory()
    {
        using var host = new JarvisApiFactory();
        await Exercise(host.Services);
    }

    internal static async Task Exercise(IServiceProvider services)
    {
        var store = services.GetRequiredService<IRuntimeStore>(); var plans = services.GetRequiredService<LabPlanService>();
        var due = DateTimeOffset.UtcNow.AddDays(3); var created = DateTimeOffset.UtcNow.AddDays(-30);
        var ids = Enumerable.Range(0, 11).Select(i => Guid.Parse($"00000000-0000-0000-0000-{i + 1:D12}")).ToArray();
        await store.UpdateAsync(s =>
        {
            foreach (var id in ids) s.Learning[id] = new LearningItem(id, LearningDomain.Databases, "Q", "A", 1, 5, due, created, LabProvenance: Lab);
            var plain = Guid.NewGuid(); var other = Guid.NewGuid();
            s.Learning[plain] = new LearningItem(plain, LearningDomain.Databases, "Not Lab", "A", 1, 5, due, created);
            s.Learning[other] = new LearningItem(other, LearningDomain.SystemDesign, "Other topic", "A", 1, 5, due, created, LabProvenance: Lab);
            return true;
        });
        // Cards 0–4 reviewed in that order (so card 0 is the least recently reviewed); 5–10 never reviewed.
        var learning = services.GetRequiredService<LearningService>();
        for (var i = 0; i < 5; i++)
            await learning.ReviewAsync(ids[i], new(Guid.NewGuid(), ReviewRating.Good, 3), default);
        var dueBefore = await store.ReadAsync(s => ids.ToDictionary(id => id, id => s.Learning[id].DueAt));

        var request = new LabDiagnosticRequest(Guid.NewGuid(), LearningDomain.Databases);
        var view = await plans.DiagnosticAsync(request);
        // Never-reviewed (5–10, by id) first, then the least recently reviewed (0, then 1); 8 at most.
        Assert.Equal([ids[5], ids[6], ids[7], ids[8], ids[9], ids[10], ids[0], ids[1]], view.Cards.Select(c => c.Id).ToArray());
        Assert.All(view.Cards, c => Assert.NotNull(c.LabProvenance));
        Assert.Equal(dueBefore, await store.ReadAsync(s => ids.ToDictionary(id => id, id => s.Learning[id].DueAt)));   // nothing moved

        // A replay returns the same cards even after more reviews; the same id for another topic is a 409.
        await learning.ReviewAsync(ids[5], new(Guid.NewGuid(), ReviewRating.Good, 3), default);
        Assert.Equal(view.Cards.Select(c => c.Id), (await plans.DiagnosticAsync(request)).Cards.Select(c => c.Id));
        Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => plans.DiagnosticAsync(request with { Topic = LearningDomain.SystemDesign }))).StatusCode);
        Assert.Equal(400, (await Assert.ThrowsAsync<DomainException>(() => plans.DiagnosticAsync(new(Guid.Empty, LearningDomain.Databases)))).StatusCode);
        Assert.Empty((await plans.DiagnosticAsync(new(Guid.NewGuid(), LearningDomain.French))).Cards);

        var privacy = services.GetRequiredService<IPrivacyStore>();
        var exported = (await privacy.ExportAsync(DateTimeOffset.UtcNow)).LabDiagnostics!;
        Assert.Equal(2, exported.Count);
        Assert.Equal(view.Cards.Select(c => c.Id), exported.Single(x => x.RequestId == request.RequestId).CardIds);
        var status = await privacy.StatusAsync();
        await privacy.EraseAsync(new(Guid.NewGuid(), status.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
        Assert.Null((await privacy.ExportAsync(DateTimeOffset.UtcNow)).LabDiagnostics);
    }

    // Receipts are bounded: adding past the limit drops the oldest, inside one transaction too.
    [Fact]
    public async Task Diagnostic_receipts_are_bounded()
    {
        using var host = new JarvisApiFactory();
        var tx = host.Services.GetRequiredService<ICoreTransaction>(); var owner = LabPlanService.OwnerScope; var start = DateTimeOffset.UtcNow;
        var first = Guid.NewGuid();
        await tx.ExecuteAsync(async w =>
        {
            await w.AddLabDiagnosticAsync(new(owner, first, LearningDomain.Databases, [], start));
            for (var i = 1; i < LabDiagnosticLimits.Kept + 1; i++) await w.AddLabDiagnosticAsync(new(owner, Guid.NewGuid(), LearningDomain.Databases, [], start.AddSeconds(i)));
            Assert.Null(await w.ReadLabDiagnosticAsync(owner, first));                                      // pruned, inside the transaction
            return 0;
        });
        Assert.Equal(LabDiagnosticLimits.Kept, (await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow)).LabDiagnostics!.Count);
    }

    [Fact]
    public async Task The_diagnostic_route_is_owner_only_and_needs_the_data_epoch()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        var route = LabEndpoints.Prefix + "/recall/diagnostic";
        using (var r = await owner.PostAsJsonAsync(route, new LabDiagnosticRequest(Guid.NewGuid(), LearningDomain.Databases)))
            Assert.Equal((HttpStatusCode)428, r.StatusCode);
        owner.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch",
            (await host.Services.GetRequiredService<IPrivacyReader>().StatusAsync()).Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using (var r = await owner.PostAsJsonAsync(route, new LabDiagnosticRequest(Guid.NewGuid(), LearningDomain.Databases))) r.EnsureSuccessStatusCode();
        using var anonymous = host.CreateClient();
        using (var r = await anonymous.PostAsJsonAsync(route, new LabDiagnosticRequest(Guid.NewGuid(), LearningDomain.Databases)))
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }
}
