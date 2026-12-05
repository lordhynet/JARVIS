using System.Text;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Lab;

/// <summary>Whether a URL sits under a source's registered root: the same rule the fetcher applies (ADR 0047).</summary>
public interface ILabSourceRootRule { bool Within(Uri root, Uri uri); }

public sealed record CreateLabSourceNoteRequest(Guid RequestId, string Text, int? VersionSequence = null, int? Start = null, int? Length = null,
    string? VideoUrl = null, int? TimestampSeconds = null, Guid? NotebookId = null, bool QuestionForLater = false);
public sealed record EditLabSourceNoteRequest(int ExpectedRevision, string Text, bool QuestionForLater);

/// <summary>
/// One note as read (ADR 0054 §2). The owner's text is always present. <see cref="Excerpt"/> and <see cref="Link"/> are computed on
/// each read from the source's current permission and stored text, never stored; each one withheld carries a fixed reason in
/// <see cref="Withheld"/>. A link is the plain page URL (or a video URL with a numeric t=), never a text fragment.
/// </summary>
public sealed record LabSourceNoteView(Guid Id, string SourceKey, string Text, int? VersionSequence, int? Start, int? Length, string? VideoUrl,
    int? TimestampSeconds, Guid? NotebookId, bool QuestionForLater, int Revision, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    string? Excerpt, bool Truncated, string? Licence, bool? PrivateUseOnly, string? Link, IReadOnlyList<LabNoteWithheld> Withheld, string? VideoNotice);
public sealed record LabNoteWithheld(string Reason, string Message);
public sealed record LabSourceNotesPage(string Key, IReadOnlyList<LabSourceNoteView> Notes, string? Next);

