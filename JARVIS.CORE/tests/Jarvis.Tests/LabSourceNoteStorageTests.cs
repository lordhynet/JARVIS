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

        var privacy = services.GetRequiredService<IPrivacyStore>();
        var exported = (await privacy.ExportAsync(DateTimeOffset.UtcNow)).LabSourceNotes!;
        Assert.Equal(3, exported.Count);
        Assert.DoesNotContain(exported, n => n.Text.Contains("source text", StringComparison.OrdinalIgnoreCase));
        var status = await privacy.StatusAsync();
        await privacy.EraseAsync(new(Guid.NewGuid(), status.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
        Assert.Null((await privacy.ExportAsync(DateTimeOffset.UtcNow)).LabSourceNotes);
    }
}
