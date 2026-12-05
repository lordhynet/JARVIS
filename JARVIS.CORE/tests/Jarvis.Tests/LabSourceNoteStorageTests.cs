using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0054 slice 1a: source note storage. Save, read by id and by request, list and count the live notes per source, soft delete,
// atomic with the transaction, in the export and gone after erasure. Memory and PostgreSQL.
public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Lab_source_notes_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString);
        await LabSourceNoteStorageTests.Exercise(host.Services);
    }
}

public sealed class LabSourceNoteStorageTests
{
    private const string Owner = LabNotebookService.OwnerScope;
    private static LabSourceNoteRecord Document(string source, string text = "My own note") => new(Owner, Guid.NewGuid(), Guid.NewGuid(), source, text,
        VersionSequence: 1, Start: 10, Length: 40, ContentHash: new string('c', 64), VideoUrl: null, TimestampSeconds: null, NotebookId: null,
        QuestionForLater: false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1);
    private static LabSourceNoteRecord Video(string source) => new(Owner, Guid.NewGuid(), Guid.NewGuid(), source, "Watch the retry part",
        null, null, null, null, "https://sre.google/talks/retries", 754, null, true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1);

    private sealed class StagedResult((int, (int, int)) afterAdd, (int, (int, int)) afterMove, (int, (int, int)) afterDelete, string moved) : Exception
    {
        public (int, (int, int)) AfterAdd => afterAdd; public (int, (int, int)) AfterMove => afterMove;
        public (int, (int, int)) AfterDelete => afterDelete; public string Moved => moved;
    }

    [Fact]
    public async Task Lab_source_notes_in_memory()
    {
        using var host = new JarvisApiFactory();
        await Exercise(host.Services);
    }

    internal static async Task Exercise(IServiceProvider services)
    {
        var tx = services.GetRequiredService<ICoreTransaction>();
        Task<T> Do<T>(Func<ICoreTransactionWrites, Task<T>> f) => tx.ExecuteAsync(f);
        Task Save(LabSourceNoteRecord n) => Do(async w => { await w.SaveLabSourceNoteAsync(n); return 0; });

        var a = Document("google-sre-book"); var b = Video("google-sre-book"); var c = Document("postgres-docs");
        await Save(a); await Save(b); await Save(c);
        var read = (await Do(w => w.ReadLabSourceNoteAsync(Owner, a.Id)))!;
        Assert.Equal((a.Text, a.Start, a.Length, a.ContentHash, a.VersionSequence), (read.Text, read.Start, read.Length, read.ContentHash, read.VersionSequence));
        var video = (await Do(w => w.ReadLabSourceNoteByRequestAsync(Owner, b.RequestId)))!;
        Assert.Equal((b.VideoUrl, b.TimestampSeconds, true, null as int?), (video.VideoUrl, video.TimestampSeconds, video.QuestionForLater, video.Start));
        Assert.Equal(2, (await Do(w => w.ListLabSourceNotesAsync(Owner, "google-sre-book"))).Count);
        Assert.Equal((3, 2), await Do(w => w.CountLabSourceNotesAsync(Owner, "google-sre-book")));

        // An edit replaces by id; a soft delete leaves the row but drops it from lists and counts.
        await Save(a with { Text = "Edited", Revision = 2, UpdatedAt = DateTimeOffset.UtcNow });
        Assert.Equal(("Edited", 2), ((await Do(w => w.ReadLabSourceNoteAsync(Owner, a.Id)))!.Text, (await Do(w => w.ReadLabSourceNoteAsync(Owner, a.Id)))!.Revision));
        await Save(b with { DeletedAt = DateTimeOffset.UtcNow, Revision = 2 });
        Assert.Single(await Do(w => w.ListLabSourceNotesAsync(Owner, "google-sre-book")));
        Assert.Equal((2, 1), await Do(w => w.CountLabSourceNotesAsync(Owner, "google-sre-book")));
        Assert.NotNull((await Do(w => w.ReadLabSourceNoteAsync(Owner, b.Id)))!.DeletedAt);

        // A transaction that fails after saving writes nothing.
        var lost = Document("google-sre-book");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Do<int>(async w => { await w.SaveLabSourceNoteAsync(lost); throw new InvalidOperationException("abort"); }));
        Assert.Null(await Do(w => w.ReadLabSourceNoteAsync(Owner, lost.Id)));

