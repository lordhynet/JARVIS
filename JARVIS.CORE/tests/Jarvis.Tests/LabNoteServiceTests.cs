using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0050 §3: AI notes are accepted, rejected or undone by the owner under the notebook's fences. Only a proposed note goes stale,
// and only when the drawing moves on; decisions change only the note's own revision; a reject is final and deletes the note's text;
// deleting the notebook deletes its notes; every decision is recorded once and replays.
public sealed class LabNoteServiceTests
{
    private static readonly LabActor Owner = new(true, null, null);

    private sealed record World(JarvisApiFactory Host, LabNotebookService Notebooks, LabNoteService Notes, ICoreTransaction Store, Guid Notebook, Guid Incarnation) : IDisposable
    {
        public void Dispose() => Host.Dispose();
        public Task<LabNotebook> Read() => Store.ExecuteAsync(async w => (await w.ReadLabNotebookAsync(LabNotebookService.OwnerScope, Notebook))!);
        public Task Add(Guid id, long revision, LabOverlayStatus status = LabOverlayStatus.Proposed) => Store.ExecuteAsync(async w =>
        {
            await w.AddLabOverlayAsync(new(LabNotebookService.OwnerScope, id, Notebook, Incarnation, Guid.NewGuid(), revision, $"Note {id:N}", null, status, 1, false,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            return 0;
        });
        public Task<LabNoteDecisionResult> Decide(Guid note, LabOverlayDecision decision, int revision, Guid? operation = null) =>
            Notes.DecideAsync(Owner, Notebook, note, operation ?? Guid.NewGuid(), decision, revision);
    }

    private static async Task<World> Build()
    {
        var host = new JarvisApiFactory();
        var notebooks = host.Services.GetRequiredService<LabNotebookService>();
        var id = Guid.NewGuid();
        var created = await notebooks.CreateAsync(Owner, new(Guid.NewGuid(), id, "Write path", "{}"));
        return new(host, notebooks, host.Services.GetRequiredService<LabNoteService>(), host.Services.GetRequiredService<ICoreTransaction>(), id, created.Incarnation);
    }

    private static async Task<(int, string)> Refusal(Func<Task> act) { var e = await Assert.ThrowsAsync<DomainException>(act); return (e.StatusCode, e.Message); }

    [Fact]
    public async Task Accepting_changes_only_the_notes_revision_and_a_decision_replays()
    {
        using var w = await Build(); Guid a = Guid.NewGuid(), b = Guid.NewGuid(), op = Guid.NewGuid();
        await w.Add(a, 1); await w.Add(b, 1);
        var accepted = await w.Decide(a, LabOverlayDecision.Accept, 1, op);
        Assert.Equal((LabOverlayStatus.Accepted, 2, false), (accepted.Note!.Status, accepted.Note.Revision, accepted.Replayed));
        Assert.Equal(1, (await w.Read()).Revision);                                               // the notebook didn't move
        var notes = await w.Notes.ListAsync(Owner, w.Notebook);
        Assert.Equal(LabOverlayStatus.Proposed, notes.Single(x => x.Id == b).Status);           // the sibling isn't stale
        // A retry returns the recorded outcome; the same operation ID for another decision is refused.
        Assert.True((await w.Decide(a, LabOverlayDecision.Accept, 1, op)).Replayed);
        Assert.Equal(409, (await Refusal(() => w.Decide(a, LabOverlayDecision.Reject, 2, op))).Item1);
        Assert.Equal((409, "That note changed. Reload it."), await Refusal(() => w.Decide(a, LabOverlayDecision.Reject, 1)));
        Assert.Equal((409, "That note is already accepted."), await Refusal(() => w.Decide(a, LabOverlayDecision.Accept, 2)));
    }

    [Fact]
    public async Task Drawing_more_stales_proposed_notes_only_and_a_stale_note_cant_be_accepted_or_undone()
    {
        using var w = await Build(); Guid proposed = Guid.NewGuid(), accepted = Guid.NewGuid();
        await w.Add(proposed, 1); await w.Add(accepted, 1);
        await w.Decide(accepted, LabOverlayDecision.Accept, 1);
        await w.Notebooks.SaveCanvasAsync(Owner, w.Notebook, new(Guid.NewGuid(), w.Incarnation, 1, "{\"v\":1,\"strokes\":[],\"removed\":[]}"));
        // The save itself marked it, before anything listed notes.
        var stored = await w.Store.ExecuteAsync(async x => (await x.ReadLabOverlayAsync(LabNotebookService.OwnerScope, proposed))!);
        Assert.Equal((LabOverlayStatus.Stale, 2), (stored.Status, stored.Revision));
        var notes = (await w.Notes.ListAsync(Owner, w.Notebook)).ToDictionary(x => x.Id);
        Assert.Equal((LabOverlayStatus.Stale, 2), (notes[proposed].Status, notes[proposed].Revision));   // marked by the save, once
        Assert.Equal(LabOverlayStatus.Accepted, notes[accepted].Status);                                 // an accepted note stays
        Assert.Equal((409, "Your drawing changed since this note was written, so it can't be accepted."),
            await Refusal(() => w.Decide(proposed, LabOverlayDecision.Accept, 2)));
        Assert.Equal(409, (await Refusal(() => w.Decide(accepted, LabOverlayDecision.Undo, 2))).Item1); // the drawing moved on
        // A stale note can still be rejected, which deletes it.
        Assert.Null((await w.Decide(proposed, LabOverlayDecision.Reject, 2)).Note);
        Assert.DoesNotContain(await w.Notes.ListAsync(Owner, w.Notebook), x => x.Id == proposed);
    }

    // The decision itself re-checks the revision, not only the stale mark: a note still marked proposed against an older revision
    // (nothing has listed or saved since) can't be accepted.
    [Fact]
    public async Task A_proposed_note_against_an_older_revision_cant_be_accepted_even_before_it_is_marked_stale()
    {
        using var w = await Build(); var note = Guid.NewGuid();
        await w.Add(note, 0);                                                                      // the notebook is at revision 1
        Assert.Equal((409, "Your drawing changed since this note was written, so it can't be accepted."),
            await Refusal(() => w.Decide(note, LabOverlayDecision.Accept, 1)));
    }

    [Fact]
    public async Task Undo_works_once_and_reject_is_final_and_deletes_the_text()
    {
        using var w = await Build(); var note = Guid.NewGuid(); var reject = Guid.NewGuid();
        await w.Add(note, 1);
        await w.Decide(note, LabOverlayDecision.Accept, 1);
        var undone = await w.Decide(note, LabOverlayDecision.Undo, 2);
        Assert.Equal((LabOverlayStatus.Proposed, 3, true), (undone.Note!.Status, undone.Note.Revision, undone.Note.UndoUsed));
        await w.Decide(note, LabOverlayDecision.Accept, 3);
        Assert.Equal((409, "That note was already undone once."), await Refusal(() => w.Decide(note, LabOverlayDecision.Undo, 4)));
        var rejected = await w.Decide(note, LabOverlayDecision.Reject, 4, reject);
        Assert.Null(rejected.Note);
        // The row and its text are gone; the content-free decision stays and replays.
        var export = await w.Host.Services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow);
        Assert.Null(export.LabNotebookOverlays);
        Assert.Contains(export.LabOverlayDecisions!, d => d.OperationId == reject && d.Decision == LabOverlayDecision.Reject && d.ResultRevision == 0);
        var replay = await w.Decide(note, LabOverlayDecision.Reject, 4, reject);
        Assert.Equal((true, (LabNoteView?)null), (replay.Replayed, replay.Note));
        Assert.Equal(404, (await Refusal(() => w.Decide(note, LabOverlayDecision.Undo, 4))).Item1);   // nothing left to undo
    }

