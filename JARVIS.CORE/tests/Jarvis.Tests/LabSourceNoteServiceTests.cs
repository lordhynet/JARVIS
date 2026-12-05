using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0054 slice 1b: notes on sources. The owner's text always; excerpts and links only under the source's current permission, with
// fixed reasons; no source text ever in a URL; bounded excerpts and pages; anchors validated; owner edits and deletes; a granted
// phone reads and creates. No fetch and no provider call: versions are seeded directly.
public sealed class LabSourceNoteServiceTests
{
    private const string Book = "google-sre-book", Sentinel = "SENTINEL-QUOTE-7Q4";
    private static readonly LabActor Owner = new(true, null, null);
    private static readonly string Page = "Intro. " + Sentinel + " is the quote. " + new string('x', 40_000);

    private sealed record Lab(JarvisApiFactory Host)
    {
        public LabSourceService Sources => Host.Services.GetRequiredService<LabSourceService>();
        public LabSourceNoteService Notes => Host.Services.GetRequiredService<LabSourceNoteService>();
        public async Task Act(LabSourceAction action, SourceOperation? requested = null)
        {
            var source = (await Sources.ListAsync(Owner)).Single(x => x.Key == Book);
            await Sources.ApplyAsync(Owner, Book, new(action, source.Revision, Requested: requested));
        }
        public Task<LabSourceNoteView> Note(int start = 7, int length = 18, Guid? request = null) =>
            Notes.CreateAsync(Owner, Book, new(request ?? Guid.NewGuid(), "My own words", VersionSequence: 1, Start: start, Length: length));
        public Task<LabSourceNotesPage> List(string? after = null, int? limit = null) => Notes.ListAsync(Owner, Book, after, limit);
    }

    private static async Task<Lab> Build(JarvisApiFactory host)
    {
        var lab = new Lab(host);
        await lab.Act(LabSourceAction.SetRequested, SourceOperation.Link | SourceOperation.Excerpt | SourceOperation.StoreFull);
        await lab.Act(LabSourceAction.Approve);
        await host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(async w =>
        {
            var terms = (await w.ReadCurrentLabSourceTermsAsync(LabSourceService.OwnerScope, Book))!;
            await w.AddLabSourceVersionAsync(new(LabSourceService.OwnerScope, Book, 1, "https://sre.google/sre-book/service-level-objectives/", "u1", new string('c', 64),
                "Service Level Objectives", LabStoredMode.Full, Page, Encoding.UTF8.GetByteCount(Page), DateTimeOffset.UtcNow, terms.Sequence, terms.Licence,
                terms.PrivateUseOnly, LabSourceVersionStatus.Stored));
            return 0;
        });
        return lab;
    }

    private static async Task<int> Status(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;
    private static string[] Reasons(LabSourceNoteView v) => v.Withheld.Select(w => w.Reason).ToArray();

    [Fact]
    public async Task The_current_permission_decides_excerpts_and_links_and_no_quote_reaches_a_url()
    {
        using var host = new JarvisApiFactory(); var lab = await Build(host);
        var created = await lab.Note();
        Assert.Equal((Sentinel, "My own words"), (created.Excerpt, created.Text));
        Assert.Equal("https://sre.google/sre-book/service-level-objectives/", created.Link);                // the plain page, no fragment
        Assert.Equal(("CC BY-NC-ND 4.0", true), (created.Licence, created.PrivateUseOnly));

        await lab.Act(LabSourceAction.Pause);                                                               // paused: link only
        var paused = (await lab.List()).Notes.Single();
        Assert.Equal((null as string, "My own words"), (paused.Excerpt, paused.Text)); Assert.Equal(["excerpt-not-permitted"], Reasons(paused));
        Assert.NotNull(paused.Link);
        Assert.DoesNotContain(Sentinel, JsonSerializer.Serialize(await lab.List()));
        Assert.DoesNotContain(Sentinel, JsonSerializer.Serialize(await lab.Note(request: Guid.NewGuid())));   // a create response too

        await lab.Act(LabSourceAction.Approve);
        await lab.Act(LabSourceAction.SetRequested, SourceOperation.Link | SourceOperation.StoreFull);       // StoreFull is never Excerpt
        Assert.All((await lab.List()).Notes, n => Assert.Equal(["excerpt-not-permitted"], Reasons(n)));
        await lab.Act(LabSourceAction.SetRequested, SourceOperation.Link | SourceOperation.Excerpt | SourceOperation.StoreFull);   // widening: proposed again
        Assert.All((await lab.List()).Notes, n => Assert.Equal(["excerpt-not-permitted"], Reasons(n)));
        await lab.Act(LabSourceAction.Approve);                                                             // re-approval brings excerpts back
        Assert.All((await lab.List()).Notes, n => Assert.Equal(Sentinel, n.Excerpt));             // computed again, not stored

        await lab.Act(LabSourceAction.Exclude);                                                             // excluded: permission first
        var excluded = (await lab.List()).Notes.First();
        Assert.Equal(("My own words", null as string), (excluded.Text, excluded.Link)); Assert.Equal(["link-not-permitted", "excerpt-not-permitted"], Reasons(excluded));
        Assert.DoesNotContain(Sentinel, JsonSerializer.Serialize(await lab.List()));

        await lab.Act(LabSourceAction.RestoreToProposed);
        await lab.Act(LabSourceAction.Approve);                                                             // permitted again, but the text was purged
        Assert.Equal(["source-text-gone"], Reasons((await lab.List()).Notes.First()));
        var stored = await host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ListLabSourceNotesAsync(LabSourceService.OwnerScope, Book));
        Assert.DoesNotContain(Sentinel, JsonSerializer.Serialize(stored));                                  // the note row never held source text
    }

