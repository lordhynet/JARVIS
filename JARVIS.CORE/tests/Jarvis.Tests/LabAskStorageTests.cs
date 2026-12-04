using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0050 storage: ask requests (upserted in place, content-free), AI notes (their own rows, never the canvas: added at revision 1,
// changed by exactly one revision, deleted on reject or with their notebook) and note decisions (written once, content-free),
// with export and erasure. The same scenario runs on the in-memory store and on PostgreSQL.
public sealed class LabAskStorageTests
{
    private const string Owner = "owner";
    private static readonly DateTimeOffset At = new(2026, 12, 4, 0, 10, 0, TimeSpan.Zero);
    private static readonly Guid Notebook = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), Other = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid Incarnation = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

    internal static LabAskRequestRecord Ask(Guid id, LabAskState state = LabAskState.Preparing) =>
        new(Owner, id, Notebook, Incarnation, 7, new string('d', 64), state, 0, At, "lab-phone");

    internal static LabOverlayRecord Note(Guid id, Guid request, Guid? notebook = null, int minute = 0, string text = "Consider a queue between the API and the writer.") =>
        new(Owner, id, notebook ?? Notebook, Incarnation, request, 7, text, new(10, 20, 300, 120), LabOverlayStatus.Proposed, 1, false, At.AddMinutes(minute), At.AddMinutes(minute));

    internal sealed record Ids(Guid Ask, Guid Kept, Guid Rejected, Guid OnOther, Guid Decision);

    private static async Task Refused(ICoreTransaction store, Func<ICoreTransactionWrites, Task> act) =>
        await Assert.ThrowsAnyAsync<Exception>(() => store.ExecuteAsync(async w => { await act(w); return 0; }));

    internal static async Task<Ids> Scenario(ICoreTransaction store)
    {
        var ids = new Ids(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        // A request is recorded, dispatched and stored in place; counts see this transaction's writes.
        await store.ExecuteAsync(async w =>
        {
            await w.SaveLabAskRequestAsync(Ask(ids.Ask));
            Assert.Equal(1, await w.CountLabAskRequestsAsync(Owner));
            await w.SaveLabAskRequestAsync(Ask(ids.Ask, LabAskState.Dispatched) with { ReservationId = Guid.NewGuid(), ModelRoute = "fixture/model" });
            Assert.Equal(1, await w.CountLabAskRequestsAsync(Owner));
            return 0;
        });
        await store.ExecuteAsync(async w =>
        {
            await w.SaveLabAskRequestAsync(Ask(ids.Ask, LabAskState.Stored) with { ModelRoute = "fixture/model", Paid = true, CompletedAt = At.AddMinutes(1), OverlayId = ids.Kept });
            // Three notes: two on the notebook, one on another; listing sees staged rows, oldest first.
            await w.AddLabOverlayAsync(Note(ids.Kept, ids.Ask, minute: 1));
            await w.AddLabOverlayAsync(Note(ids.Rejected, Guid.NewGuid(), minute: 2));
            await w.AddLabOverlayAsync(Note(ids.OnOther, Guid.NewGuid(), Other, minute: 3));
            Assert.Equal([ids.Kept, ids.Rejected], (await w.ListLabOverlaysAsync(Owner, Notebook)).Select(x => x.Id));
            Assert.Empty(await w.ListLabOverlaysAsync("someone-else", Notebook));
            return 0;
        });
        // A note starts at revision 1 with text of at most 1,000 characters; an id and a request are used once.
        await Refused(store, w => w.AddLabOverlayAsync(Note(Guid.NewGuid(), Guid.NewGuid()) with { Revision = 2 }));
        await Refused(store, w => w.AddLabOverlayAsync(Note(Guid.NewGuid(), Guid.NewGuid(), text: new string('x', LabAskLimits.NoteMax + 1))));
        await Refused(store, w => w.AddLabOverlayAsync(Note(Guid.NewGuid(), Guid.NewGuid(), text: "")));
        await Refused(store, w => w.AddLabOverlayAsync(Note(ids.Kept, Guid.NewGuid())));
        await Refused(store, w => w.AddLabOverlayAsync(Note(Guid.NewGuid(), ids.Ask)));

        // Accepting changes the note by exactly one revision; a stale change is refused. Rejecting deletes the row, and its content-free
        // decision is kept.
        await store.ExecuteAsync(async w =>
        {
            var kept = (await w.ReadLabOverlayAsync(Owner, ids.Kept))!;
            Assert.Equal(Note(ids.Kept, ids.Ask, minute: 1), kept);
            await w.SaveLabOverlayAsync(kept with { Status = LabOverlayStatus.Accepted, Revision = 2, UpdatedAt = At.AddMinutes(5) });
            await w.DeleteLabOverlayAsync(Owner, ids.Rejected);
            Assert.Null(await w.ReadLabOverlayAsync(Owner, ids.Rejected));                           // gone within the transaction
            Assert.Equal([ids.Kept], (await w.ListLabOverlaysAsync(Owner, Notebook)).Select(x => x.Id));
            await w.AddLabOverlayDecisionAsync(new(Owner, ids.Decision, ids.Rejected, Notebook, LabOverlayDecision.Reject, 0, At.AddMinutes(5)));
            return 0;
        });
        await Refused(store, w => w.SaveLabOverlayAsync(Note(ids.Kept, ids.Ask) with { Revision = 2 }));          // it is at 2
        await Refused(store, w => w.DeleteLabOverlayAsync(Owner, ids.Rejected));                                 // already gone
        await Refused(store, w => w.AddLabOverlayDecisionAsync(new(Owner, ids.Decision, ids.Kept, Notebook, LabOverlayDecision.Accept, 2, At)));

        await store.ExecuteAsync(async w =>
        {
            var ask = (await w.ReadLabAskRequestAsync(Owner, ids.Ask))!;
            Assert.Equal((LabAskState.Stored, true, ids.Kept, "lab-phone", 7L), (ask.State, ask.Paid, ask.OverlayId!.Value, ask.Origin, ask.Revision));
            Assert.Null(await w.ReadLabAskRequestAsync("someone-else", ids.Ask));
            var kept = (await w.ReadLabOverlayAsync(Owner, ids.Kept))!;
            Assert.Equal((LabOverlayStatus.Accepted, 2, new LabOverlayAnchor(10, 20, 300, 120)), (kept.Status, kept.Revision, kept.Anchor!));
            Assert.Null(await w.ReadLabOverlayAsync(Owner, ids.Rejected));
            var decision = (await w.ReadLabOverlayDecisionAsync(Owner, ids.Decision))!;
            Assert.Equal((LabOverlayDecision.Reject, ids.Rejected, 0), (decision.Decision, decision.OverlayId, decision.ResultRevision));
            return 0;
        });
        // Deleting the notebook's notes removes every one of them and leaves the other notebook's.
        await store.ExecuteAsync(async w => { Assert.Equal(1, await w.DeleteLabOverlaysForNotebookAsync(Owner, Notebook)); return 0; });
        await store.ExecuteAsync(async w =>
        {
            Assert.Empty(await w.ListLabOverlaysAsync(Owner, Notebook));
            Assert.Equal([ids.OnOther], (await w.ListLabOverlaysAsync(Owner, Other)).Select(x => x.Id));
            Assert.Equal(0, await w.DeleteLabOverlaysForNotebookAsync(Owner, Notebook));
            return 0;
        });
        return ids;
    }

    internal static void AssertExport(CoreDataExport export, Ids ids)
    {
        Assert.Equal([ids.Ask], export.LabAskRequests!.Select(x => x.RequestId));
        Assert.Equal([ids.OnOther], export.LabNotebookOverlays!.Select(x => x.Id));
        Assert.Equal([ids.Decision], export.LabOverlayDecisions!.Select(x => x.OperationId));
    }

    internal static void AssertErased(CoreDataExport after)
    {
        Assert.Null(after.LabAskRequests); Assert.Null(after.LabNotebookOverlays); Assert.Null(after.LabOverlayDecisions);
    }

    [Fact]
    public async Task Requests_notes_and_decisions_are_stored_guarded_deleted_exported_and_erased()
    {
        using var host = new JarvisApiFactory();
        var ids = await Scenario(host.Services.GetRequiredService<ICoreTransaction>());
        AssertExport(await host.Services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow), ids);
        using var owner = host.CreateAuthorisedClient();
        await LabSourceStorageTests.Erase(owner);
        AssertErased(await host.Services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow));
    }

    [Fact]
    public void The_bounds_are_the_owners()
    {
        Assert.Equal((20, 200, 10_000, 1_000, 500), (LabAskLimits.ProposedPerNotebook, LabAskLimits.OverlaysPerNotebook, LabAskLimits.RequestsPerOwner,
            LabAskLimits.NoteMax, LabAskLimits.QuestionMax));
    }
}

public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Lab_ask_requests_notes_and_decisions_are_stored_relationally_survive_restart_and_are_erased()
    {
        await using var database = await TestDatabase.CreateAsync();
        LabAskStorageTests.Ids ids;
        using (var first = new PostgresApiFactory(database.ConnectionString))
            ids = await LabAskStorageTests.Scenario(first.Services.GetRequiredService<ICoreTransaction>());
        using var restarted = new PostgresApiFactory(database.ConnectionString);
        LabAskStorageTests.AssertExport(await restarted.Services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow), ids);
        using var owner = restarted.AuthorisedClient();
        await LabSourceStorageTests.Erase(owner);
        LabAskStorageTests.AssertErased(await restarted.Services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow));
    }
}