    [Fact]
    public async Task Deleting_the_notebook_deletes_its_notes_and_a_device_without_Lab_access_is_refused()
    {
        using var w = await Build(); var note = Guid.NewGuid();
        await w.Add(note, 1);
        await w.Notebooks.DeleteAsync(Owner, w.Notebook, new(Guid.NewGuid(), w.Incarnation, 1));
        Assert.Null((await w.Host.Services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow)).LabNotebookOverlays);
        Assert.Equal(404, (await Refusal(() => w.Notes.ListAsync(Owner, w.Notebook))).Item1);
        Assert.Equal((410, "This notebook was deleted."), await Refusal(() => w.Decide(note, LabOverlayDecision.Accept, 1)));   // LNOTE2
        Assert.Equal(403, (await Refusal(() => w.Notes.ListAsync(new(false, "lab-phone", "hash", LabProtocol.Unlocked), w.Notebook))).Item1);
        Assert.Equal(400, (await Refusal(() => w.Notes.DecideAsync(Owner, w.Notebook, note, Guid.Empty, LabOverlayDecision.Accept, 1))).Item1);
    }

    // LNOTE1: an accept or undo replays only while its notebook and note still exist; a reject always replays.
    [Fact]
    public async Task A_replayed_accept_is_refused_once_the_note_or_notebook_is_gone_but_a_replayed_reject_still_answers()
    {
        using var w = await Build(); Guid kept = Guid.NewGuid(), other = Guid.NewGuid(), accept = Guid.NewGuid(), reject = Guid.NewGuid(), acceptOther = Guid.NewGuid();
        await w.Add(kept, 1); await w.Add(other, 1);
        await w.Decide(kept, LabOverlayDecision.Accept, 1, accept);
        await w.Decide(kept, LabOverlayDecision.Reject, 2, reject);
        Assert.Equal((410, "That note was rejected and removed."), await Refusal(() => w.Decide(kept, LabOverlayDecision.Accept, 1, accept)));
        Assert.True((await w.Decide(kept, LabOverlayDecision.Reject, 2, reject)).Replayed);
        await w.Decide(other, LabOverlayDecision.Accept, 1, acceptOther);
        await w.Notebooks.DeleteAsync(Owner, w.Notebook, new(Guid.NewGuid(), w.Incarnation, 1));
        Assert.Equal((410, "This notebook was deleted."), await Refusal(() => w.Decide(other, LabOverlayDecision.Accept, 1, acceptOther)));
        Assert.True((await w.Decide(kept, LabOverlayDecision.Reject, 2, reject)).Replayed);
    }

