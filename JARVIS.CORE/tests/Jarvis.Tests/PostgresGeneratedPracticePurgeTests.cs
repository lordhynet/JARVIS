using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;
using Jarvis.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// PostgreSQL evidence for the generated-practice purge triggers that run inside existing transactions: retention and
// CV-import deletion. Mirrors the in-memory tests; synthetic content, no provider.
public sealed partial class PostgresSessionTests
{
    private static async Task<Guid> GenerateForPurge(IRuntimeStore store, Guid session)
    {
        var op = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        var id = await store.UpdateWithGeneratedQuestionsAsync(new(session, [op], []), (_, unit) => unit.Add(GeneratedQuestionStorePortTests.Write(session, op)));
        await store.UpdateAsync(s => { s.Learning[id] = new(id, LearningDomain.SystemDesign, "Generated", "AI", 1, 5, now, now, GeneratedQuestionId: id); return true; });
        return id;
    }

    private static async Task<(string? Json, DateTimeOffset? PurgedAt)> GeneratedRow(IServiceProvider services, Guid id)
    {
        await using var db = await services.GetRequiredService<IDbContextFactory<SessionDbContext>>().CreateDbContextAsync();
        var row = await db.GeneratedPracticeQuestions.AsNoTracking().SingleAsync(r => r.Id == id);
        return (row.Json, row.PurgedAt);
    }

    [PostgresFact]
    public async Task Generated_practice_retention_tombstones_rows_of_retired_conversations()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString);
        var services = host.Services; var store = services.GetRequiredService<IRuntimeStore>(); var now = DateTimeOffset.UtcNow;
        var old = Guid.NewGuid(); var active = Guid.NewGuid(); var sessions = services.GetRequiredService<ISessionStore>();
        await sessions.AddAsync(new(old, ActivityType.General, "Old practice", SessionStatus.Ended, null, null, now.AddDays(-30), now.AddDays(-30), []));
        await sessions.AddAsync(new(active, ActivityType.General, "Current practice", SessionStatus.Active, null, null, now, now, []));
        var retired = await GenerateForPurge(store, old); var kept = await GenerateForPurge(store, active);

        var privacy = services.GetRequiredService<IPrivacyStore>(); var policy = new RetentionPolicy(Enabled: true, SessionDays: 7);
        var preview = await privacy.PreviewAsync(policy, now);
        await privacy.RetainAsync(new(Guid.NewGuid(), now, preview.PolicyFingerprint, PrivacyData.RetentionPhrase), policy, now);

        var (retiredJson, retiredAt) = await GeneratedRow(services, retired);
        Assert.Null(retiredJson); Assert.NotNull(retiredAt);
        var (keptJson, keptAt) = await GeneratedRow(services, kept);
        Assert.NotNull(keptJson); Assert.Null(keptAt);
        Assert.False(await store.ReadAsync(s => s.Learning.ContainsKey(retired)));
        Assert.True(await store.ReadAsync(s => s.Learning.ContainsKey(kept)));
    }

    [PostgresFact]
    public async Task Generated_practice_import_deletion_tombstones_rows_in_the_composite_transaction()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString);
        var services = host.Services; var store = services.GetRequiredService<IRuntimeStore>(); var imports = services.GetRequiredService<ImportService>();
        var request = new ImportDocumentRequest(Guid.NewGuid(), "cv", "CV", "I built a retry-safe payment workflow.", true);
        var document = await imports.ImportAsync(request); var story = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        await store.UpdateAsync(s => { s.Stories[story] = new(story, new("Payments", "Bank", "Transfers"), 1, now, now); return true; });
        await imports.AttachClaimAsync(document.Id, new(Guid.NewGuid(), story, 1, 1, 0, request.Text.Length));
        var exposed = Guid.NewGuid();
        await store.UpdateAsync(s => { PracticeLineage.Record(s, exposed, [new(PracticeLineage.Story, story, "2")], now); return true; });
        var question = await GenerateForPurge(store, exposed);

        var revision = await store.ReadAsync(s => s.ImportedDocuments[document.Id].Revision);
        Assert.True(await imports.DeleteAsync(document.Id, revision));

        var (json, purgedAt) = await GeneratedRow(services, question);
        Assert.Null(json); Assert.NotNull(purgedAt);
        Assert.False(await store.ReadAsync(s => s.Learning.ContainsKey(question)));
        Assert.True((await store.ReadAsync(s => s.PracticeContextManifests[exposed])).Unverifiable);
    }
}