        // E207-2: inside one transaction, add, edit, source move and soft delete agree across read, list and count.
        var staged = await Assert.ThrowsAsync<StagedResult>(() => Do<int>(async w =>
        {
            var fresh = Document("google-sre-book"); await w.SaveLabSourceNoteAsync(fresh);
            var afterAdd = ((await w.ListLabSourceNotesAsync(Owner, "google-sre-book")).Count, await w.CountLabSourceNotesAsync(Owner, "google-sre-book"));
            await w.SaveLabSourceNoteAsync(c with { SourceKey = "google-sre-book", Revision = 2 });                           // move c here
            var afterMove = ((await w.ListLabSourceNotesAsync(Owner, "postgres-docs")).Count, await w.CountLabSourceNotesAsync(Owner, "google-sre-book"));
            await w.SaveLabSourceNoteAsync(fresh with { DeletedAt = DateTimeOffset.UtcNow, Revision = 2 });
            var afterDelete = ((await w.ListLabSourceNotesAsync(Owner, "google-sre-book")).Count, await w.CountLabSourceNotesAsync(Owner, "google-sre-book"));
            var edited = (await w.ReadLabSourceNoteAsync(Owner, c.Id))!.SourceKey;
            throw new StagedResult(afterAdd, afterMove, afterDelete, edited);
        }));
        Assert.Equal((2, (3, 2)), staged.AfterAdd);                    // a and the fresh note listed; owner 3 live, source 2
        Assert.Equal((0, (3, 3)), staged.AfterMove);
        Assert.Equal((2, (2, 2)), staged.AfterDelete);
        Assert.Equal("google-sre-book", staged.Moved);
        Assert.Equal("postgres-docs", (await Do(w => w.ReadLabSourceNoteAsync(Owner, c.Id)))!.SourceKey);   // thrown: rolled back
        Assert.Equal((2, 1), await Do(w => w.CountLabSourceNotesAsync(Owner, "google-sre-book")));

        // E207-1: one request id per owner, in one transaction and across commits; an edit keeps it; the failure writes nothing.
        var twin = Document("google-sre-book") with { RequestId = a.RequestId };
        Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => Save(twin))).StatusCode);
        var pairRequest = Guid.NewGuid(); var first = Document("postgres-docs") with { RequestId = pairRequest };
        Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => Do<int>(async w =>
        {
            await w.SaveLabSourceNoteAsync(first); await w.SaveLabSourceNoteAsync(Document("postgres-docs") with { RequestId = pairRequest }); return 0;
        }))).StatusCode);
        Assert.Null(await Do(w => w.ReadLabSourceNoteByRequestAsync(Owner, pairRequest)));                                  // atomic
        await Save(a with { Text = "Edited again", Revision = 3 });                                                         // same id keeps it
        Assert.Equal(a.Id, (await Do(w => w.ReadLabSourceNoteByRequestAsync(Owner, a.RequestId)))!.Id);
        await Save(Document("google-sre-book") with { OwnerScope = "someone-else", RequestId = a.RequestId });              // another owner may reuse it

        var privacy = services.GetRequiredService<IPrivacyStore>();
        var exported = (await privacy.ExportAsync(DateTimeOffset.UtcNow)).LabSourceNotes!;
        Assert.Equal(4, exported.Count);                                                          // three of ours and the other owner's
        Assert.DoesNotContain(exported, n => n.Text.Contains("source text", StringComparison.OrdinalIgnoreCase));
        var status = await privacy.StatusAsync();
        await privacy.EraseAsync(new(Guid.NewGuid(), status.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
        Assert.Null((await privacy.ExportAsync(DateTimeOffset.UtcNow)).LabSourceNotes);
    }
}
