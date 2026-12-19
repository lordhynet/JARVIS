using Jarvis.Contracts;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Workflows;
using Jarvis.Orchestrator.Recordings;
using System.Text.Json;

namespace Jarvis.Orchestrator.Runtime;

// In-memory mode shares one boundary across its three stores; PostgreSQL uses the control-row lock.
public sealed class MemoryPrivacyBoundary
{
    public object Sync { get; } = new();
    internal SemaphoreSlim RecordingIo { get; } = new(1, 1);
    internal IDisposable EnterRecordingIo(CancellationToken ct) { RecordingIo.Wait(ct); return new RecordingIoLease(RecordingIo); }
    private sealed class RecordingIoLease(SemaphoreSlim gate) : IDisposable { public void Dispose() => gate.Release(); }
    public PrivacyStatus Status { get; set; } = new(0, 1, false, null, null);
    public string? ErasureKeyFingerprint { get; set; }
    public Dictionary<Guid, PrivacyJob> Jobs { get; } = [];
    public Dictionary<Guid, DeviceGrant> DeviceGrants { get; internal set; } = [];
    internal Dictionary<(string Owner, Guid Id), ForgeProgramme> ForgeProgrammes { get; } = [];
    internal Dictionary<(string Owner, Guid Id), LabNotebook> LabNotebooks { get; } = [];
    internal Dictionary<(string Owner, Guid Id), LabMutationReceipt> LabReceipts { get; } = [];
    internal Dictionary<(string Owner, string Key), LabSourceRecord> LabSources { get; } = [];
    internal Dictionary<(string Owner, string Key, int Sequence), LabSourceTermsRecord> LabSourceTerms { get; } = [];
    internal Dictionary<(string Owner, string Key, int Sequence), LabSourceChangeRecord> LabSourceChanges { get; } = [];
    internal Dictionary<(string Owner, string Key, int Sequence), LabSourceVersionRecord> LabSourceVersions { get; } = [];
    internal Dictionary<(string Owner, Guid Id), LabIngestionRequestRecord> LabIngestionRequests { get; } = [];
    internal Dictionary<(string Owner, Guid Id), LabDerivationRequestRecord> LabDerivationRequests { get; } = [];
    internal Dictionary<(string Owner, Guid Request, string Check), LabValidationRecord> LabValidationRecords { get; } = [];
    internal Dictionary<(string Owner, Guid Id), LabDerivedItemRecord> LabDerivedItems { get; } = [];
    internal Dictionary<(string Owner, Guid Id), LabAskRequestRecord> LabAskRequests { get; } = [];
    internal Dictionary<(string Owner, Guid Id), LabOverlayRecord> LabNotebookOverlays { get; } = [];
    internal Dictionary<(string Owner, Guid Id), LabOverlayDecisionRecord> LabOverlayDecisions { get; } = [];
    internal Dictionary<(string Owner, int Revision), LabPlanRevisionRecord> LabPlanRevisions { get; } = [];
    internal Dictionary<(string Owner, Guid Id), LabSourceNoteRecord> LabSourceNotes { get; } = [];
    internal Dictionary<(string Owner, Guid Request), LabDiagnosticRecord> LabDiagnostics { get; } = [];
    internal Dictionary<(string Owner, Guid Id), InterviewRecord> InterviewRecords { get; } = [];
    internal Dictionary<(string Owner, Guid Id), InterviewQuestion> InterviewQuestions { get; } = [];
    internal Dictionary<(string Owner, Guid Id), JobApplication> JobApplications { get; } = [];
    internal Dictionary<(string Owner, Guid Id), HouseholdRoutine> HouseholdRoutines { get; } = [];
    internal Dictionary<(string Owner, Guid Id), Recipe> Recipes { get; } = [];
    internal Dictionary<(string Owner, Guid Id), WorkShift> WorkShifts { get; } = [];
    internal Dictionary<(string Owner, Guid Id), Jarvis.Orchestrator.Mail.MailAccountRecord> MailAccounts { get; } = [];
    internal Dictionary<string, StoredWorkoutPreferences> WorkoutPreferences { get; } = [];
    internal Dictionary<(string Owner, Guid Id), WorkoutEntry> WorkoutEntries { get; } = [];
    internal Dictionary<string, LabSourcePinRecord> LabSourcePins { get; } = [];
    internal List<Jarvis.Orchestrator.Forge.ForgeProtectedRecord> ForgeProtectedRecords { get; } = [];
    public Jarvis.Orchestrator.Travel.TravelState Travel { get; internal set; } = new();
    public Jarvis.Orchestrator.Recordings.RecordingState Recordings { get; internal set; } = new();
    internal Dictionary<Guid, DeviceCommand> DeviceCommands { get; } = [];
    internal Dictionary<Guid, List<DeviceReceiptView>> DeviceReceipts { get; } = [];
    public Task<T> Run<T>(Func<Task<T>> operation)
    {
        lock (Sync) { PrivacyContext.RequireWrite(Status); return Task.FromResult(operation().GetAwaiter().GetResult()); }
    }
}
public sealed class GuardedMemoryRuntime(InMemoryRuntimeStore inner, MemoryPrivacyBoundary boundary) : IRuntimeStore
{
    public Task<LearningDuePage> ReadDueLearningPageAsync(DateTimeOffset cutoff, int size = 50, LearningDueCursor? after = null, CancellationToken ct = default) =>
        boundary.Run(() => inner.ReadAsync(s => LearningReadProjection.Page(s, cutoff, size, after, boundary.Status.Epoch), ct));
    public Task<UsageReservation> SettleUsageAsync(Guid id, decimal actual, int input, int output, CancellationToken ct = default,
        DateTimeOffset? completedAt = null)
    {
        lock (boundary.Sync) return inner.UpdateAsync(s => UsageAccounting.Settle(s, id, actual, input, output, completedAt), ct);
    }
    public Task<T> ReadAsync<T>(Func<RuntimeState,T> read, CancellationToken ct = default) => boundary.Run(() => inner.ReadAsync(read, ct));
    public Task<bool> ReadPaidAiPausedAsync(CancellationToken ct = default) => boundary.Run(() => inner.ReadPaidAiPausedAsync(ct));
    public Task<T> UpdateAsync<T>(Func<RuntimeState,T> update, CancellationToken ct = default) => boundary.Run(() => inner.UpdateAsync(update, ct));
    public Task<T> UpdateWithGeneratedQuestionsAsync<T>(Jarvis.Orchestrator.Training.GeneratedQuestionScope scope,
        Func<RuntimeState, Jarvis.Orchestrator.Training.GeneratedQuestionUnit, T> update, CancellationToken ct = default) =>
        boundary.Run(() => inner.UpdateWithGeneratedQuestionsAsync(scope, update, ct));
}
public sealed class GuardedMemorySessions(InMemorySessionStore inner, MemoryPrivacyBoundary boundary) : ISessionStore
{
    public Task<ConversationSession> AddAsync(ConversationSession value, CancellationToken ct = default) => boundary.Run(() => inner.AddAsync(value, ct));
    public Task<ConversationSession?> GetAsync(Guid id, CancellationToken ct = default) => boundary.Run(() => inner.GetAsync(id, ct));
    public Task<IReadOnlyList<ConversationSession>> ListAsync(CancellationToken ct = default) => boundary.Run(() => inner.ListAsync(ct));
    public Task<ConversationSession?> UpdateAsync(Guid id, Func<ConversationSession,ConversationSession> update, CancellationToken ct = default) => boundary.Run(() => inner.UpdateAsync(id, update, ct));
    public Task<ConversationSession?> AppendCheckpointAsync(Guid id, Func<ConversationSession,SessionCheckpoint> create, DateTimeOffset now, CancellationToken ct = default) => boundary.Run(() => inner.AppendCheckpointAsync(id, create, now, ct));
}
public sealed class GuardedMemoryWorkflows(InMemoryWorkflowStore inner, MemoryPrivacyBoundary boundary) : IWorkflowStore
{
    public Task<WorkflowRun> AddAsync(WorkflowRun value, CancellationToken ct = default) => boundary.Run(() => inner.AddAsync(value, ct));
    public Task<WorkflowRun?> GetAsync(Guid id, CancellationToken ct = default) => boundary.Run(() => inner.GetAsync(id, ct));
    public Task<IReadOnlyList<WorkflowRun>> ListAsync(CancellationToken ct = default) => boundary.Run(() => inner.ListAsync(ct));
    public Task<IReadOnlyList<WorkflowEvent>> EventsAsync(Guid id, int revision, CancellationToken ct = default) => boundary.Run(() => inner.EventsAsync(id, revision, ct));
    public Task<WorkflowRun?> ClaimAsync(DateTimeOffset now, Func<WorkflowRun,WorkflowRun> claim, CancellationToken ct = default) => boundary.Run(() => inner.ClaimAsync(now, claim, ct));
    public Task<WorkflowRun?> UpdateAsync(Guid id, Func<WorkflowRun,WorkflowRun> update, CancellationToken ct = default) => boundary.Run(() => inner.UpdateAsync(id, update, ct));
}
public sealed class InMemoryDeviceGrantStore(MemoryPrivacyBoundary boundary) : IDeviceGrantStore
{
    internal void Clear() => boundary.DeviceGrants.Clear();
    internal int PruneCore(DateTimeOffset now)
    {
        var expired = boundary.DeviceGrants.Values.Where(x => x.CanPrune(now)).Select(x => x.Id).ToArray();
        foreach (var id in expired) boundary.DeviceGrants.Remove(id);
        return expired.Length;
    }
    public Task<DeviceGrant> AddAsync(DeviceGrant grant, CancellationToken ct = default) => boundary.Run(() =>
        Task.FromResult(Add(boundary.DeviceGrants, grant)));
    internal static DeviceGrant Add(Dictionary<Guid, DeviceGrant> grants, DeviceGrant grant)
    {
        if (grants.TryGetValue(grant.Id, out var existing)) return existing.RequireSameRequest(grant);
        grants.Add(grant.Id, grant);
        return grant;
    }
    public Task<DeviceGrant?> GetAsync(Guid id, CancellationToken ct = default) => boundary.Run(() => Task.FromResult(boundary.DeviceGrants.GetValueOrDefault(id)));
    public Task<IReadOnlyList<DeviceGrant>> ListAsync(string? deviceId = null, CancellationToken ct = default) => boundary.Run(() =>
        Task.FromResult<IReadOnlyList<DeviceGrant>>(boundary.DeviceGrants.Values.Where(x => deviceId is null || x.DeviceId == deviceId)
            .OrderBy(x => x.DeviceId).ThenBy(x => x.CapabilityId).ToArray()));
    public Task<DeviceGrant?> FindActiveAsync(string deviceId, string capabilityId, string capabilityVersion, string credentialHash, DateTimeOffset now, CancellationToken ct = default) => boundary.Run(() =>
        Task.FromResult(boundary.DeviceGrants.Values.Where(x => x.DeviceId == deviceId && x.CapabilityId == capabilityId &&
            x.CapabilityVersion == capabilityVersion && x.CredentialHash == credentialHash && x.RevokedAt is null &&
            x.ExpiresAt > now && x.GrantedBy != null && x.Reason != null)
            .OrderByDescending(x => x.GrantedAt).FirstOrDefault()));
    public Task<bool> RevokeAsync(Guid id, DateTimeOffset now, CancellationToken ct = default) => boundary.Run(() =>
    {
        if (!boundary.DeviceGrants.TryGetValue(id, out var grant) || grant.RevokedAt is not null) return Task.FromResult(false);
        boundary.DeviceGrants[id] = grant with { RevokedAt = now }; return Task.FromResult(true);
    });
    public Task<int> RevokeForDeviceAsync(string deviceId, DateTimeOffset now, CancellationToken ct = default) => boundary.Run(() =>
        Task.FromResult(RevokeForDevice(boundary.DeviceGrants, deviceId, now)));
    internal static int RevokeForDevice(Dictionary<Guid, DeviceGrant> grants, string deviceId, DateTimeOffset now)
    {
        var active = grants.Values.Where(x => x.DeviceId == deviceId && x.RevokedAt is null).ToArray();
        foreach (var grant in active) grants[grant.Id] = grant with { RevokedAt = now };
        return active.Length;
    }
    public Task<int> PruneAsync(DateTimeOffset now, CancellationToken ct = default) => boundary.Run(() =>
        Task.FromResult(PruneCore(now)));
}
public sealed class InMemoryDeviceCommandStore(MemoryPrivacyBoundary boundary) : IDeviceCommandReader
{
    public Task<IReadOnlyList<DeviceCommand>> ListForReviewAsync(DateTimeOffset now, CancellationToken ct = default) => boundary.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<DeviceCommand>>(boundary.DeviceCommands.Values
            .OrderByDescending(x => x.Status == DeviceCommandStatus.AwaitingConfirmation && x.ExpiresAt > now)
            .ThenByDescending(x => x.CreatedAt).ThenBy(x => x.Id).Take(IDeviceCommandReader.ReviewLimit).ToArray());
    });

    public Task<DeviceCommand?> GetAsync(Guid id, CancellationToken ct = default) => boundary.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(boundary.DeviceCommands.GetValueOrDefault(id));
    });
}

