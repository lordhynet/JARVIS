using System.Data;
using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Microsoft.EntityFrameworkCore;
using Jarvis.Orchestrator.Recordings;
using Jarvis.Orchestrator.Forge;

namespace Jarvis.Persistence;

public sealed class PostgresPrivacyStore(IDbContextFactory<SessionDbContext> factory, AudioFenceChanges audioChanges,
    IRecordingAudioFiles? recordingFiles = null, IProtectedRecordProtector? protectedRecords = null,
    Jarvis.Orchestrator.Lab.LabSourcePinChallenges? pinChallenges = null, Jarvis.Orchestrator.Mail.MailErasure? mail = null) : IPrivacyStore
{
    public async Task<PrivacyStatus> StatusAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return (await db.PrivacyControls.AsNoTracking().SingleAsync(x => x.Id == 1, ct)).Status();
    }
    private static void RequireEpoch(PrivacyControlRow row) => Guard.Require(PrivacyContext.Epoch is null || PrivacyContext.Epoch == row.Epoch,
        409, "This request predates data erasure. Reconnect before continuing.");
    private static async Task<PrivacyControlRow> Exclusive(SessionDbContext db, CancellationToken ct) =>
        (await db.PrivacyControls.FromSqlRaw("SELECT * FROM \"PrivacyControls\" WHERE \"Id\"=1 FOR UPDATE").ToListAsync(ct)).Single();
    private static async Task<(RuntimeDocument Row, RuntimeState State, PostgresRuntimeHotState Hot)> Runtime(SessionDbContext db, CancellationToken ct)
    {
        var row = await db.RuntimeDocuments.SingleAsync(x => x.Id == 1, ct);
        var state = JsonSerializer.Deserialize<RuntimeState>(row.Json)!;
        var hot = await PostgresRuntimeHotState.LoadAsync(db, state, row.Fingerprint, ct); return (row, state, hot);
    }
    private static PrivacyCounts AllCounts(RuntimeState state, int sessions, IReadOnlyList<WorkflowRun> workflows) => new(sessions,
        state.TrainingAttempts.Values.Count(x => x.DeletedAt is null), state.CoachingAttempts.Values.Count(x => x.DeletedAt is null),
        state.VoiceTurns.Count, state.ProviderResults.Count, workflows.Count(x => x.DeletedAt is null), state.AgentRuns.Values.Count(x => x.DeletedAt is null), ContextMemories: state.ContextMemories.Count, CreationReceipts: state.CreationReceipts.Count);
    public async Task<CoreDataExport> ExportAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var control = await db.PrivacyControls.AsNoTracking().SingleAsync(x => x.Id == 1, ct); RequireEpoch(control);
        // Named sets are required: these tables share a CLR shape but not an identity namespace.
        var count = await db.ForgeCheckIns.LongCountAsync(ct) + await db.ForgeCapacity.LongCountAsync(ct);
        ForgeProtectedJson.RequireExportSize(count, 0);
        var paddedBytes = (await db.ForgeCheckIns.SumAsync(x => (long?)x.Ciphertext.Length, ct) ?? 0) +
            (await db.ForgeCapacity.SumAsync(x => (long?)x.Ciphertext.Length, ct) ?? 0);
        ForgeProtectedJson.RequireExportSize(count, paddedBytes); // reject before materializing ciphertext
        var checkIns = await db.ForgeCheckIns.AsNoTracking().ToArrayAsync(ct);
        var capacity = await db.ForgeCapacity.AsNoTracking().ToArrayAsync(ct);
        var protectedExport = ForgeProtectedJson.ExportRevisions(protectedRecords,
            checkIns.Select(x => x.Record(ForgeProtectedKind.CheckIn)).Concat(capacity.Select(x => x.Record(ForgeProtectedKind.Capacity))).ToArray(), control.Epoch, ct);
        var (_, state, _) = await Runtime(db, ct);
        var sessions = (await db.Sessions.AsNoTracking().Include(x => x.Checkpoints).OrderBy(x => x.Id).ToListAsync(ct)).Select(x => x.ToContract()).ToList();
        var runs = (await db.WorkflowRuns.AsNoTracking().ToListAsync(ct)).Select(x => x.ToContract()).ToList();
        var events = await db.WorkflowEvents.AsNoTracking().OrderBy(x => x.OccurredAt).Select(x => new WorkflowEvent(x.EventId, x.RunId, x.Revision, x.Status, x.OccurredAt)).ToListAsync(ct);
        var jobs = (await db.PrivacyJobs.AsNoTracking().ToListAsync(ct)).Select(x => x.Contract()).ToList();
        var travel = await PostgresTravelStore.Snapshot(db, ct);
        var recordings = await PostgresRecordingStore.Snapshot(db, ct);
        var forge = (await db.ForgeProgrammes.AsNoTracking().OrderBy(x => x.Id).ToListAsync(ct)).Select(x => x.Contract()).ToArray();
        var lab = (await db.LabNotebooks.AsNoTracking().OrderBy(x => x.Id).ToListAsync(ct)).Select(x => x.Contract()).ToArray();
        var sources = (await db.LabSources.AsNoTracking().OrderBy(x => x.OwnerScope).ThenBy(x => x.Key).ToListAsync(ct)).Select(x => x.Contract()).ToArray();
        var sourceTerms = (await db.LabSourceTerms.AsNoTracking().OrderBy(x => x.OwnerScope).ThenBy(x => x.Key).ThenBy(x => x.Sequence).ToListAsync(ct)).Select(x => x.Contract()).ToArray();
        var sourceChanges = (await db.LabSourceChanges.AsNoTracking().OrderBy(x => x.OwnerScope).ThenBy(x => x.Key).ThenBy(x => x.Sequence).ToListAsync(ct)).Select(x => x.Contract()).ToArray();
        // ADR 0047: version manifests are projected without Text, so stored page text is never loaded or exported.
        var sourceVersions = (await db.LabSourceVersions.AsNoTracking().OrderBy(x => x.OwnerScope).ThenBy(x => x.SourceKey).ThenBy(x => x.Sequence)
            .Select(x => new LabSourceVersionRow { OwnerScope = x.OwnerScope, SourceKey = x.SourceKey, Sequence = x.Sequence, Url = x.Url, UrlHash = x.UrlHash,
                ContentHash = x.ContentHash, Title = x.Title, StoredMode = x.StoredMode, TextBytes = x.TextBytes, RetrievedAt = x.RetrievedAt,
                TermsSequence = x.TermsSequence, Licence = x.Licence, PrivateUseOnly = x.PrivateUseOnly, Status = x.Status,
                QuarantineReason = x.QuarantineReason, TextPurgedAt = x.TextPurgedAt }).ToListAsync(ct)).Select(x => x.Contract()).ToArray();
        var ingestionRequests = (await db.LabIngestionRequests.AsNoTracking().OrderBy(x => x.StartedAt).ThenBy(x => x.RequestId).ToListAsync(ct)).Select(x => x.Contract()).ToArray();
        var derivationRequests = (await db.LabDerivationRequests.AsNoTracking().OrderBy(x => x.StartedAt).ThenBy(x => x.RequestId).ToListAsync(ct)).Select(x => x.Contract()).ToArray();
        var validationRecords = (await db.LabValidationRecords.AsNoTracking().ToListAsync(ct)).OrderBy(x => x.RequestId).ThenBy(x => x.Check, StringComparer.Ordinal).Select(x => x.Contract()).ToArray();
        var derivedItems = (await db.LabDerivedItems.AsNoTracking().OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync(ct)).Select(x => x.Contract()).ToArray();
        var askRequests = (await db.LabAskRequests.AsNoTracking().OrderBy(x => x.StartedAt).ThenBy(x => x.RequestId).ToListAsync(ct)).Select(x => x.Contract()).ToArray();
        var overlays = (await db.LabNotebookOverlays.AsNoTracking().OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync(ct)).Select(x => x.Contract()).ToArray();
        var decisions = (await db.LabOverlayDecisions.AsNoTracking().OrderBy(x => x.At).ThenBy(x => x.OperationId).ToListAsync(ct)).Select(x => x.Contract()).ToArray();
        var plans = (await db.LabPlanRevisions.AsNoTracking().OrderBy(x => x.OwnerScope).ThenBy(x => x.Revision).ToListAsync(ct)).Select(x => x.Contract()).ToArray();
        var notes = (await db.LabSourceNotes.AsNoTracking().OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync(ct)).Select(x => x.Contract()).ToArray();
        var diagnostics = (await db.LabDiagnostics.AsNoTracking().OrderBy(x => x.At).ThenBy(x => x.RequestId).ToListAsync(ct)).Select(x => x.Contract()).ToArray();
        var interviews = (await db.InterviewRecords.AsNoTracking().OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync(ct)).Select(x => x.Contract()).ToArray();
        var interviewQuestions = (await db.InterviewQuestions.AsNoTracking().OrderBy(x => x.RecordId).ThenBy(x => x.Position).ThenBy(x => x.Id).ToListAsync(ct))
            .Select(x => x.Contract()).ToArray();
        var routines = (await db.HouseholdRoutines.AsNoTracking().Where(x => x.DeletedAt == null).ToListAsync(ct)).Select(x => x.Contract())
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToArray();
        var recipes = (await db.Recipes.AsNoTracking().Where(x => x.DeletedAt == null).ToListAsync(ct)).Select(x => x.Contract())
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToArray();
        var shifts = (await db.WorkShifts.AsNoTracking().Where(x => x.DeletedAt == null).ToListAsync(ct)).Select(x => x.Contract())
            .OrderBy(x => x.StartsAt).ThenBy(x => x.Id).ToArray();
        var workoutPreferences = (await db.WorkoutPreferences.AsNoTracking().ToListAsync(ct)).Select(x => x.Contract())
            .OrderBy(x => x.OwnerScope, StringComparer.Ordinal).ToArray();
        var workoutEntries = (await db.WorkoutEntries.AsNoTracking().Where(x => x.DeletedAt == null).ToListAsync(ct)).Select(x => x.Contract())
            .OrderBy(x => x.Date).ThenBy(x => x.Id).ToArray();
        var applications = (await db.JobApplications.AsNoTracking().OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync(ct)).Select(x => x.Contract()).ToArray();
        // ADR 0094 §3: account metadata only. The token columns are not even read.
        var mailAccounts = (await db.MailAccounts.AsNoTracking().OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .Select(x => new { x.Id, x.Provider, x.Label, x.Address, x.Scopes, x.State, x.CreatedAt, x.UpdatedAt }).ToListAsync(ct))
            .Select(x => new MailAccountExport(x.Id, x.Provider, x.Label, x.Address, x.Scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries), x.State, x.CreatedAt, x.UpdatedAt)).ToArray();
        var export = PrivacyData.Export(control.Status(), state, sessions, runs, events, jobs, now, (await PostgresDomainRegistryStore.Snapshot(db, ct)).Export()) with {
            TravelRoutes = travel.Routes.Values.ToArray(), TravelLineStates = travel.Lines.Values.ToArray(), InterviewRecordings = recordings.Sessions.Values.Select(r => r.View).ToArray(),
            ForgeProgrammes = forge.Length == 0 ? null : forge, ForgeProtectedRecords = protectedExport, LabNotebooks = lab.Length == 0 ? null : lab,
            LabSources = sources.Length == 0 ? null : sources, LabSourceTerms = sourceTerms.Length == 0 ? null : sourceTerms,
            LabSourceChanges = sourceChanges.Length == 0 ? null : sourceChanges,
            LabSourceVersions = sourceVersions.Length == 0 ? null : sourceVersions, LabIngestionRequests = ingestionRequests.Length == 0 ? null : ingestionRequests,
            LabDerivationRequests = derivationRequests.Length == 0 ? null : derivationRequests, LabValidationRecords = validationRecords.Length == 0 ? null : validationRecords,
            LabDerivedItems = derivedItems.Length == 0 ? null : derivedItems,
            LabAskRequests = askRequests.Length == 0 ? null : askRequests, LabNotebookOverlays = overlays.Length == 0 ? null : overlays,
            LabOverlayDecisions = decisions.Length == 0 ? null : decisions,
            LabPlanRevisions = plans.Length == 0 ? null : plans,
            LabSourceNotes = notes.Length == 0 ? null : notes,
            LabDiagnostics = diagnostics.Length == 0 ? null : diagnostics,
            InterviewRecords = interviews.Length == 0 ? null : interviews,
            InterviewQuestions = interviewQuestions.Length == 0 ? null : interviewQuestions,
            JobApplications = applications.Length == 0 ? null : applications,
            HouseholdRoutines = routines.Length == 0 ? null : routines,
            Recipes = recipes.Length == 0 ? null : recipes,
            WorkShifts = shifts.Length == 0 ? null : shifts,
            WorkoutPreferences = workoutPreferences.Length == 0 ? null : workoutPreferences,
            WorkoutEntries = workoutEntries.Length == 0 ? null : workoutEntries,
            MailAccounts = mailAccounts.Length == 0 ? null : mailAccounts,
            ExportSensitivity = protectedExport is null ? null : ForgeProtectedRevisionExport.Sensitivity,
            ExportStorageAdvice = protectedExport is null ? null : ForgeProtectedRevisionExport.StorageAdvice };
        await tx.CommitAsync(ct); return export;
    }
    public async Task<RetentionPreview> PreviewAsync(RetentionPolicy policy, DateTimeOffset asOf, CancellationToken ct = default)
    {
        PrivacyData.Validate(policy);
        // Use the same pure eligibility rules as apply, without exposing internal claims or credentials.
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var control = await db.PrivacyControls.AsNoTracking().SingleAsync(x => x.Id == 1, ct); RequireEpoch(control);
        var (_, state, _) = await Runtime(db, ct);
        var sessions = (await db.Sessions.AsNoTracking().Include(x => x.Checkpoints).ToListAsync(ct)).Select(x => x.ToContract()).ToList();
        var runs = (await db.WorkflowRuns.AsNoTracking().ToListAsync(ct)).Select(x => x.ToContract()).ToList();
        var commands = PostgresDeviceCommandStore.Prunable(db, policy, asOf);
        var counts = PrivacyData.Counts(state, sessions, runs, policy, asOf) with
        {
            DeviceCommands = await commands.CountAsync(ct),
            DeviceReceipts = await db.DeviceReceipts.CountAsync(x => commands.Any(command => command.Id == x.CommandId), ct),
            LabRequestsRetired = await PostgresLabRetention.CountAsync(db, policy, asOf, ct)
        };
        counts = RecordingRetention.Counts(await PostgresRecordingStore.Snapshot(db, ct), counts, asOf);
        var result = new RetentionPreview(asOf, PrivacyData.PolicyHash(policy), policy, counts);
        await tx.CommitAsync(ct); return result;
    }
    public async Task<IReadOnlyList<PrivacyJob>> JobsAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var control = await db.PrivacyControls.AsNoTracking().SingleAsync(x => x.Id == 1, ct); RequireEpoch(control);
        var jobs = (await db.PrivacyJobs.AsNoTracking().OrderByDescending(x => x.CompletedAt).Take(100).ToListAsync(ct)).Select(x => x.Contract()).ToList();
        await tx.CommitAsync(ct); return jobs;
    }
    public async Task<PrivacyStatus> EraseAsync(EraseCoreRequest request, string keyFingerprint, DateTimeOffset now, CancellationToken ct = default)
    {
        now = new DateTimeOffset(now.UtcTicks - now.UtcTicks % 10, TimeSpan.Zero);
        Guard.Require(request.RequestId != Guid.Empty && request.Confirmation == PrivacyData.ErasePhrase, 400, "Type the exact erasure confirmation and supply a request ID.");
        Guard.Require(keyFingerprint is { Length: 64 }, 401, "Authenticated key identity is required for erasure.");
        await using var db = await factory.CreateDbContextAsync(ct); await using var tx = await db.Database.BeginTransactionAsync(ct);
        var control = await Exclusive(db, ct);
        if (control.Erased && control.ErasureRequestId == request.RequestId) return control.Status();
        RequireEpoch(control); Guard.Require(!control.Erased && control.Revision == request.ExpectedRevision, 409, "Privacy state changed. Reload before erasing.");
        var (row, state, hot) = await Runtime(db, ct);
        var runs = (await db.WorkflowRuns.AsNoTracking().ToListAsync(ct)).Select(x => x.ToContract()).ToList();
        var counts = AllCounts(state, await db.Sessions.CountAsync(ct), runs) with
        {
            DeviceGrants = await db.DeviceGrants.CountAsync(ct),
            DeviceCommands = await db.DeviceCommands.CountAsync(ct),
            DeviceReceipts = await db.DeviceReceipts.CountAsync(ct),
            ForgeProgrammes = await db.ForgeProgrammes.CountAsync(ct),
            LabNotebooks = await db.LabNotebooks.CountAsync(ct),
            LabSources = await db.LabSources.CountAsync(ct),
            LabSourceVersions = await db.LabSourceVersions.CountAsync(ct)
        };
        counts = RecordingRetention.Counts(await PostgresRecordingStore.Snapshot(db, ct), counts);
        // The exclusive privacy gate also excludes a file publisher holding the shared D2 gate.
        // Do not report erasure success if ciphertext deletion fails.
        if (recordingFiles is not null) await recordingFiles.EraseAsync(ct);
        // ADR 0094 §3: read the Gmail sign-ins to revoke before deleting them; revocation starts only after the commit, best-effort.
        var mailHandoff = mail is null ? Jarvis.Orchestrator.Mail.MailErasureHandoff.None
            : mail.Collect((await db.MailAccounts.AsNoTracking().ToListAsync(ct)).Select(MailRow), control.Epoch);
        await db.InterviewRecordings.ExecuteDeleteAsync(ct);
        hot.Apply(row, PrivacyData.EmptyAfterErase(state), applyTraining: false);
        await db.RuntimeTrainingRows.ExecuteDeleteAsync(ct);
        await db.GeneratedPracticeQuestions.ExecuteDeleteAsync(ct);   // rows only; the table and migration history remain
        await db.DomainDefinitions.ExecuteUpdateAsync(x => x.SetProperty(d => d.CurrentVersionId, (Guid?)null), ct);
        await db.DomainDefinitions.ExecuteDeleteAsync(ct);
        await db.TravelRoutes.ExecuteDeleteAsync(ct); await db.TravelLineStates.ExecuteDeleteAsync(ct);
        await db.TravelMonitorState.ExecuteUpdateAsync(x => x.SetProperty(t => t.Json, "{}"), ct);
        await db.Sessions.ExecuteDeleteAsync(ct); await db.WorkflowRuns.ExecuteDeleteAsync(ct); await db.DeviceGrants.ExecuteDeleteAsync(ct); await db.PrivacyJobs.ExecuteDeleteAsync(ct);
        await db.DeviceCommands.ExecuteDeleteAsync(ct);
        await db.ForgeCheckIns.ExecuteDeleteAsync(ct); await db.ForgeCapacity.ExecuteDeleteAsync(ct);
        await db.ProtectedMarkers.ExecuteDeleteAsync(ct);   // ADR 0073: cleared without keys
        await db.ForgeProgrammes.ExecuteDeleteAsync(ct);
        await db.LabMutationReceipts.ExecuteDeleteAsync(ct); await db.LabNotebooks.ExecuteDeleteAsync(ct);
        await db.LabSourceVersions.ExecuteDeleteAsync(ct); await db.LabIngestionRequests.ExecuteDeleteAsync(ct);
        await db.LabValidationRecords.ExecuteDeleteAsync(ct); await db.LabDerivedItems.ExecuteDeleteAsync(ct); await db.LabDerivationRequests.ExecuteDeleteAsync(ct);
        await db.LabOverlayDecisions.ExecuteDeleteAsync(ct); await db.LabNotebookOverlays.ExecuteDeleteAsync(ct); await db.LabAskRequests.ExecuteDeleteAsync(ct);
        await db.LabPlanRevisions.ExecuteDeleteAsync(ct);   // ADR 0053: plan history is owner content and goes with erasure
        await db.LabSourceNotes.ExecuteDeleteAsync(ct);     // ADR 0054: notes are owner content and go with erasure
        await db.LabDiagnostics.ExecuteDeleteAsync(ct);     // ADR 0053: diagnostic receipts go with it
        await db.InterviewQuestions.ExecuteDeleteAsync(ct); // ADR 0056: remembered interviews are private owner content
        await db.InterviewRecords.ExecuteDeleteAsync(ct);
        await db.JobApplications.ExecuteDeleteAsync(ct);    // ADR 0057: applications are owner data
        await db.HouseholdRoutines.ExecuteDeleteAsync(ct);  // ADR 0086: routines are owner data
        await db.Recipes.ExecuteDeleteAsync(ct);            // ADR 0089: recipes are owner data
        await db.WorkShifts.ExecuteDeleteAsync(ct);         // ADR 0091: shifts are owner data
        await db.WorkoutPreferences.ExecuteDeleteAsync(ct); // ADR 0091: so are training preferences
        await db.WorkoutEntries.ExecuteDeleteAsync(ct);     // and what the owner said about training
        await db.MailAccounts.ExecuteDeleteAsync(ct);       // ADR 0094: Gmail accounts and their protected sign-ins
        await db.LabSourcePins.ExecuteDeleteAsync(ct);   // ADR 0046: erasure removes the PIN; phone approvals stay off until it is set again
        await db.LabSourceChanges.ExecuteDeleteAsync(ct); await db.LabSourceTerms.ExecuteDeleteAsync(ct); await db.LabSources.ExecuteDeleteAsync(ct);
        control.Epoch = checked(control.Epoch + 1); control.Revision++; control.Erased = true; control.ErasedAt = now;
        control.ErasureRequestId = request.RequestId; control.ErasureKeyFingerprint = keyFingerprint;
        db.PrivacyJobs.Add(new() { Id = request.RequestId, Kind = "erasure", Fingerprint = PrivacyData.Hash("erasure:" + control.Epoch), CompletedAt = now, CountsJson = JsonSerializer.Serialize(counts) });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        pinChallenges?.ClearAll();   // ADR 0046: no challenge or issue history from before the erasure stays in memory
        mail?.AfterCommit(request.RequestId, mailHandoff);   // ADR 0094: never waits on Google
        audioChanges.LeaseChanged(state.AudioLease, null);
        return control.Status();
    }
    // A stored account that can't be read is counted as an unconfirmed revocation; it never stops the erasure.
    private static Jarvis.Orchestrator.Mail.MailAccountRecord? MailRow(MailAccountRow row) { try { return row.Contract(); } catch (InvalidDataException) { return null; } }
    public async Task<PrivacyStatus> ReopenAsync(ReopenCoreRequest request, string keyFingerprint, CancellationToken ct = default)
    {
        Guard.Require(request.Confirmation == PrivacyData.ReopenPhrase, 400, "Type the exact reopen confirmation.");
        await using var db = await factory.CreateDbContextAsync(ct); await using var tx = await db.Database.BeginTransactionAsync(ct);
        var control = await Exclusive(db, ct); RequireEpoch(control);
        Guard.Require(control.Erased && control.Revision == request.ExpectedRevision, 409, "Core is not awaiting reopen or its state changed.");
        Guard.Require(keyFingerprint.Length == 64 && keyFingerprint != control.ErasureKeyFingerprint, 409, "Rotate Jarvis.ApiKey in appsettings.json, reconnect with the new key, then reopen.");
        control.Epoch = checked(control.Epoch + 1); control.Revision++; control.Erased = false;
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return control.Status();
    }
    public async Task<PrivacyJob> RetainAsync(ApplyRetentionRequest request, RetentionPolicy policy, DateTimeOffset now, CancellationToken ct = default)
    {
        request = request with { AsOf = request.AsOf.ToUniversalTime() };
        PrivacyData.Validate(policy);
        Guard.Require(request.RequestId != Guid.Empty && request.Confirmation == PrivacyData.RetentionPhrase && request.PolicyFingerprint == PrivacyData.PolicyHash(policy),
            400, "Retention confirmation or policy fingerprint is invalid.");
        var fingerprint = PrivacyData.Hash(request.PolicyFingerprint + ":" + request.AsOf.ToUniversalTime().ToString("O"));
        await using var db = await factory.CreateDbContextAsync(ct); await using var tx = await db.Database.BeginTransactionAsync(ct);
        var control = await Exclusive(db, ct); PrivacyContext.RequireWrite(control.Status());
        var prior = await db.PrivacyJobs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.RequestId, ct);
        if (prior is not null) { Guard.Require(prior.Kind == "retention" && prior.Fingerprint == fingerprint, 409, "Privacy job ID was reused for different input."); return prior.Contract(); }
        Guard.Require(request.AsOf <= now && request.AsOf >= now.AddDays(-1), 400, "Retention preview is stale. Reload it before applying.");
        var (row, state, hot) = await Runtime(db, ct);
        var sessionRows = await db.Sessions.Include(x => x.Checkpoints).ToListAsync(ct);
        var workflowRows = await db.WorkflowRuns.ToListAsync(ct);
        var runs = workflowRows.Select(x => x.ToContract()).ToList();
        var counts = PrivacyData.Counts(state, sessionRows.Select(x => x.ToContract()).ToList(), runs, policy, request.AsOf);
        var recordingState = await PostgresRecordingStore.Snapshot(db, ct);
        counts = RecordingRetention.Counts(recordingState, counts, request.AsOf);
        await RecordingRetention.ApplyAsync(recordingState, state, recordingFiles, request.AsOf, ct);
        foreach (var recording in db.InterviewRecordings.Local) recording.Json = JsonSerializer.Serialize(recordingState.Sessions[recording.Id]);
        foreach (var chunk in db.RecordingChunks.Local.ToArray()) if (!recordingState.Chunks.ContainsKey(chunk.Id)) db.RecordingChunks.Remove(chunk);
        var selection = PrivacyData.Select(state, sessionRows.Select(x => x.ToContract()).ToList(), runs, policy, request.AsOf);
        var storiesBefore = Jarvis.Orchestrator.Training.GeneratedPracticeTriggers.StoryVersions(state);
        var voiceIds = PrivacyData.RetainRuntime(state, policy, request.AsOf, selection);
        // Retired conversations lose their generated practice in this same transaction: runtime copies and row text.
        // Plus conversations shown a story that retiring an import just edited (CV claim removal).
        var storyAffected = Jarvis.Orchestrator.Training.GeneratedPracticeTriggers.AffectedByStoryChanges(state, storiesBefore);
        var retiredSessions = selection.Sessions.Union(storyAffected).ToArray();
        var generatedRows = await db.GeneratedPracticeQuestions.Where(r => retiredSessions.Contains(r.SessionId) && r.PurgedAt == null).ToListAsync(ct);
        Jarvis.Orchestrator.Training.GeneratedPracticeTriggers.PurgeRuntime(state, generatedRows.Select(r => r.Id).ToHashSet(),
            storyAffected.Except(selection.Sessions).ToHashSet(), request.AsOf);   // retired conversations keep no manifest
        foreach (var generated in generatedRows) { generated.Json = null; generated.Fingerprint = ""; generated.Lineage = "[]"; generated.PurgedAt = request.AsOf; }
        foreach (var session in sessionRows)
        {
            if (session.Status == SessionStatus.Ended && session.UpdatedAt < request.AsOf.AddDays(-policy.SessionDays)) db.Sessions.Remove(session);
            else
            {
                if (state.RetiredSessions.Contains(session.Id)) {
                    session.Title = "Removed private interview practice"; session.Status = SessionStatus.Ended; session.ActiveDeviceId = null;
                    session.CurrentTask = null; session.HandoffJson = null; session.MessagesJson = "[]"; session.PendingVoiceProjectionIdsJson = "[]"; session.VoiceSummaryJson = null;
                    db.Checkpoints.RemoveRange(session.Checkpoints); session.Checkpoints.Clear(); continue;
                }
                var messages = JsonSerializer.Deserialize<List<ChatMessage>>(session.MessagesJson)!;
                if (messages.Any(x => voiceIds.Contains(x.RequestId)))
                {
                    session.MessagesJson = JsonSerializer.Serialize(messages.Where(x => !voiceIds.Contains(x.RequestId)));
                    session.VoiceSummaryJson = null;
                }
            }
        }
        foreach (var workflow in workflowRows)
        {
            var run = workflow.ToContract();
            if (run.DeletedAt is null && PrivacyData.Finished(run) && run.UpdatedAt < request.AsOf.AddDays(-policy.ArtifactDays))
            {
                var purged = PrivacyData.PurgeWorkflow(run, request.AsOf); workflow.Apply(purged);
                db.WorkflowEvents.Add(new() { EventId = Guid.NewGuid(), RunId = purged.Id, Revision = purged.Revision, Status = purged.Status, OccurredAt = purged.UpdatedAt });
            }
        }
        var grantsPruned = await PostgresDeviceGrantStore.Prunable(db, request.AsOf).ExecuteDeleteAsync(ct);
        var shiftCutoff = request.AsOf - Jarvis.Orchestrator.Shifts.WorkShifts.Kept;
        // ADR 0091 §1: 14 days after the shift ends. A shift an edit moved earlier is only hidden until its request can't be accepted (E406-1).
        foreach (var shiftRow in await db.WorkShifts.Where(x => x.EndsAt <= shiftCutoff).ToListAsync(ct))
        {
            var shift = shiftRow.Contract(); var kept = Jarvis.Orchestrator.Shifts.WorkShifts.Pruned(shift, shiftCutoff);
            if (kept is null) db.WorkShifts.Remove(shiftRow); else if (!ReferenceEquals(kept, shift)) shiftRow.Apply(kept);
        }
        var entryCutoff = Jarvis.Orchestrator.Shifts.WorkoutLog.Cutoff(request.AsOf);
        await db.WorkoutEntries.Where(x => x.Date <= entryCutoff).ExecuteDeleteAsync(ct);   // ADR 0091 §3: 14 days after the entry's date
        var commands = PostgresDeviceCommandStore.Prunable(db, policy, request.AsOf);
        var receiptsPruned = await db.DeviceReceipts.CountAsync(x => commands.Any(command => command.Id == x.CommandId), ct);
        var commandsPruned = await commands.ExecuteDeleteAsync(ct);
        var labRetired = await PostgresLabRetention.RetireAsync(db, policy, request.AsOf, ct);
        hot.Apply(row, state);
        counts = counts with { DeviceGrants = grantsPruned, DeviceCommands = commandsPruned, DeviceReceipts = receiptsPruned, LabRequestsRetired = labRetired };
        var job = new PrivacyJobRow { Id = request.RequestId, Kind = "retention", Fingerprint = fingerprint, CompletedAt = now, CountsJson = JsonSerializer.Serialize(counts) };
        db.PrivacyJobs.Add(job); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return job.Contract();
    }
}
