using Jarvis.Api.Ingestion;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>ADR 0075 slice 3: finished Lab requests retire to tombstones that can never run again.</summary>
public sealed partial class PostgresSessionTests
{
    private static readonly LabActor LabRetentionOwner = new(true, null, null);
    private const string LabRetentionScope = LabSourceService.OwnerScope;

    // A retired request id is refused with 410 before anything else is looked at: no fetch, no model call, no new record.
    [Fact]
    public async Task LabRetention_a_retired_derivation_or_ingestion_request_id_is_refused_with_410()
    {
        using var root = new JarvisApiFactory();
        using var host = root.WithWebHostBuilder(b => { b.UseSetting(LabDerivationService.EnabledKey, "true"); b.UseSetting(LabIngestionService.EnabledKey, "true"); });
        var transaction = host.Services.GetRequiredService<ICoreTransaction>();
        var derivation = Guid.NewGuid(); var ingestion = Guid.NewGuid(); var at = DateTimeOffset.UtcNow.AddDays(-60);
        await transaction.ExecuteAsync(async w =>
        {
            await w.SaveLabDerivationRequestAsync(new(LabRetentionScope, derivation, "", 0, LabDerivationState.Retired, 0, at, CompletedAt: at));
            await w.SaveLabIngestionRequestAsync(new(LabRetentionScope, ingestion, "", "", LabIngestionState.Retired, LabStoredMode.Full, 0, 0, at, CompletedAt: at));
            return true;
        });
        var lessons = host.Services.GetRequiredService<LabDerivationService>();
        var derived = await Assert.ThrowsAsync<DomainException>(() => lessons.DeriveAsync(LabRetentionOwner, derivation, "google-sre-book", 1));
        Assert.Equal(410, derived.StatusCode); Assert.Equal(LabRetention.RetiredRequest, derived.Message);
        var fetches = host.Services.GetRequiredService<LabIngestionService>();
        var fetched = await Assert.ThrowsAsync<DomainException>(() => fetches.FetchAsync(LabRetentionOwner, ingestion, "google-sre-book", "https://sre.google/sre-book/"));
        Assert.Equal(410, fetched.StatusCode);
        // The tombstones are unchanged and still there, so the ids stay spent and keep counting toward the limits.
        var after = await transaction.ExecuteAsync(async w => (await w.ReadLabDerivationRequestAsync(LabRetentionScope, derivation), await w.ReadLabIngestionRequestAsync(LabRetentionScope, ingestion)));
        Assert.Equal(LabDerivationState.Retired, after.Item1!.State); Assert.Equal(LabIngestionState.Retired, after.Item2!.State);
    }

    [PostgresFact]
    public async Task LabRetention_retires_old_finished_requests_scrubs_them_and_counts_them_in_the_preview()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString);
        var factory = host.Services.GetRequiredService<IDbContextFactory<SessionDbContext>>();
        var now = DateTimeOffset.UtcNow; var old = now.AddDays(-40); var recent = now.AddDays(-5);
        Guid oldAsk = Guid.NewGuid(), runningAsk = Guid.NewGuid(), oldDerivation = Guid.NewGuid(), recentDerivation = Guid.NewGuid(), oldIngestion = Guid.NewGuid();
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.LabAskRequests.Add(new() { OwnerScope = LabRetentionScope, RequestId = oldAsk, NotebookId = Guid.NewGuid(), Incarnation = Guid.NewGuid(), Revision = 1, SelectionHash = "h",
                State = (int)LabAskState.Stored, StartedAt = old, CompletedAt = old, Origin = "device-1", ModelRoute = "route", Reason = "kept" });
            db.LabAskRequests.Add(new() { OwnerScope = LabRetentionScope, RequestId = runningAsk, NotebookId = Guid.NewGuid(), Incarnation = Guid.NewGuid(), Revision = 1, SelectionHash = "h",
                State = (int)LabAskState.Dispatched, StartedAt = old });                                     // in flight: never touched
            db.LabDerivationRequests.Add(new() { OwnerScope = LabRetentionScope, RequestId = oldDerivation, SourceKey = "s", VersionSequence = 1,
                State = (int)LabDerivationState.Rejected, StartedAt = old, CompletedAt = old, ModelRoute = "route", RejectedCheck = "quote", Reason = "why" });
            db.LabDerivationRequests.Add(new() { OwnerScope = LabRetentionScope, RequestId = recentDerivation, SourceKey = "s", VersionSequence = 1,
                State = (int)LabDerivationState.Stored, StartedAt = recent, CompletedAt = recent });          // too recent
            db.LabValidationRecords.Add(new() { OwnerScope = LabRetentionScope, RequestId = oldDerivation, Check = "quote", Passed = false });
            db.LabValidationRecords.Add(new() { OwnerScope = LabRetentionScope, RequestId = recentDerivation, Check = "quote", Passed = true });
            db.LabIngestionRequests.Add(new() { OwnerScope = LabRetentionScope, RequestId = oldIngestion, SourceKey = "s", RequestedUrl = "https://example.org/page",
                State = (int)LabIngestionState.Stored, StartedAt = old, CompletedAt = old, Reason = "ok" });
            await db.SaveChangesAsync();
        }
        var privacy = host.Services.GetRequiredService<IPrivacyStore>();
        var policy = new RetentionPolicy(Enabled: true, ArtifactDays: 30);
        var preview = await privacy.PreviewAsync(policy, now);
        Assert.Equal(3, preview.Eligible.LabRequestsRetired);
        var job = await privacy.RetainAsync(new(Guid.NewGuid(), now, preview.PolicyFingerprint, PrivacyData.RetentionPhrase), policy, now);
        Assert.Equal(3, job.Removed.LabRequestsRetired);

        await using var check = await factory.CreateDbContextAsync();
        var ask = await check.LabAskRequests.AsNoTracking().SingleAsync(x => x.RequestId == oldAsk);
        Assert.Equal((int)LabAskState.Retired, ask.State); Assert.Null(ask.Origin); Assert.Null(ask.ModelRoute); Assert.Null(ask.Reason);
        Assert.Equal((int)LabAskState.Dispatched, (await check.LabAskRequests.AsNoTracking().SingleAsync(x => x.RequestId == runningAsk)).State);
        var derivation = await check.LabDerivationRequests.AsNoTracking().SingleAsync(x => x.RequestId == oldDerivation);
        Assert.Equal((int)LabDerivationState.Retired, derivation.State); Assert.Null(derivation.RejectedCheck); Assert.Null(derivation.Reason);
        Assert.Equal((int)LabDerivationState.Stored, (await check.LabDerivationRequests.AsNoTracking().SingleAsync(x => x.RequestId == recentDerivation)).State);
        Assert.Equal([recentDerivation], await check.LabValidationRecords.AsNoTracking().Select(x => x.RequestId).ToListAsync());   // the retired one's checks went
        var ingestion = await check.LabIngestionRequests.AsNoTracking().SingleAsync(x => x.RequestId == oldIngestion);
        Assert.Equal((int)LabIngestionState.Retired, ingestion.State); Assert.Equal("", ingestion.RequestedUrl); Assert.Null(ingestion.Reason);
        Assert.Equal(2, await check.LabAskRequests.CountAsync());   // tombstones stay, so they still count toward the request limits
    }
}