    // LNOTE2: a note from another incarnation of the notebook is refused as gone, and isn't marked stale by this one.
    [Fact]
    public async Task A_note_from_another_incarnation_is_refused_and_left_alone()
    {
        using var w = await Build(); var old = Guid.NewGuid();
        await w.Store.ExecuteAsync(async x =>
        {
            await x.AddLabOverlayAsync(new(LabNotebookService.OwnerScope, old, w.Notebook, Guid.NewGuid(), Guid.NewGuid(), 0, "Old note", null,
                LabOverlayStatus.Proposed, 1, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            return 0;
        });
        Assert.Equal((410, "This notebook was deleted."), await Refusal(() => w.Decide(old, LabOverlayDecision.Accept, 1)));
        await w.Notebooks.SaveCanvasAsync(Owner, w.Notebook, new(Guid.NewGuid(), w.Incarnation, 1, "{}"));
        var stored = await w.Store.ExecuteAsync(async x => (await x.ReadLabOverlayAsync(LabNotebookService.OwnerScope, old))!);
        Assert.Equal((LabOverlayStatus.Proposed, 1), (stored.Status, stored.Revision));                // LNOTE-L1: not this incarnation's
    }

    [Fact]
    public async Task The_routes_list_notes_and_take_a_decision_with_the_epoch()
    {
        using var w = await Build(); var note = Guid.NewGuid();
        await w.Add(note, 1);
        using var owner = w.Host.CreateClient();
        owner.DefaultRequestHeaders.Add("X-Jarvis-Key", JarvisApiFactory.TestKey);
        var list = await owner.GetFromJsonAsync<LabNoteView[]>($"{LabEndpoints.Prefix}/notebooks/{w.Notebook}/notes", LifeScenarioTests.Json);
        Assert.Equal([note], list!.Select(x => x.Id));
        var route = $"{LabEndpoints.Prefix}/notebooks/{w.Notebook}/notes/{note}/decision";
        var body = new { operationId = Guid.NewGuid(), decision = "Accept", expectedRevision = 1 };
        Assert.Equal((HttpStatusCode)428, (await owner.PostAsJsonAsync(route, body)).StatusCode);
        var status = await w.Host.Services.GetRequiredService<IPrivacyReader>().StatusAsync();
        owner.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", status.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var response = await owner.PostAsJsonAsync(route, body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(LabOverlayStatus.Accepted, (await response.Content.ReadFromJsonAsync<LabNoteDecisionResult>(LifeScenarioTests.Json))!.Note!.Status);
    }
}