public sealed class InMemoryDeviceReceiptStore(MemoryPrivacyBoundary boundary) : IDeviceReceiptReader
{
    public Task<IReadOnlyList<DeviceReceiptView>> ListAsync(Guid commandId, CancellationToken ct = default) => boundary.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<DeviceReceiptView>>(boundary.DeviceReceipts.GetValueOrDefault(commandId)?.ToArray() ?? []);
    });
}

public sealed class InMemoryPrivacyStore(InMemoryRuntimeStore runtime, InMemorySessionStore sessions, InMemoryWorkflowStore workflows,
    MemoryPrivacyBoundary boundary, InMemoryDeviceGrantStore deviceGrants, IRecordingAudioFiles? recordingFiles = null,
    IProtectedRecordProtector? protectedRecords = null, Jarvis.Orchestrator.Lab.LabSourcePinChallenges? pinChallenges = null,
    Jarvis.Orchestrator.Mail.MailErasure? mail = null) : IPrivacyStore
{
    private RuntimeState State() => runtime.ReadAsync(x => x).GetAwaiter().GetResult();
    private List<ConversationSession> Sessions() => sessions.ListAsync().GetAwaiter().GetResult().ToList();
    public Task<PrivacyStatus> StatusAsync(CancellationToken ct = default) { lock(boundary.Sync) return Task.FromResult(boundary.Status); }
    public Task<CoreDataExport> ExportAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        lock(boundary.Sync)
        {
            RequireEpoch(); var snapshot = workflows.PrivacySnapshot();
            var protectedExport = Jarvis.Orchestrator.Forge.ForgeProtectedJson.ExportRevisions(protectedRecords, boundary.ForgeProtectedRecords, boundary.Status.Epoch, ct);
            return Task.FromResult(PrivacyData.Export(boundary.Status, State(), Sessions(), snapshot.Runs, snapshot.Events, boundary.Jobs.Values.ToList(), now) with {
                TravelRoutes = boundary.Travel.Routes.Values.ToArray(), TravelLineStates = boundary.Travel.Lines.Values.ToArray(), InterviewRecordings = boundary.Recordings.Sessions.Values.Select(r => r.View).ToArray(),
                ForgeProgrammes = boundary.ForgeProgrammes.Count == 0 ? null : boundary.ForgeProgrammes.Values.OrderBy(x => x.Id).ToArray(),
                LabNotebooks = boundary.LabNotebooks.Count == 0 ? null : boundary.LabNotebooks.Values.OrderBy(x => x.Id).ToArray(),
                LabSources = boundary.LabSources.Count == 0 ? null : boundary.LabSources.Values.OrderBy(x => x.OwnerScope, StringComparer.Ordinal).ThenBy(x => x.Key, StringComparer.Ordinal).ToArray(),
                LabSourceTerms = boundary.LabSourceTerms.Count == 0 ? null : boundary.LabSourceTerms.Values.OrderBy(x => x.OwnerScope, StringComparer.Ordinal).ThenBy(x => x.Key, StringComparer.Ordinal).ThenBy(x => x.Sequence).ToArray(),
                LabSourceChanges = boundary.LabSourceChanges.Count == 0 ? null : boundary.LabSourceChanges.Values.OrderBy(x => x.OwnerScope, StringComparer.Ordinal).ThenBy(x => x.Key, StringComparer.Ordinal).ThenBy(x => x.Sequence).ToArray(),
                // ADR 0047: manifests only; stored text is never exported.
                LabSourceVersions = boundary.LabSourceVersions.Count == 0 ? null : boundary.LabSourceVersions.Values.OrderBy(x => x.OwnerScope, StringComparer.Ordinal).ThenBy(x => x.SourceKey, StringComparer.Ordinal).ThenBy(x => x.Sequence).Select(x => x with { Text = null }).ToArray(),
                LabIngestionRequests = boundary.LabIngestionRequests.Count == 0 ? null : boundary.LabIngestionRequests.Values.OrderBy(x => x.StartedAt).ThenBy(x => x.RequestId).ToArray(),
                LabDerivationRequests = boundary.LabDerivationRequests.Count == 0 ? null : boundary.LabDerivationRequests.Values.OrderBy(x => x.StartedAt).ThenBy(x => x.RequestId).ToArray(),
                LabValidationRecords = boundary.LabValidationRecords.Count == 0 ? null : boundary.LabValidationRecords.Values.OrderBy(x => x.RequestId).ThenBy(x => x.Check, StringComparer.Ordinal).ToArray(),
                LabDerivedItems = boundary.LabDerivedItems.Count == 0 ? null : boundary.LabDerivedItems.Values.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToArray(),
                LabAskRequests = boundary.LabAskRequests.Count == 0 ? null : boundary.LabAskRequests.Values.OrderBy(x => x.StartedAt).ThenBy(x => x.RequestId).ToArray(),
                LabNotebookOverlays = boundary.LabNotebookOverlays.Count == 0 ? null : boundary.LabNotebookOverlays.Values.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToArray(),
                LabOverlayDecisions = boundary.LabOverlayDecisions.Count == 0 ? null : boundary.LabOverlayDecisions.Values.OrderBy(x => x.At).ThenBy(x => x.OperationId).ToArray(),
                LabPlanRevisions = boundary.LabPlanRevisions.Count == 0 ? null : boundary.LabPlanRevisions.Values.OrderBy(x => x.OwnerScope, StringComparer.Ordinal).ThenBy(x => x.Revision).ToArray(),
                LabSourceNotes = boundary.LabSourceNotes.Count == 0 ? null : boundary.LabSourceNotes.Values.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToArray(),
                LabDiagnostics = boundary.LabDiagnostics.Count == 0 ? null : boundary.LabDiagnostics.Values.OrderBy(x => x.At).ThenBy(x => x.RequestId).ToArray(),
                InterviewRecords = boundary.InterviewRecords.Count == 0 ? null : boundary.InterviewRecords.Values.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToArray(),
                InterviewQuestions = boundary.InterviewQuestions.Count == 0 ? null : boundary.InterviewQuestions.Values.OrderBy(x => x.RecordId).ThenBy(x => x.Position).ThenBy(x => x.Id).ToArray(),
                JobApplications = boundary.JobApplications.Count == 0 ? null : boundary.JobApplications.Values.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToArray(),
                HouseholdRoutines = boundary.HouseholdRoutines.Values.All(x => x.DeletedAt is not null) ? null
                    : boundary.HouseholdRoutines.Values.Where(x => x.DeletedAt is null).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToArray(),
                Recipes = boundary.Recipes.Values.All(x => x.DeletedAt is not null) ? null
                    : boundary.Recipes.Values.Where(x => x.DeletedAt is null).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToArray(),
                WorkShifts = boundary.WorkShifts.Values.All(x => x.DeletedAt is not null) ? null
                    : boundary.WorkShifts.Values.Where(x => x.DeletedAt is null).OrderBy(x => x.StartsAt).ThenBy(x => x.Id).ToArray(),
                WorkoutPreferences = boundary.WorkoutPreferences.Count == 0 ? null : boundary.WorkoutPreferences.Values.OrderBy(x => x.OwnerScope, StringComparer.Ordinal).ToArray(),
                WorkoutEntries = boundary.WorkoutEntries.Values.All(x => x.DeletedAt is not null) ? null
                    : boundary.WorkoutEntries.Values.Where(x => x.DeletedAt is null).OrderBy(x => x.Date).ThenBy(x => x.Id).ToArray(),
                // ADR 0094 §3: account metadata only; the token is never exported.
                MailAccounts = boundary.MailAccounts.Count == 0 ? null
                    : boundary.MailAccounts.Values.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Select(Jarvis.Orchestrator.Mail.MailAccounts.Export).ToArray(),
                ForgeProtectedRecords = protectedExport,
                ExportSensitivity = protectedExport is null ? null : ForgeProtectedRevisionExport.Sensitivity,
                ExportStorageAdvice = protectedExport is null ? null : ForgeProtectedRevisionExport.StorageAdvice });
        }
    }
    public Task<IReadOnlyList<PrivacyJob>> JobsAsync(CancellationToken ct = default)
    { lock(boundary.Sync) { RequireEpoch(); return Task.FromResult<IReadOnlyList<PrivacyJob>>(boundary.Jobs.Values.OrderByDescending(x => x.CompletedAt).Take(100).ToList()); } }
    private void RequireEpoch() => Guard.Require(PrivacyContext.Epoch is null || PrivacyContext.Epoch == boundary.Status.Epoch, 409, "This request predates data erasure. Reconnect before continuing.");
    public Task<RetentionPreview> PreviewAsync(RetentionPolicy policy, DateTimeOffset asOf, CancellationToken ct = default)
    {
        lock (boundary.Sync)
        {
            RequireEpoch(); PrivacyData.Validate(policy);
            var commands = PrunableCommands(policy, asOf).ToArray();
            var counts = PrivacyData.Counts(State(), Sessions(), workflows.PrivacySnapshot().Runs, policy, asOf) with
            {
                DeviceCommands = commands.Length,
                DeviceReceipts = commands.Sum(id => boundary.DeviceReceipts.GetValueOrDefault(id)?.Count ?? 0)
            };
            counts = RecordingRetention.Counts(boundary.Recordings, counts, asOf);
            return Task.FromResult(new RetentionPreview(asOf, PrivacyData.PolicyHash(policy), policy, counts));
        }
    }

    private IEnumerable<Guid> PrunableCommands(RetentionPolicy policy, DateTimeOffset asOf)
    {
        var cutoff = asOf.AddDays(-policy.ArtifactDays);
        return boundary.DeviceCommands.Values.Where(x => x.ExpiresAt <= asOf && x.CreatedAt < cutoff).Select(x => x.Id);
    }
    public Task<PrivacyStatus> EraseAsync(EraseCoreRequest request, string fingerprint, DateTimeOffset now, CancellationToken ct = default)
    {
        using var recordingIo = boundary.EnterRecordingIo(ct);
        lock(boundary.Sync)
        {
            Guard.Require(request.RequestId != Guid.Empty && request.Confirmation == PrivacyData.ErasePhrase, 400, "Type the exact erasure confirmation and supply a request ID.");
            Guard.Require(fingerprint is { Length: 64 }, 401, "Authenticated key identity is required for erasure.");
            if (boundary.Status.Erased && boundary.Status.ErasureRequestId == request.RequestId) return Task.FromResult(boundary.Status);
            RequireEpoch(); Guard.Require(!boundary.Status.Erased && boundary.Status.Revision == request.ExpectedRevision, 409, "Privacy state changed. Reload before erasing.");
            var state = State(); var snapshot = workflows.PrivacySnapshot();
            var counts = new PrivacyCounts(Sessions().Count, state.TrainingAttempts.Values.Count(x => x.DeletedAt is null), state.CoachingAttempts.Values.Count(x => x.DeletedAt is null),
                state.VoiceTurns.Count, state.ProviderResults.Count, snapshot.Runs.Count(x => x.DeletedAt is null), state.AgentRuns.Values.Count(x => x.DeletedAt is null));
            var removed = counts with
            {
                DeviceGrants = boundary.DeviceGrants.Count, DeviceCommands = boundary.DeviceCommands.Count,
                DeviceReceipts = boundary.DeviceReceipts.Values.Sum(x => x.Count), ContextMemories = state.ContextMemories.Count,
                ForgeProgrammes = boundary.ForgeProgrammes.Count, CreationReceipts = state.CreationReceipts.Count, LabNotebooks = boundary.LabNotebooks.Count,
                LabSources = boundary.LabSources.Count, LabSourceVersions = boundary.LabSourceVersions.Count
            };
            removed = RecordingRetention.Counts(boundary.Recordings, removed);
            recordingFiles?.EraseAsync(ct).GetAwaiter().GetResult();
            // ADR 0094 §3: read the Gmail sign-ins to revoke before deleting them; revocation starts only once the erasure is done.
            var mailHandoff = mail?.Collect(boundary.MailAccounts.Values, boundary.Status.Epoch) ?? Jarvis.Orchestrator.Mail.MailErasureHandoff.None;
            runtime.ReplacePrivacyData(PrivacyData.EmptyAfterErase(state)); runtime.EraseGeneratedQuestions(); sessions.ReplacePrivacyData([]); workflows.ReplacePrivacyData([], []); boundary.Jobs.Clear(); deviceGrants.Clear();
            boundary.DeviceCommands.Clear();
            boundary.DeviceReceipts.Clear();
            boundary.Travel = new();
            boundary.Recordings = new();
            boundary.ForgeProgrammes.Clear();
            boundary.LabNotebooks.Clear();
            boundary.LabReceipts.Clear();
            boundary.LabSources.Clear();
            boundary.LabSourceTerms.Clear();
            boundary.LabSourceChanges.Clear();
            boundary.LabSourceVersions.Clear();
            boundary.LabIngestionRequests.Clear();
            boundary.LabDerivationRequests.Clear();
            boundary.LabValidationRecords.Clear();
            boundary.LabDerivedItems.Clear();
            boundary.LabAskRequests.Clear();
            boundary.LabNotebookOverlays.Clear();
            boundary.LabOverlayDecisions.Clear();
            boundary.LabPlanRevisions.Clear();
            boundary.LabSourceNotes.Clear();
            boundary.LabDiagnostics.Clear();
            boundary.InterviewRecords.Clear();
            boundary.InterviewQuestions.Clear();
            boundary.JobApplications.Clear();   // ADR 0057: applications are owner data
            boundary.HouseholdRoutines.Clear(); // ADR 0086: routines are owner data
            boundary.Recipes.Clear();           // ADR 0089: recipes are owner data
            boundary.WorkShifts.Clear();        // ADR 0091: shifts are owner data
            boundary.WorkoutPreferences.Clear(); // ADR 0091: so are training preferences
            boundary.WorkoutEntries.Clear();     // and what the owner said about training
            boundary.MailAccounts.Clear();       // ADR 0094: Gmail accounts and their protected sign-ins
            boundary.LabSourcePins.Clear();   // ADR 0046: erasure removes the PIN; phone approvals stay off until it is set again
            pinChallenges?.ClearAll();        // and any challenge, with its issue history, held in memory
            boundary.ForgeProtectedRecords.Clear();
            boundary.Status = new(boundary.Status.Epoch + 1, boundary.Status.Revision + 1, true, now, request.RequestId); boundary.ErasureKeyFingerprint = fingerprint;
            boundary.Jobs[request.RequestId] = new(request.RequestId, "erasure", PrivacyData.Hash("erasure:" + boundary.Status.Epoch), now, removed);
            mail?.AfterCommit(request.RequestId, mailHandoff);   // never waits on Google
            return Task.FromResult(boundary.Status);
        }
    }
    public Task<PrivacyStatus> ReopenAsync(ReopenCoreRequest request, string fingerprint, CancellationToken ct = default)
    {
        lock(boundary.Sync)
        {
            RequireEpoch(); Guard.Require(request.Confirmation == PrivacyData.ReopenPhrase, 400, "Type the exact reopen confirmation.");
            Guard.Require(boundary.Status.Erased && request.ExpectedRevision == boundary.Status.Revision, 409, "Core is not awaiting reopen or its state changed.");
            Guard.Require(fingerprint.Length == 64 && fingerprint != boundary.ErasureKeyFingerprint, 409, "Rotate Jarvis.ApiKey in appsettings.json, reconnect with the new key, then reopen.");
            boundary.Status = boundary.Status with { Epoch = boundary.Status.Epoch + 1, Revision = boundary.Status.Revision + 1, Erased = false }; return Task.FromResult(boundary.Status);
        }
    }
    public Task<PrivacyJob> RetainAsync(ApplyRetentionRequest request, RetentionPolicy policy, DateTimeOffset now, CancellationToken ct = default)
    {
        request = request with { AsOf = request.AsOf.ToUniversalTime() };
        using var recordingIo = boundary.EnterRecordingIo(ct);
        lock(boundary.Sync)
        {
            PrivacyContext.RequireWrite(boundary.Status); PrivacyData.Validate(policy);
            Guard.Require(request.RequestId != Guid.Empty && request.Confirmation == PrivacyData.RetentionPhrase && request.PolicyFingerprint == PrivacyData.PolicyHash(policy), 400, "Retention confirmation or policy fingerprint is invalid.");
            var fingerprint = PrivacyData.Hash(request.PolicyFingerprint + ":" + request.AsOf.ToUniversalTime().ToString("O"));
            if (boundary.Jobs.TryGetValue(request.RequestId, out var prior)) { Guard.Require(prior.Kind == "retention" && prior.Fingerprint == fingerprint, 409, "Privacy job ID was reused for different input."); return Task.FromResult(prior); }
            Guard.Require(request.AsOf <= now && request.AsOf >= now.AddDays(-1), 400, "Retention preview is stale.");
            var state = State(); var list = Sessions(); var snapshot = workflows.PrivacySnapshot(); var selection = PrivacyData.Select(state, list, snapshot.Runs, policy, request.AsOf);
            var recordingState = JsonSerializer.Deserialize<RecordingState>(JsonSerializer.Serialize(boundary.Recordings))!;
            var recordingCounts = RecordingRetention.Counts(recordingState, selection.Counts, request.AsOf);
            RecordingRetention.ApplyAsync(recordingState, state, recordingFiles, request.AsOf, ct).GetAwaiter().GetResult();
            var storiesBefore = Jarvis.Orchestrator.Training.GeneratedPracticeTriggers.StoryVersions(state);
            var voice = PrivacyData.RetainRuntime(state, policy, request.AsOf, selection);
            var storyAffected = Jarvis.Orchestrator.Training.GeneratedPracticeTriggers.AffectedByStoryChanges(state, storiesBefore);
            var retiredGenerated = runtime.GeneratedQuestionsIn(selection.Sessions.Union(storyAffected).ToHashSet());
            Jarvis.Orchestrator.Training.GeneratedPracticeTriggers.PurgeRuntime(state, retiredGenerated, storyAffected.Except(selection.Sessions).ToHashSet(), request.AsOf);
            var kept = list.Where(x => !selection.Sessions.Contains(x.Id)).Select(session =>
            {
                if (state.RetiredSessions.Contains(session.Id)) return RecordedPracticePrivacy.Redact(session, request.AsOf);
                var messages = session.Messages ?? [];
                var retained = messages.Where(message => !voice.Contains(message.RequestId)).ToArray();
                return retained.Length == messages.Count ? session : session with { Messages = retained, VoiceSummary = null };
            }).ToList();
            var events = snapshot.Events;
            var runs = snapshot.Runs.Select(x => selection.Workflows.Contains(x.Id) ? PrivacyData.PurgeWorkflow(x, request.AsOf) : x).ToList();
            foreach (var run in runs.Where(x => selection.Workflows.Contains(x.Id))) events.Add(new(Guid.NewGuid(), run.Id, run.Revision, run.Status, run.UpdatedAt));
            runtime.ReplacePrivacyData(state); runtime.TombstoneGeneratedQuestions(retiredGenerated, request.AsOf); sessions.ReplacePrivacyData(kept); workflows.ReplacePrivacyData(runs, events);
            boundary.Recordings = recordingState;
            var prunedGrants = deviceGrants.PruneCore(request.AsOf);
            // ADR 0091 §1: 14 days after the shift ends. A shift an edit moved earlier is only hidden until its request can't be accepted (E406-1).
            foreach (var (key, shift) in boundary.WorkShifts.ToArray())
            {
                var stays = Jarvis.Orchestrator.Shifts.WorkShifts.Pruned(shift, request.AsOf - Jarvis.Orchestrator.Shifts.WorkShifts.Kept);
                if (stays is null) boundary.WorkShifts.Remove(key); else boundary.WorkShifts[key] = stays;
            }
            foreach (var key in boundary.WorkoutEntries.Where(p => p.Value.Date <= Jarvis.Orchestrator.Shifts.WorkoutLog.Cutoff(request.AsOf)).Select(p => p.Key).ToArray())
                boundary.WorkoutEntries.Remove(key);   // ADR 0091 §3: 14 days after the entry's date
            var prunedCommands = PrunableCommands(policy, request.AsOf).ToArray();
            var prunedReceipts = 0;
            foreach (var id in prunedCommands)
            {
                boundary.DeviceCommands.Remove(id);
                if (boundary.DeviceReceipts.Remove(id, out var receipts)) prunedReceipts += receipts.Count;
            }
            var removed = recordingCounts with { DeviceGrants = prunedGrants, DeviceCommands = prunedCommands.Length, DeviceReceipts = prunedReceipts };
            var job = new PrivacyJob(request.RequestId, "retention", fingerprint, now, removed); boundary.Jobs.Add(job.Id, job); return Task.FromResult(job);
        }
    }
}
