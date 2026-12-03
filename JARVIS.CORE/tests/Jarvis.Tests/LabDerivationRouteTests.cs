using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Api.Ingestion;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0048 routes: asking for a lesson needs the owner step-up with its own scope and the data epoch, and is off unless the operator
// switched it on; listing is owner-only; reviewing needs the owner and the epoch. The real app wiring; no model is ever called here.
public sealed class LabDerivationRouteTests
{
    private const string Lesson = LabEndpoints.Prefix + "/sources/google-sre-book/versions/1/lesson";
    private const string Lessons = LabEndpoints.Prefix + "/sources/google-sre-book/lessons";

    private static async Task<HttpClient> Owner(WebApplicationFactory<Program> host, bool stepUp = true, bool epoch = true)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Jarvis-Key", JarvisApiFactory.TestKey);
        if (stepUp) TestOwnerManagement.Authorize(client);
        if (epoch)
        {
            var status = await host.Services.GetRequiredService<IPrivacyReader>().StatusAsync();
            client.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", status.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        return client;
    }

    [Fact]
    public async Task Asking_for_a_lesson_is_off_by_default_and_needs_step_up_and_the_epoch()
    {
        using var host = new JarvisApiFactory();
        using var owner = await Owner(host);
        using (var off = await owner.PostAsJsonAsync(Lesson, new LabEndpoints.DeriveLabLessonRequest(Guid.NewGuid()))) Assert.Equal(HttpStatusCode.ServiceUnavailable, off.StatusCode);
        using var plain = await Owner(host, stepUp: false);
        using (var noStepUp = await plain.PostAsJsonAsync(Lesson, new LabEndpoints.DeriveLabLessonRequest(Guid.NewGuid()))) Assert.Equal(HttpStatusCode.Forbidden, noStepUp.StatusCode);
        using var noEpoch = await Owner(host, epoch: false);
        using (var bare = await noEpoch.PostAsJsonAsync(Lesson, new LabEndpoints.DeriveLabLessonRequest(Guid.NewGuid()))) Assert.Equal((HttpStatusCode)428, bare.StatusCode);
        using var stranger = host.CreateClient();
        using (var anonymous = await stranger.PostAsJsonAsync(Lesson, new LabEndpoints.DeriveLabLessonRequest(Guid.NewGuid()))) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Null((await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow)).LabDerivationRequests);
        // Listing is the owner's, with no step-up, and says that asking is switched off.
        var listed = (await plain.GetFromJsonAsync<LabLessonsView>(Lessons, LifeScenarioTests.Json))!;
        Assert.Equal((false, 0), (listed.Enabled, listed.Items.Count));
        using (var anonymousList = await stranger.GetAsync(Lessons)) Assert.Equal(HttpStatusCode.Unauthorized, anonymousList.StatusCode);
    }

    [Fact]
    public async Task An_enrolled_browser_needs_exactly_the_lesson_scope()
    {
        using var host = new JarvisApiFactory();
        var epoch = (await host.Services.GetRequiredService<IPrivacyReader>().StatusAsync()).Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains(LabDerivationService.DeriveScope, Jarvis.Api.Security.BrowserOwnerAccess.AllowedScopes);
        // Every other scope, including fetching, is not enough.
        using var narrow = BrowserEnrollmentTests.Browser(host, await BrowserEnrollmentTests.Enrol(host)); narrow.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", epoch);
        var without = await BrowserEnrollmentTests.Elevate(narrow, [.. Jarvis.Api.Security.BrowserOwnerAccess.AllowedScopes.Where(s => s != LabDerivationService.DeriveScope)]);
        narrow.DefaultRequestHeaders.Add(Jarvis.Api.Security.BrowserOwnerAccess.ElevationHeader, without.Token);
        using (var refused = await narrow.PostAsJsonAsync(Lesson, new LabEndpoints.DeriveLabLessonRequest(Guid.NewGuid()))) Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        // The lesson scope alone reaches the service, which then refuses because lessons are switched off.
        using var browser = BrowserEnrollmentTests.Browser(host, await BrowserEnrollmentTests.Enrol(host)); browser.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", epoch);
        var only = await BrowserEnrollmentTests.Elevate(browser, LabDerivationService.DeriveScope);
        browser.DefaultRequestHeaders.Add(Jarvis.Api.Security.BrowserOwnerAccess.ElevationHeader, only.Token);
        using (var reached = await browser.PostAsJsonAsync(Lesson, new LabEndpoints.DeriveLabLessonRequest(Guid.NewGuid()))) Assert.Equal(HttpStatusCode.ServiceUnavailable, reached.StatusCode);
    }

    [Fact]
    public async Task The_owner_accepts_or_rejects_a_lesson_against_its_revision_and_never_a_withdrawn_one()
    {
        using var host = new JarvisApiFactory();
        var store = host.Services.GetRequiredService<ICoreTransaction>();
        var id = Guid.NewGuid(); var withdrawn = Guid.NewGuid();
        await store.ExecuteAsync(async w =>
        {
            await w.AddLabDerivedItemAsync(LabDerivationStorageTests.Item(id, Guid.NewGuid(), version: 1) with { OwnerScope = LabSourceService.OwnerScope });
            await w.AddLabDerivedItemAsync(LabDerivationStorageTests.Item(withdrawn, Guid.NewGuid(), version: 1, key: "aws-builders-library") with { OwnerScope = LabSourceService.OwnerScope });
            await w.WithdrawLabDerivedItemsAsync(LabSourceService.OwnerScope, "aws-builders-library", DateTimeOffset.UtcNow);
            return 0;
        });
        using var owner = await Owner(host, stepUp: false);
        var review = (Guid item, int revision, bool accept) => owner.PostAsJsonAsync($"{LabEndpoints.Prefix}/lessons/{item}/review", new LabEndpoints.ReviewLabLessonRequest(revision, accept));
        using (var accepted = await review(id, 1, true))
        {
            accepted.EnsureSuccessStatusCode();
            var item = (await accepted.Content.ReadFromJsonAsync<LabDerivedItemRecord>(LifeScenarioTests.Json))!;
            Assert.Equal((LabDerivedItemStatus.Accepted, 2), (item.Status, item.Revision));
        }
        using (var stale = await review(id, 1, false)) Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using (var rejected = await review(id, 2, false)) Assert.Equal(LabDerivedItemStatus.Rejected, (await rejected.Content.ReadFromJsonAsync<LabDerivedItemRecord>(LifeScenarioTests.Json))!.Status);
        using (var gone = await review(withdrawn, 2, true)) Assert.Equal(HttpStatusCode.Conflict, gone.StatusCode);
        using (var unknown = await review(Guid.NewGuid(), 1, true)) Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        // Reviewing needs the data epoch.
        using var noEpoch = await Owner(host, stepUp: false, epoch: false);
        using (var bare = await noEpoch.PostAsJsonAsync($"{LabEndpoints.Prefix}/lessons/{id}/review", new LabEndpoints.ReviewLabLessonRequest(3, true))) Assert.Equal((HttpStatusCode)428, bare.StatusCode);
        // The listing shows the lesson with its new status and its content.
        var listed = (await owner.GetFromJsonAsync<LabLessonsView>(Lessons, LifeScenarioTests.Json))!;
        var shown = Assert.Single(listed.Items);
        Assert.Equal((id, LabDerivedItemStatus.Rejected, 3), (shown.Id, shown.Status, shown.Revision));
        Assert.NotNull(shown.Content);
    }
}