    [Fact]
    public async Task A_changed_hash_is_reported_and_anchors_are_validated()
    {
        using var host = new JarvisApiFactory(); var lab = await Build(host);
        var note = await lab.Note();
        await host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(async w =>
        {
            var row = (await w.ReadLabSourceNoteAsync(LabSourceService.OwnerScope, note.Id))!;
            await w.SaveLabSourceNoteAsync(row with { ContentHash = new string('d', 64) }); return 0;
        });
        Assert.Equal(["source-changed"], Reasons((await lab.List()).Notes.Single()));

        Assert.Equal(400, await Status(() => lab.Note(length: LabSourceNoteLimits.RangeMax + 1)));
        Assert.Equal(400, await Status(() => lab.Note(start: Page.Length - 5, length: 10)));
        Assert.Equal(400, await Status(() => lab.Notes.CreateAsync(Owner, Book, new(Guid.NewGuid(), "x", VersionSequence: 9, Start: 0, Length: 5))));
        Assert.Equal(400, await Status(() => lab.Notes.CreateAsync(Owner, Book, new(Guid.NewGuid(), "x", VersionSequence: 1, Start: 0, Length: 5,
            VideoUrl: "https://sre.google/sre-book/v", TimestampSeconds: 3))));                              // both anchors
        Assert.Equal(400, await Status(() => lab.Notes.CreateAsync(Owner, Book, new(Guid.NewGuid(), new string('a', LabSourceNoteLimits.TextMax + 1), VersionSequence: 1, Start: 0, Length: 5))));
        Assert.Equal(404, await Status(() => lab.Notes.CreateAsync(Owner, "no-such-source", new(Guid.NewGuid(), "x", VersionSequence: 1, Start: 0, Length: 5))));
    }

