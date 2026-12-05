using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0053 slice 2b: Lab plan revisions are append-only per owner (exactly the next revision, one per request), capped at 500 with the
// oldest dropped, part of the privacy export, gone after erasure, and written atomically with their transaction. Memory and PostgreSQL.
public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Lab_plan_revisions_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString);
        await LabPlanStorageTests.Exercise(host.Services);
    }
}

public sealed class LabPlanStorageTests
{
    private static LabPlanRevisionRecord Plan(int revision, Guid? request = null) => new(LabNotebookService.OwnerScope, revision, request ?? Guid.NewGuid(),
        new string('a', 64), DateTimeOffset.UtcNow, [LearningDomain.Databases, LearningDomain.SystemDesign], [LearningDomain.Databases], [], "[]");

    [Fact]
    public async Task Lab_plan_revisions_in_memory()
    {
        using var host = new JarvisApiFactory();
        await Exercise(host.Services);
    }

    internal static async Task Exercise(IServiceProvider services)
    {
        var tx = services.GetRequiredService<ICoreTransaction>(); var owner = LabNotebookService.OwnerScope;
        Task<T> Do<T>(Func<ICoreTransactionWrites, Task<T>> f) => tx.ExecuteAsync(f);
        async Task<int> Status(Func<ICoreTransactionWrites, Task> f) => (await Assert.ThrowsAsync<DomainException>(() => Do(async w => { await f(w); return 0; }))).StatusCode;

        Assert.Null(await Do(w => w.ReadLatestLabPlanRevisionAsync(owner)));
        var first = Plan(1);
        await Do(async w => { await w.AddLabPlanRevisionAsync(first); return 0; });
        var stored = (await Do(w => w.ReadLatestLabPlanRevisionAsync(owner)))!;
        Assert.Equal((1, first.RequestId), (stored.Revision, stored.RequestId));
        Assert.Equal(first.Order, stored.Order); Assert.Equal(first.Pins, stored.Pins); Assert.Empty(stored.Skips);
        Assert.Equal(1, (await Do(w => w.ReadLabPlanRevisionByRequestAsync(owner, first.RequestId)))!.Revision);

        Assert.Equal(409, await Status(w => w.AddLabPlanRevisionAsync(Plan(1))));                                   // stale base
        Assert.Equal(409, await Status(w => w.AddLabPlanRevisionAsync(Plan(3))));                                   // skipping a revision
        Assert.Equal(409, await Status(w => w.AddLabPlanRevisionAsync(Plan(2, first.RequestId))));                 // a reused request id
        // A transaction that fails after adding writes nothing.
        await Assert.ThrowsAsync<InvalidOperationException>(() => Do<int>(async w => { await w.AddLabPlanRevisionAsync(Plan(2)); throw new InvalidOperationException("abort"); }));
        Assert.Equal(1, (await Do(w => w.ReadLatestLabPlanRevisionAsync(owner)))!.Revision);

        // The cap: after 501 revisions the first is gone and 500 remain, newest first in the list.
        for (var r = 2; r <= LabPlanLimits.Revisions + 1; r++) { var next = r; await Do(async w => { await w.AddLabPlanRevisionAsync(Plan(next)); return 0; }); }
        var all = await Do(w => w.ListLabPlanRevisionsAsync(owner, LabPlanLimits.Revisions));
        Assert.Equal((LabPlanLimits.Revisions, LabPlanLimits.Revisions + 1, 2), (all.Count, all[0].Revision, all[^1].Revision));
        Assert.Null(await Do(w => w.ReadLabPlanRevisionByRequestAsync(owner, first.RequestId)));
        Assert.Equal(3, (await Do(w => w.ListLabPlanRevisionsAsync(owner, 3))).Count);

        // E204-1: inside one transaction the staged revision is read back (latest, by request, list), the next one builds on it, and
        // the pruning it causes is visible; a rolled-back transaction leaves the committed rows exactly as they were.
        const int Cap = LabPlanLimits.Revisions;
        var inside = await Do(async w =>
        {
            var staged = Plan(Cap + 2); await w.AddLabPlanRevisionAsync(staged);
            var latest = (await w.ReadLatestLabPlanRevisionAsync(owner))!.Revision;
            var byRequest = (await w.ReadLabPlanRevisionByRequestAsync(owner, staged.RequestId))!.Revision;
            await w.AddLabPlanRevisionAsync(Plan(Cap + 3));
            var list = await w.ListLabPlanRevisionsAsync(owner, Cap);
            return (latest, byRequest, list.Count, list[0].Revision, list[^1].Revision);
        });
        Assert.Equal((Cap + 2, Cap + 2, Cap, Cap + 3, 4), inside);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Do<int>(async w =>
        {
            await w.AddLabPlanRevisionAsync(Plan(Cap + 4)); await w.AddLabPlanRevisionAsync(Plan(Cap + 5));
            throw new InvalidOperationException("abort");
        }));
        var kept = await Do(w => w.ListLabPlanRevisionsAsync(owner, Cap));
        Assert.Equal((Cap, Cap + 3, 4), (kept.Count, kept[0].Revision, kept[^1].Revision));

        var privacy = services.GetRequiredService<IPrivacyStore>();
        Assert.Equal(LabPlanLimits.Revisions, (await privacy.ExportAsync(DateTimeOffset.UtcNow)).LabPlanRevisions!.Count);
        var status = await privacy.StatusAsync();
        await privacy.EraseAsync(new(Guid.NewGuid(), status.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
        Assert.Null((await privacy.ExportAsync(DateTimeOffset.UtcNow)).LabPlanRevisions);
    }
}