/// <summary>
/// ADR 0054: owner notes anchored to sources. The owner key may list, create, edit and delete; a phone with the Lab grant (checked
/// inside the transaction, as every Lab device read) may list and create. Nothing here fetches anything or calls a model.
/// </summary>
public sealed class LabSourceNoteService(ICoreTransaction transaction, IPrivacyReader privacy, TimeProvider clock, ILabSourceRootRule roots,
    LabNotebookService? lab = null)
{
    public const string OwnerScope = LabNotebookService.OwnerScope;
    public const int PageSize = 50, ExcerptMax = 500, PageExcerptBudget = 25_000;
    public const string VideoNotice = "Transcript unavailable: JARVIS hasn't seen this video.";
    public static readonly LabNoteWithheld ExcerptNotPermitted = new("excerpt-not-permitted", "This source doesn't currently allow excerpts.");
    public static readonly LabNoteWithheld SourceTextGone = new("source-text-gone", "The source text for this place is no longer stored.");
    public static readonly LabNoteWithheld SourceChanged = new("source-changed", "The stored text no longer matches this note's place.");
    public static readonly LabNoteWithheld LinkNotPermitted = new("link-not-permitted", "This source is excluded, so no link is shown.");
    public static readonly LabNoteWithheld ExcerptDeferred = new("excerpt-deferred", "This page reached its excerpt limit. Open the note on its own page to see it.");

    public Task<LabSourceNotesPage> ListAsync(LabActor actor, string key, string? after, int? limit, CancellationToken ct = default) =>
        RunAsync(actor, phoneAllowed: true, ct, async writes =>
        {
            var entry = await Source(writes, key);
            var take = Math.Clamp(limit ?? PageSize, 1, PageSize);
            var cursor = after is null ? null : Cursor.Parse(after);
            var ordered = (await writes.ListLabSourceNotesAsync(OwnerScope, key)).OrderBy(Cursor.Of).ToArray();
            var page = ordered.Where(n => cursor is null || Cursor.Of(n).CompareTo(cursor) > 0).Take(take).ToArray();
            var budget = PageExcerptBudget; var versions = new Dictionary<int, LabSourceVersionRecord?>();
            var views = new List<LabSourceNoteView>();
            foreach (var note in page)
            {
                var (view, used) = await Project(writes, entry, note, budget, versions);
                budget -= used; views.Add(view);
            }
            var more = page.Length > 0 && ordered.Any(n => Cursor.Of(n).CompareTo(Cursor.Of(page[^1])) > 0);
            return new LabSourceNotesPage(key, views, more ? Cursor.Of(page[^1]).Encode() : null);
        });

    public Task<LabSourceNoteView> CreateAsync(LabActor actor, string key, CreateLabSourceNoteRequest request, CancellationToken ct = default) =>
        RunAsync(actor, phoneAllowed: true, ct, async writes =>
        {
            var entry = await Source(writes, key);
            var text = RequireText(request.Text);
            var document = request.VersionSequence is not null || request.Start is not null || request.Length is not null;
            var video = request.VideoUrl is not null || request.TimestampSeconds is not null;
            Guard.Require(document != video, 400, "Anchor the note to a place in a stored page, or to a video and a time, not both.");
            string? hash = null; string? url = null;
            if (document)
            {
                Guard.Require(request is { VersionSequence: not null, Start: >= 0, Length: >= 1 }, 400, "A page note needs a version, a start and a length.");
                Guard.Require(request.Length <= LabSourceNoteLimits.RangeMax, 400, $"A note can cover at most {LabSourceNoteLimits.RangeMax:N0} characters.");
                var version = await writes.ReadLabSourceVersionTextAsync(OwnerScope, key, request.VersionSequence!.Value);
                Guard.Require(version is { Status: LabSourceVersionStatus.Stored, Text: not null }, 400, "That stored page has no text to anchor to.");
                Guard.Require((long)request.Start!.Value + request.Length!.Value <= version!.Text!.Length, 400, "That place isn't inside the stored text.");
                hash = version.ContentHash;
            }
            else
            {
                Guard.Require(request is { VideoUrl: not null, TimestampSeconds: not null }, 400, "A video note needs a URL and a time.");
                Guard.Require(request.TimestampSeconds is >= 0 and <= LabSourceNoteLimits.TimestampMax, 400, "The time must be between 0 and 24 hours.");
                Guard.Require(request.VideoUrl!.Length <= 2_000 && Uri.TryCreate(request.VideoUrl, UriKind.Absolute, out var parsed) && parsed.Fragment.Length == 0 &&
                    roots.Within(entry.Root, parsed), 400, "The video must be under this source's address, with no fragment.");
                url = request.VideoUrl;
            }
            if (request.NotebookId is { } notebook)
                Guard.Require(await writes.ReadLabNotebookAsync(OwnerScope, notebook) is not null, 400, "There's no notebook with that id.");
            if (await writes.ReadLabSourceNoteByRequestAsync(OwnerScope, request.RequestId) is { } existing)
            {
                // A replay must match the anchor, which never changes, and (until the note is edited) its text and flag.
                Guard.Require(existing.SourceKey == key && existing.VersionSequence == request.VersionSequence && existing.Start == request.Start &&
                    existing.Length == request.Length && existing.VideoUrl == url && existing.TimestampSeconds == request.TimestampSeconds &&
                    existing.NotebookId == request.NotebookId && (existing.Revision > 1 || existing.Text == text && existing.QuestionForLater == request.QuestionForLater),
                    409, "That request id was used for a different note.");
                Guard.Require(existing.DeletedAt is null, 404, "That note was deleted.");
                return (await Project(writes, entry, existing, PageExcerptBudget, [])).View;
            }
            var (owner, source) = await writes.CountLabSourceNotesAsync(OwnerScope, key);
            Guard.Require(owner < LabSourceNoteLimits.PerOwner, 409, $"You have {LabSourceNoteLimits.PerOwner:N0} notes. Delete some before adding more.");
            Guard.Require(source < LabSourceNoteLimits.PerSource, 409, $"This source has {LabSourceNoteLimits.PerSource} notes. Delete some before adding more.");
            var now = clock.GetUtcNow();
            var note = new LabSourceNoteRecord(OwnerScope, Guid.NewGuid(), request.RequestId, key, text, request.VersionSequence, request.Start, request.Length,
                hash, url, request.TimestampSeconds, request.NotebookId, request.QuestionForLater, now, now, 1);
            await writes.SaveLabSourceNoteAsync(note);
            return (await Project(writes, entry, note, PageExcerptBudget, [])).View;
        });

    public Task<LabSourceNoteView> EditAsync(LabActor actor, Guid id, EditLabSourceNoteRequest request, CancellationToken ct = default) =>
        RunAsync(actor, phoneAllowed: false, ct, async writes =>
        {
            var note = await writes.ReadLabSourceNoteAsync(OwnerScope, id);
            Guard.Require(note is { DeletedAt: null }, 404, "There's no note with that id.");
            Guard.Require(note!.Revision == request.ExpectedRevision, 409, "That note changed since you opened it.");
            var edited = note with { Text = RequireText(request.Text), QuestionForLater = request.QuestionForLater, Revision = note.Revision + 1, UpdatedAt = clock.GetUtcNow() };
            await writes.SaveLabSourceNoteAsync(edited);
            return (await Project(writes, await Source(writes, note.SourceKey), edited, PageExcerptBudget, [])).View;
        });

    /// <summary>Soft delete, idempotent: deleting a deleted note changes nothing.</summary>
    public Task<bool> DeleteAsync(LabActor actor, Guid id, CancellationToken ct = default) =>
        RunAsync(actor, phoneAllowed: false, ct, async writes =>
        {
            var note = await writes.ReadLabSourceNoteAsync(OwnerScope, id);
            Guard.Require(note is not null, 404, "There's no note with that id.");
            if (note!.DeletedAt is null)
                await writes.SaveLabSourceNoteAsync(note with { DeletedAt = clock.GetUtcNow(), Revision = note.Revision + 1, UpdatedAt = clock.GetUtcNow() });
            return true;
        });

    // §2: the owner's text always; an excerpt only under the current Excerpt permission with the stored text present and its hash
    // unchanged; a link only under Link. Permission is checked first, so an excluded source shows the permission reasons.
    private static async Task<(LabSourceNoteView View, int Used)> Project(ICoreTransactionWrites writes, SourceEntry entry, LabSourceNoteRecord note, int budget,
        Dictionary<int, LabSourceVersionRecord?> versions)
    {
        var withheld = new List<LabNoteWithheld>();
        string? excerpt = null, link = null, licence = null; bool truncated = false; bool? privateUse = null; var used = 0;
        var linkAllowed = SourceRegistryPolicy.Allows(entry, SourceOperation.Link);
        if (note.VideoUrl is { } video)
        {
            if (linkAllowed) link = video + (video.Contains('?') ? "&" : "?") + "t=" + note.TimestampSeconds!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            else withheld.Add(LinkNotPermitted);
        }
        else
        {
            var sequence = note.VersionSequence!.Value;
            if (!versions.TryGetValue(sequence, out var version)) versions[sequence] = version = await writes.ReadLabSourceVersionTextAsync(OwnerScope, note.SourceKey, sequence);
            if (linkAllowed && version is not null) link = new Uri(version.Url).GetLeftPart(UriPartial.Query);
            else if (!linkAllowed) withheld.Add(LinkNotPermitted);
            if (!SourceRegistryPolicy.Allows(entry, SourceOperation.Excerpt)) withheld.Add(ExcerptNotPermitted);
            else if (version is not { Status: LabSourceVersionStatus.Stored, Text: not null }) withheld.Add(SourceTextGone);
            else if (version.ContentHash != note.ContentHash || (long)note.Start!.Value + note.Length!.Value > version.Text.Length) withheld.Add(SourceChanged);
            else
            {
                var length = Math.Min(note.Length!.Value, ExcerptMax);
                if (length > budget) withheld.Add(ExcerptDeferred);
                else
                {
                    excerpt = version.Text.Substring(note.Start!.Value, length); truncated = note.Length > ExcerptMax; used = length;
                    licence = version.Licence; privateUse = version.PrivateUseOnly;
                }
            }
        }
        // E208-1: the video anchor is a source URL too, so it is returned only under the current Link permission (storage keeps it, so
        // re-approval shows it again). The owner's text, the time and the transcript notice always remain.
        return (new LabSourceNoteView(note.Id, note.SourceKey, note.Text, note.VersionSequence, note.Start, note.Length, linkAllowed ? note.VideoUrl : null, note.TimestampSeconds,
            note.NotebookId, note.QuestionForLater, note.Revision, note.CreatedAt, note.UpdatedAt, excerpt, truncated, licence, privateUse, link, withheld,
            note.VideoUrl is null ? null : VideoNotice), used);
    }

    private async Task<T> RunAsync<T>(LabActor actor, bool phoneAllowed, CancellationToken ct, Func<ICoreTransactionWrites, Task<T>> work)
    {
        Guard.Require(actor.Owner || phoneAllowed && lab is not null && actor is { DeviceId.Length: > 0 }, 403,
            actor.Owner || phoneAllowed ? "Lab access is not granted to this device." : "Only the owner can change or delete notes.");
        var status = await privacy.StatusAsync(ct);
        if (status.Erased)
        {
            Guard.Require(PrivacyContext.Epoch is null || PrivacyContext.Epoch == status.Epoch, 409, "This request predates data erasure. Reconnect before continuing.");
            throw new DomainException(404, "There's no source with that key.");
        }
        return await transaction.ExecuteAsync(async writes =>
        {
            if (!actor.Owner) await lab!.RequireAuthorityAsync(writes, actor);
            return await work(writes);
        }, ct);
    }

    private static async Task<SourceEntry> Source(ICoreTransactionWrites writes, string key)
    {
        var record = (await writes.ListLabSourcesAsync(OwnerScope)).SingleOrDefault(x => x.Key == key);
        Guard.Require(record is not null, 404, "There's no source with that key.");
        return LabSourceService.EntryOf(record!, await writes.ReadCurrentLabSourceTermsAsync(OwnerScope, key));
    }

    private static string RequireText(string? text)
    {
        Guard.Require(!string.IsNullOrWhiteSpace(text), 400, "Write the note first.");
        Guard.Require(text!.Length <= LabSourceNoteLimits.TextMax, 400, $"A note can be at most {LabSourceNoteLimits.TextMax:N0} characters.");
        return text;
    }

    // Stable order (§2a): document place (version, then start), then video time, then id. Opaque to clients.
    private sealed record Cursor(int Sequence, int Start, int Time, Guid Id) : IComparable<Cursor>
    {
        public static Cursor Of(LabSourceNoteRecord n) => new(n.VersionSequence ?? int.MaxValue, n.Start ?? 0, n.TimestampSeconds ?? 0, n.Id);
        public int CompareTo(Cursor? other) => other is null ? 1 : (Sequence, Start, Time, Id).CompareTo((other.Sequence, other.Start, other.Time, other.Id));
        public string Encode() => Convert.ToBase64String(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{Sequence}:{Start}:{Time}:{Id:N}")))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        public static Cursor Parse(string value)
        {
            try
            {
                var padded = value.Replace('-', '+').Replace('_', '/'); padded += new string('=', (4 - padded.Length % 4) % 4);
                var parts = Encoding.UTF8.GetString(Convert.FromBase64String(padded)).Split(':');
                return new(int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture), int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture),
                    int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture), Guid.ParseExact(parts[3], "N"));
            }
            catch (Exception e) when (e is FormatException or IndexOutOfRangeException or OverflowException)
            { throw new DomainException(400, "That page cursor isn't valid."); }
        }
    }
}