    [Fact]
    public async Task Video_notes_stay_under_the_root_carry_the_fallback_line_and_link_with_a_time()
    {
        using var host = new JarvisApiFactory(); var lab = await Build(host);
        Task<LabSourceNoteView> Video(string url, int at) => lab.Notes.CreateAsync(Owner, Book, new(Guid.NewGuid(), "Retries at this point", VideoUrl: url, TimestampSeconds: at, QuestionForLater: true));
        var note = await Video("https://sre.google/sre-book/talks/retries", 754);
        Assert.Equal((LabSourceNoteService.VideoNotice, "https://sre.google/sre-book/talks/retries?t=754", true), (note.VideoNotice, note.Link, note.QuestionForLater));
        Assert.DoesNotContain("\"Transcript\"", JsonSerializer.Serialize(note));
        Assert.Equal(400, await Status(() => Video("https://example.com/sre-book/talks/retries", 1)));          // another host
        Assert.Equal(400, await Status(() => Video("https://sre.google/workbook/talk", 1)));                   // outside the root path
        Assert.Equal(400, await Status(() => Video("https://sre.google/sre-book/talk#:~:text=quote", 1)));     // no fragment
        Assert.Equal(400, await Status(() => Video("https://sre.google/sre-book/talk", LabSourceNoteLimits.TimestampMax + 1)));
        await lab.Act(LabSourceAction.Exclude);
        var excluded = (await lab.List()).Notes.Single();
        Assert.Equal((null as string, LabSourceNoteService.VideoNotice), (excluded.Link, excluded.VideoNotice)); Assert.Equal(["link-not-permitted"], Reasons(excluded));
        // E208-1: no field of any response carries the excluded source's URL: the list, a create and its replay, and an owner edit.
        const string Host = "sre.google";
        Assert.Null(excluded.VideoUrl); Assert.Equal((754, "Retries at this point"), (excluded.TimestampSeconds!.Value, excluded.Text));
        Assert.DoesNotContain(Host, JsonSerializer.Serialize(await lab.List()));
        var replayed = new CreateLabSourceNoteRequest(Guid.NewGuid(), "While excluded", VideoUrl: "https://sre.google/sre-book/talks/slo", TimestampSeconds: 5);
        Assert.DoesNotContain(Host, JsonSerializer.Serialize(await lab.Notes.CreateAsync(Owner, Book, replayed)));
        Assert.DoesNotContain(Host, JsonSerializer.Serialize(await lab.Notes.CreateAsync(Owner, Book, replayed)));
        Assert.DoesNotContain(Host, JsonSerializer.Serialize(await lab.Notes.EditAsync(Owner, note.Id, new(1, "Edited while excluded", false))));
        var stored = await host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ReadLabSourceNoteAsync(LabSourceService.OwnerScope, note.Id));
        Assert.Equal("https://sre.google/sre-book/talks/retries", stored!.VideoUrl);                    // the anchor is kept
        await lab.Act(LabSourceAction.RestoreToProposed);                                                   // proposed is link-only: the URL returns
        var restored = (await lab.List()).Notes.Single(n => n.Id == note.Id);
        Assert.Equal(("https://sre.google/sre-book/talks/retries", "https://sre.google/sre-book/talks/retries?t=754"), (restored.VideoUrl, restored.Link));
    }

    [Fact]
    public async Task Pages_are_bounded_stable_and_return_every_note_once_and_the_source_cap_holds()
    {
        using var host = new JarvisApiFactory(); var lab = await Build(host);
        for (var i = 0; i < LabSourceNoteLimits.PerSource; i++) await lab.Note(start: i * 10, length: 2_000);
        Assert.Equal(409, await Status(() => lab.Note()));                                                  // the 501st on this source
        var seen = new List<Guid>(); string? after = null; var pages = 0;
        do
        {
            var page = await lab.List(after, limit: 500);                                                  // asking for more still gives 50
            Assert.InRange(page.Notes.Count, 1, LabSourceNoteService.PageSize);
            Assert.True(page.Notes.Sum(n => n.Excerpt?.Length ?? 0) <= LabSourceNoteService.PageExcerptBudget);
            Assert.All(page.Notes, n => Assert.True(n.Excerpt!.Length == LabSourceNoteService.ExcerptMax && n.Truncated && n.Text == "My own words"));
            seen.AddRange(page.Notes.Select(n => n.Id)); after = page.Next; pages++;
        } while (after is not null);
        Assert.Equal((LabSourceNoteLimits.PerSource, LabSourceNoteLimits.PerSource, 10), (seen.Count, seen.Distinct().Count(), pages));
        var starts = new List<int>();
        foreach (var id in seen) starts.Add((await host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ReadLabSourceNoteAsync(LabSourceService.OwnerScope, id)))!.Start!.Value);
        Assert.Equal(starts.Order(), starts);                                                               // document order
        Assert.Equal(400, await Status(() => lab.List("not-a-cursor")));
    }

    [Fact]
    public async Task Edits_are_revisioned_creates_replay_and_deletes_are_idempotent()
    {
        using var host = new JarvisApiFactory(); var lab = await Build(host);
        var request = Guid.NewGuid();
        var note = await lab.Note(request: request);
        Assert.Equal(note.Id, (await lab.Note(request: request)).Id);                                       // replay
        Assert.Equal(409, await Status(() => lab.Note(start: 8, request: request)));                        // same id, other place
        var edited = await lab.Notes.EditAsync(Owner, note.Id, new(1, "Better words", true));
        Assert.Equal((2, "Better words", true), (edited.Revision, edited.Text, edited.QuestionForLater));
        Assert.Equal(409, await Status(() => lab.Notes.EditAsync(Owner, note.Id, new(1, "Stale", false))));
        Assert.Equal(note.Id, (await lab.Note(request: request)).Id);                                       // the original create still replays
        await lab.Notes.DeleteAsync(Owner, note.Id); await lab.Notes.DeleteAsync(Owner, note.Id);
        Assert.Empty((await lab.List()).Notes);
        Assert.Equal(404, await Status(() => lab.Notes.EditAsync(Owner, note.Id, new(3, "After", false))));
        Assert.Equal(404, await Status(() => lab.Note(request: request)));
    }

    [Fact]
    public async Task A_granted_phone_reads_and_creates_but_never_edits_and_an_ungranted_one_is_refused()
    {
        using var host = new JarvisApiFactory(); var lab = await Build(host);
        Assert.Equal(403, await Status(() => lab.Notes.ListAsync(new LabActor(false, "unknown-phone", "hash", LabProtocol.Unlocked), Book, null, null)));
        Assert.Equal(403, await Status(() => lab.Notes.EditAsync(new LabActor(false, "unknown-phone", "hash", LabProtocol.Unlocked), Guid.NewGuid(), new(1, "x", false))));

        const string DeviceId = "lab-notes-phone";
        using var owner = host.CreateAuthorisedClient();
        var devices = host.Services.GetRequiredService<DeviceService>();
        await devices.RegisterAsync(new(DeviceId, "Lab notes fixture", DeviceKind.AndroidCompanion, new(true, true, false, false, [])));
        await devices.VerifyAsync(DeviceId);
        using var credential = await owner.PostAsJsonAsync($"/api/devices/{DeviceId}/credential", new { });
        var issued = (await credential.Content.ReadFromJsonAsync<IssuedDeviceCredential>(LifeScenarioTests.Json))!;
        (await owner.PostAsJsonAsync($"/api/devices/{DeviceId}/grants", new GrantDeviceCapabilityRequest(LabAccess.CapabilityId, LabAccess.CapabilityVersion, "{}",
            DateTimeOffset.UtcNow.AddDays(30), Guid.NewGuid(), "Lab notes"))).EnsureSuccessStatusCode();
        using var phone = host.CreateClient();
        phone.DefaultRequestHeaders.Add("X-Jarvis-Key", issued.Secret);
        phone.DefaultRequestHeaders.Add(LabProtocol.DeviceLockHeader, LabProtocol.Unlocked);
        phone.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", (await host.Services.GetRequiredService<IPrivacyReader>().StatusAsync()).Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var notes = $"{LabEndpoints.PhoneSources}/{Book}/notes";
        using var created = await phone.PostAsJsonAsync(notes, new CreateLabSourceNoteRequest(Guid.NewGuid(), "From the phone",
            VideoUrl: "https://sre.google/sre-book/talks/slo", TimestampSeconds: 60), LifeScenarioTests.Json);
        created.EnsureSuccessStatusCode();
        var made = (await created.Content.ReadFromJsonAsync<LabSourceNoteView>(LifeScenarioTests.Json))!;
        var listed = (await phone.GetFromJsonAsync<LabSourceNotesPage>(notes, LifeScenarioTests.Json))!;
        Assert.Contains(listed.Notes, n => n.Id == made.Id && n.Text == "From the phone");
        var source = (await host.Services.GetRequiredService<LabSourceService>().ListAsync(Owner)).Single(x => x.Key == Book);
        await host.Services.GetRequiredService<LabSourceService>().ApplyAsync(Owner, Book, new(LabSourceAction.Exclude, source.Revision));
        Assert.DoesNotContain("sre.google", await phone.GetStringAsync(notes));                             // E208-1: the phone's list too
        using var edit = await phone.PutAsJsonAsync($"{LabEndpoints.Prefix}/notes/{made.Id}", new EditLabSourceNoteRequest(1, "x", false), LifeScenarioTests.Json);
        Assert.Equal(HttpStatusCode.Forbidden, edit.StatusCode);
        using var delete = await phone.PostAsync($"{LabEndpoints.Prefix}/notes/{made.Id}/delete", null);
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
    }
}
