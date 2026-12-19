using Jarvis.Contracts;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Domains;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Household;

namespace Jarvis.Orchestrator.Runtime;

public interface ICoreTransaction
{
    // Use the supplied writes sequentially. Publish external notifications after commit.
    Task<T> ExecuteAsync<T>(Func<ICoreTransactionWrites, Task<T>> operation, CancellationToken ct = default);
}

public interface ICoreTransactionWrites
{
    const int DeviceCommandBatchSize = 16;
    RuntimeState Runtime { get; }
    Task<ForgeProgramme?> ReadForgeProgrammeAsync(string ownerScope, Guid id);
    Task<int> CountForgeProgrammesAsync(string ownerScope);
    // Every undeleted programme for an owner, read under this transaction (staged writes included). No permissive default.
    // Engineering Lab notebooks and their mutation receipts (ADR 0043), read and written under this transaction. No permissive
    // default: a writer without Lab storage refuses.
    Task<LabNotebook?> ReadLabNotebookAsync(string ownerScope, Guid id) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // Headers only (no canvas), live and deleted, with staged values applied. Counting and listing never load content.
    Task<IReadOnlyList<LabNotebookHeader>> ListLabNotebookHeadersAsync(string ownerScope) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // All retained Lab operation receipts for an owner (this transaction's included). Receipts are never pruned: each operation ID
    // stays bound to its original input, so storage is bounded by an admission cap instead.
    Task<int> CountLabReceiptsAsync(string ownerScope) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task SaveLabNotebookAsync(LabNotebook notebook) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<LabMutationReceipt?> ReadLabReceiptAsync(string ownerScope, Guid operationId) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task AddLabReceiptAsync(LabMutationReceipt receipt) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // The Lab source registry (ADR 0045), read and written under this transaction with staged values applied. No permissive
    // default. Terms checks and changes are append-only; a (owner, key, sequence) is written once.
    Task<IReadOnlyList<LabSourceRecord>> ListLabSourcesAsync(string ownerScope) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task SaveLabSourceAsync(LabSourceRecord source) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // The current terms check: the highest sequence for that source, or null.
    Task<LabSourceTermsRecord?> ReadCurrentLabSourceTermsAsync(string ownerScope, string key) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<int> CountLabSourceTermsAsync(string ownerScope, string key) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task AddLabSourceTermsAsync(LabSourceTermsRecord terms) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<int> CountLabSourceChangesAsync(string ownerScope, string key) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task AddLabSourceChangeAsync(LabSourceChangeRecord change) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // Stored source versions and fetch requests (ADR 0047). No permissive default. A version (owner, key, sequence) is written
    // once; the only later change is PurgeLabSourceTextAsync, which removes the text of that source's Stored versions.
    // The newest version for one page (any status), with staged values applied; null when the page was never fetched. Its Text is
    // never loaded (always null here): callers decide on Status, StoredMode, ContentHash and TextBytes.
    Task<LabSourceVersionRecord?> ReadNewestLabSourceVersionAsync(string ownerScope, string sourceKey, string urlHash) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<int> CountLabSourceVersionsAsync(string ownerScope, string sourceKey) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // The newest versions of one source, newest first, at most `take`. Manifests only: Text is never returned.
    Task<IReadOnlyList<LabSourceVersionRecord>> ListLabSourceVersionsAsync(string ownerScope, string sourceKey, int take) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // The owner's stored text in UTF-8 bytes, summed from TextBytes without loading any text.
    Task<long> SumLabSourceTextBytesAsync(string ownerScope) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task AddLabSourceVersionAsync(LabSourceVersionRecord version) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // Purges the text of every Stored version of one source (quarantined rows are left as they are). Returns how many were purged.
    Task<int> PurgeLabSourceTextAsync(string ownerScope, string sourceKey, DateTimeOffset at) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<LabIngestionRequestRecord?> ReadLabIngestionRequestAsync(string ownerScope, Guid requestId) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<int> CountLabIngestionRequestsAsync(string ownerScope) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // One tally per source that has any stored version or fetch request, counted from committed rows. Read-only reporting.
    Task<IReadOnlyList<LabSourceIngestionTally>> TallyLabIngestionAsync(string ownerScope) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task SaveLabIngestionRequestAsync(LabIngestionRequestRecord request) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // Derived lessons (ADR 0048). No permissive default. A request row is updated in place. Validation rows are written once per
    // (request, check). A derived item is added once; later changes must advance Revision by exactly one, and a stale save fails the
    // transaction. Withdrawal removes the content of a source's items that aren't already withdrawn.
    Task<LabDerivationRequestRecord?> ReadLabDerivationRequestAsync(string ownerScope, Guid requestId) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<int> CountLabDerivationRequestsAsync(string ownerScope) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task SaveLabDerivationRequestAsync(LabDerivationRequestRecord request) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task AddLabValidationRecordsAsync(IReadOnlyList<LabValidationRecord> records) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<IReadOnlyList<LabValidationRecord>> ListLabValidationRecordsAsync(string ownerScope, Guid requestId) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // Rows of every status. With a source key and version, only that version's items.
    Task<int> CountLabDerivedItemsAsync(string ownerScope, string? sourceKey = null, int? versionSequence = null) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task AddLabDerivedItemAsync(LabDerivedItemRecord item) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<LabDerivedItemRecord?> ReadLabDerivedItemAsync(string ownerScope, Guid id) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // Newest first, at most `take`, for one source.
    Task<IReadOnlyList<LabDerivedItemRecord>> ListLabDerivedItemsAsync(string ownerScope, string sourceKey, int take) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task SaveLabDerivedItemAsync(LabDerivedItemRecord item) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // With a version, only that version's items (a single-version purge); without, the whole source's (an exclusion).
    Task<int> WithdrawLabDerivedItemsAsync(string ownerScope, string sourceKey, DateTimeOffset at, int? versionSequence = null) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // ADR 0050: ask requests (upserted, content-free), AI notes (added at revision 1, changed by exactly one revision, deleted on
    // reject or with their notebook) and note decisions (written once). Counts include this transaction's writes.
    Task<LabAskRequestRecord?> ReadLabAskRequestAsync(string ownerScope, Guid requestId) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<int> CountLabAskRequestsAsync(string ownerScope) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task SaveLabAskRequestAsync(LabAskRequestRecord request) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task AddLabOverlayAsync(LabOverlayRecord overlay) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<LabOverlayRecord?> ReadLabOverlayAsync(string ownerScope, Guid id) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<IReadOnlyList<LabOverlayRecord>> ListLabOverlaysAsync(string ownerScope, Guid notebookId) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task SaveLabOverlayAsync(LabOverlayRecord overlay) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task DeleteLabOverlayAsync(string ownerScope, Guid id) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<int> DeleteLabOverlaysForNotebookAsync(string ownerScope, Guid notebookId) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<LabOverlayDecisionRecord?> ReadLabOverlayDecisionAsync(string ownerScope, Guid operationId) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task AddLabOverlayDecisionAsync(LabOverlayDecisionRecord decision) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // ADR 0054: owner notes on sources. Counts exclude soft-deleted notes; save adds or replaces by id (callers check revisions).
    Task<LabSourceNoteRecord?> ReadLabSourceNoteAsync(string ownerScope, Guid id) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<LabSourceNoteRecord?> ReadLabSourceNoteByRequestAsync(string ownerScope, Guid requestId) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<IReadOnlyList<LabSourceNoteRecord>> ListLabSourceNotesAsync(string ownerScope, string sourceKey) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<(int Owner, int Source)> CountLabSourceNotesAsync(string ownerScope, string sourceKey) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task SaveLabSourceNoteAsync(LabSourceNoteRecord note) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // ADR 0053 §3: Lab plan revisions, append-only per owner.
    Task<LabPlanRevisionRecord?> ReadLatestLabPlanRevisionAsync(string ownerScope) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<LabPlanRevisionRecord?> ReadLabPlanRevisionByRequestAsync(string ownerScope, Guid requestId) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<IReadOnlyList<LabPlanRevisionRecord>> ListLabPlanRevisionsAsync(string ownerScope, int limit) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // Adds the next revision (exactly latest + 1, request id unused) and drops the oldest beyond LabPlanLimits.Revisions.
    Task AddLabPlanRevisionAsync(LabPlanRevisionRecord revision) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // ADR 0056 §1: remembered interview records and their questions. Lists include soft-deleted rows (callers filter); counts are
    // of live records. A record's request id belongs to one record only.
    Task<InterviewRecord?> ReadInterviewRecordAsync(string ownerScope, Guid id) => throw new DomainException(503, "Interview storage is unavailable in this transaction.");
    Task<InterviewRecord?> ReadInterviewRecordByRequestAsync(string ownerScope, Guid requestId) => throw new DomainException(503, "Interview storage is unavailable in this transaction.");
    Task<IReadOnlyList<InterviewRecord>> ListInterviewRecordsAsync(string ownerScope) => throw new DomainException(503, "Interview storage is unavailable in this transaction.");
    Task SaveInterviewRecordAsync(InterviewRecord record) => throw new DomainException(503, "Interview storage is unavailable in this transaction.");
    Task<IReadOnlyList<InterviewQuestion>> ListInterviewQuestionsAsync(string ownerScope, Guid recordId) => throw new DomainException(503, "Interview storage is unavailable in this transaction.");
    Task SaveInterviewQuestionAsync(InterviewQuestion question) => throw new DomainException(503, "Interview storage is unavailable in this transaction.");
    // ADR 0057 §2: job applications. Lists include soft-deleted rows (callers filter); the cap counts live applications. A request id
    // belongs to one application only.
    Task<JobApplication?> ReadJobApplicationAsync(string ownerScope, Guid id) => throw new DomainException(503, "Application storage is unavailable in this transaction.");
    Task<JobApplication?> ReadJobApplicationByRequestAsync(string ownerScope, Guid requestId) => throw new DomainException(503, "Application storage is unavailable in this transaction.");
    Task<IReadOnlyList<JobApplication>> ListJobApplicationsAsync(string ownerScope) => throw new DomainException(503, "Application storage is unavailable in this transaction.");
    Task SaveJobApplicationAsync(JobApplication application) => throw new DomainException(503, "Application storage is unavailable in this transaction.");
    // ADR 0086 §7: household routines. Lists hold the live ones; the reads by id and by request id also find a deleted one, whose ids are
    // kept until erasure so its create request can never be used again. The cap counts live routines. A request id belongs to one routine only.
    Task<HouseholdRoutine?> ReadHouseholdRoutineAsync(string ownerScope, Guid id) => throw new DomainException(503, "Household storage is unavailable in this transaction.");
    Task<HouseholdRoutine?> ReadHouseholdRoutineByRequestAsync(string ownerScope, Guid requestId) => throw new DomainException(503, "Household storage is unavailable in this transaction.");
    Task<IReadOnlyList<HouseholdRoutine>> ListHouseholdRoutinesAsync(string ownerScope) => throw new DomainException(503, "Household storage is unavailable in this transaction.");
    Task SaveHouseholdRoutineAsync(HouseholdRoutine routine) => throw new DomainException(503, "Household storage is unavailable in this transaction.");
    // ADR 0089 §8: recipes, with the same rules as routines. A save returns the recipe as stored, with the owner's next change number: every
    // saved change raises that number by one, and it can't go down until erasure removes the rows.
    Task<Recipe?> ReadRecipeAsync(string ownerScope, Guid id) => throw new DomainException(503, "Recipe storage is unavailable in this transaction.");
    Task<Recipe?> ReadRecipeByRequestAsync(string ownerScope, Guid requestId) => throw new DomainException(503, "Recipe storage is unavailable in this transaction.");
    Task<IReadOnlyList<Recipe>> ListRecipesAsync(string ownerScope) => throw new DomainException(503, "Recipe storage is unavailable in this transaction.");
    Task<long> ReadRecipeChangeNumberAsync(string ownerScope) => throw new DomainException(503, "Recipe storage is unavailable in this transaction.");
    Task<Recipe> SaveRecipeAsync(Recipe recipe) => throw new DomainException(503, "Recipe storage is unavailable in this transaction.");
    // ADR 0091 §1: work shifts. A save checks ShiftStorage.RequireSavable at the given time; a prune removes every row of the owner's, deleted
    // or not, whose shift ended at or before the cutoff, and returns how many went.
    Task<WorkShift?> ReadShiftAsync(string ownerScope, Guid id) => throw new DomainException(503, "Shift storage is unavailable in this transaction.");
    Task<WorkShift?> ReadShiftByRequestAsync(string ownerScope, Guid requestId) => throw new DomainException(503, "Shift storage is unavailable in this transaction.");
    Task<IReadOnlyList<WorkShift>> ListShiftsAsync(string ownerScope) => throw new DomainException(503, "Shift storage is unavailable in this transaction.");
    Task SaveShiftAsync(WorkShift shift, DateTimeOffset at) => throw new DomainException(503, "Shift storage is unavailable in this transaction.");
    Task<int> PruneShiftsAsync(string ownerScope, DateTimeOffset endedBy) => throw new DomainException(503, "Shift storage is unavailable in this transaction.");
    // ADR 0094 §1: connected Gmail accounts. A save checks MailAccountStorage.RequireSavable (revision, one account per address, unique
    // label, at most three); a delete names the revision it was made from. No permissive default.
    Task<IReadOnlyList<Jarvis.Orchestrator.Mail.MailAccountRecord>> ListMailAccountsAsync(string ownerScope) => throw new DomainException(503, "Mail storage is unavailable in this transaction.");
    Task SaveMailAccountAsync(Jarvis.Orchestrator.Mail.MailAccountRecord account) => throw new DomainException(503, "Mail storage is unavailable in this transaction.");
    Task DeleteMailAccountAsync(string ownerScope, Guid id, int expectedRevision) => throw new DomainException(503, "Mail storage is unavailable in this transaction.");
    // ADR 0091 slice 2: the owner's training preferences, one record per owner. The service checks the revision.
    Task<StoredWorkoutPreferences?> ReadWorkoutPreferencesAsync(string ownerScope) => throw new DomainException(503, "Training preference storage is unavailable in this transaction.");
    Task SaveWorkoutPreferencesAsync(StoredWorkoutPreferences preferences) => throw new DomainException(503, "Training preference storage is unavailable in this transaction.");
    // ADR 0091 §3: what the owner said about training. A save checks WorkoutLog.RequireSavable; a prune removes every row, removed or not,
    // dated on or before the cutoff, and returns how many went.
    Task<WorkoutEntry?> ReadWorkoutEntryAsync(string ownerScope, Guid id) => throw new DomainException(503, "Training log storage is unavailable in this transaction.");
    Task<WorkoutEntry?> ReadWorkoutEntryByRequestAsync(string ownerScope, Guid requestId) => throw new DomainException(503, "Training log storage is unavailable in this transaction.");
    Task<IReadOnlyList<WorkoutEntry>> ListWorkoutEntriesAsync(string ownerScope) => throw new DomainException(503, "Training log storage is unavailable in this transaction.");
    Task SaveWorkoutEntryAsync(WorkoutEntry entry) => throw new DomainException(503, "Training log storage is unavailable in this transaction.");
    Task<int> PruneWorkoutEntriesAsync(string ownerScope, DateOnly datedBy) => throw new DomainException(503, "Training log storage is unavailable in this transaction.");
    // ADR 0053 §3: diagnostic receipts, one per owner and request; adding prunes the oldest beyond LabDiagnosticLimits.Kept.
    Task<LabDiagnosticRecord?> ReadLabDiagnosticAsync(string ownerScope, Guid requestId) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task AddLabDiagnosticAsync(LabDiagnosticRecord diagnostic) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // ADR 0049: published items. Counted across sources; listed per source (optionally one version) for quarantine; found by publish request or prompt hash.
    Task<int> CountPublishedLabItemsAsync(string ownerScope) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<IReadOnlyList<LabDerivedItemRecord>> ListPublishedLabItemsAsync(string ownerScope, string sourceKey, int? versionSequence = null) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<LabDerivedItemRecord?> FindLabItemByPublishRequestAsync(string ownerScope, Guid publishRequestId) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<bool> PublishedLabPromptExistsAsync(string ownerScope, string promptHash) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // ADR 0048: one stored version with its text, for a lesson request. The only read that returns stored text.
    Task<LabSourceVersionRecord?> ReadLabSourceVersionTextAsync(string ownerScope, string sourceKey, int sequence) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    // The Lab-sources PIN (ADR 0046): one record per owner, or none. No permissive default. Each save must advance Revision by
    // exactly one; a stale save fails the transaction, so a counted wrong PIN is never overwritten.
    Task<LabSourcePinRecord?> ReadLabSourcePinAsync(string ownerScope) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task SaveLabSourcePinAsync(LabSourcePinRecord pin) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task DeleteLabSourcePinAsync(string ownerScope) => throw new DomainException(503, "Lab storage is unavailable in this transaction.");
    Task<IReadOnlyList<ForgeProgramme>> ReadLiveForgeProgrammesAsync(string ownerScope) =>
        throw new DomainException(503, "Forge programmes cannot be read in this transaction.");
    Task SaveForgeProgrammeAsync(ForgeProgramme programme);
    Task<ForgeProtectedRecord?> ReadForgeProtectedRecordAsync(ForgeProtectedKind kind, string ownerScope, Guid programmeId, Guid id);
    Task<ForgeProtectedRecord?> ReadForgeProtectedRequestAsync(ForgeProtectedKind kind, string ownerScope, Guid programmeId, Guid requestId);
    Task AppendForgeProtectedRecordAsync(ForgeProtectedRecord record);
    Task<DomainResolved?> ReadActiveDomainAsync(string key) => Task.FromResult(DomainRegistryProjection.Active(Runtime.DomainRegistry, key));
    Task<SessionAudioState?> ReadAudioStateAsync(Guid sessionId);
    Task<ConversationSession?> UpdateSessionAsync(Guid sessionId, Func<ConversationSession, ConversationSession> update);
    Task<DeviceGrant> AddDeviceGrantAsync(DeviceGrant grant);
    Task<int> RevokeDeviceGrantsAsync(string deviceId, DateTimeOffset now);
    Task<DeviceGrant?> ReadDeviceGrantAsync(Guid id);
    Task<DeviceCommand?> ReadDeviceCommandAsync(Guid id);
    Task<DeviceCommand?> ReadDeviceDispatchAsync(string deviceId, string credentialHash, Guid requestId);
    Task<IReadOnlyList<DeviceCommand>> ReadPendingDeviceCommandsAsync(string deviceId, string credentialHash, DateTimeOffset now,
        DeviceCommand? after);
    Task SaveDeviceCommandAsync(DeviceCommand command);
    Task<IReadOnlyList<DeviceReceiptView>> ReadDeviceReceiptsAsync(Guid commandId);
    Task AddDeviceReceiptAsync(DeviceReceiptView receipt);
    Task<bool> HasHomeDispatchCapacityAsync(string deviceId, string entityId, DateTimeOffset since, int limit);
    // Tombstones every unpurged generated practice question in the given conversations inside this transaction and returns
    // their IDs so the caller purges runtime copies too. No permissive default: a writer without the table refuses.
    // Admits paid work inside this transaction with the shared reservation decision (UsageBudget.Reserve), under the composite
    // lock, so a programme/privacy/audio check and the reservation commit together. Policy and time are Core-held, never
    // caller-supplied. No permissive default: a writer without them refuses.
    Jarvis.Contracts.UsageReservation ReserveUsage(Jarvis.Orchestrator.Workflows.UsageReservationRequest request) =>
        throw new DomainException(503, "Paid work cannot be admitted in this transaction.");
    Task<IReadOnlySet<Guid>> TombstoneGeneratedQuestionsInAsync(IReadOnlySet<Guid> sessions, DateTimeOffset at) =>
        throw new DomainException(503, "Generated practice storage is unavailable in this transaction.");
}

public sealed class MemoryCoreTransaction(InMemoryRuntimeStore runtime, InMemorySessionStore sessions,
    MemoryPrivacyBoundary boundary, Jarvis.Orchestrator.Workflows.IBudgetPolicySource? policies = null, TimeProvider? clock = null) : ICoreTransaction
{
    public Task<T> ExecuteAsync<T>(Func<ICoreTransactionWrites, Task<T>> operation, CancellationToken ct = default) =>
        boundary.Run(async () =>
        {
            var state = await runtime.ReadAsync(x => x, ct);
            var writes = new Writes(state, runtime, sessions, boundary, policies, clock, ct);
            var result = await operation(writes);
            ct.ThrowIfCancellationRequested();
            runtime.ReplacePrivacyData(state);
            writes.Commit();
            return result;
        });

    private sealed class Writes(RuntimeState state, InMemoryRuntimeStore runtime, InMemorySessionStore sessions, MemoryPrivacyBoundary boundary,
        Jarvis.Orchestrator.Workflows.IBudgetPolicySource? policies, TimeProvider? clock, CancellationToken ct) : ICoreTransactionWrites
    {
        private readonly Dictionary<Guid, ConversationSession> stagedSessions = [];
        private readonly Dictionary<Guid, DateTimeOffset> stagedGeneratedTombstones = [];
        // Writes into this transaction's runtime state; Commit() persists it with everything else, or nothing on failure.
        public Jarvis.Contracts.UsageReservation ReserveUsage(Jarvis.Orchestrator.Workflows.UsageReservationRequest request)
        {
            Guard.Require(policies is not null && clock is not null, 503, "Paid work cannot be admitted in this transaction.");
            return Jarvis.Orchestrator.Workflows.UsageBudget.Reserve(state, request, policies.Read(state), clock.GetUtcNow());
        }
        public Task<IReadOnlySet<Guid>> TombstoneGeneratedQuestionsInAsync(IReadOnlySet<Guid> sessions, DateTimeOffset at)
        {
            var ids = runtime.GeneratedQuestionsIn(sessions);
            foreach (var id in ids) stagedGeneratedTombstones.TryAdd(id, at);
            return Task.FromResult(ids);
        }
        private readonly Dictionary<(string Owner, Guid Id), ForgeProgramme> stagedForge = [];
        private readonly Dictionary<(string Owner, Guid Id), LabNotebook> stagedLab = [];
        private readonly Dictionary<(string Owner, Guid Id), LabMutationReceipt> stagedLabReceipts = [];
        private readonly Dictionary<(string Owner, string Key), LabSourceRecord> stagedSources = [];
        private readonly Dictionary<(string Owner, string Key, int Sequence), LabSourceTermsRecord> stagedSourceTerms = [];
        private readonly Dictionary<(string Owner, string Key, int Sequence), LabSourceChangeRecord> stagedSourceChanges = [];
        public Task<IReadOnlyList<LabSourceRecord>> ListLabSourcesAsync(string ownerScope) => Task.FromResult<IReadOnlyList<LabSourceRecord>>(
            boundary.LabSources.Values.Where(x => !stagedSources.ContainsKey((x.OwnerScope, x.Key))).Concat(stagedSources.Values)
                .Where(x => x.OwnerScope == ownerScope).OrderBy(x => x.Key, StringComparer.Ordinal).ToList());
        public Task SaveLabSourceAsync(LabSourceRecord source)
        {
            // The same uniqueness the database enforces: one root per owner, compared case-insensitively.
            var clash = boundary.LabSources.Values.Where(x => !stagedSources.ContainsKey((x.OwnerScope, x.Key))).Concat(stagedSources.Values)
                .Any(x => x.OwnerScope == source.OwnerScope && x.Key != source.Key && x.NormalizedRoot == source.NormalizedRoot);
            Guard.Require(!clash, 409, "Another source already has that root.");
            stagedSources[(source.OwnerScope, source.Key)] = source;
            return Task.CompletedTask;
        }
        private IEnumerable<LabSourceTermsRecord> SourceTerms(string ownerScope, string key) =>
            boundary.LabSourceTerms.Values.Concat(stagedSourceTerms.Values).Where(x => x.OwnerScope == ownerScope && x.Key == key);
        public Task<LabSourceTermsRecord?> ReadCurrentLabSourceTermsAsync(string ownerScope, string key) =>
            Task.FromResult(SourceTerms(ownerScope, key).MaxBy(x => x.Sequence));
        public Task<int> CountLabSourceTermsAsync(string ownerScope, string key) => Task.FromResult(SourceTerms(ownerScope, key).Count());
        public Task AddLabSourceTermsAsync(LabSourceTermsRecord terms)
        {
            var id = (terms.OwnerScope, terms.Key, terms.Sequence);
            Guard.Require(!boundary.LabSourceTerms.ContainsKey(id) && stagedSourceTerms.TryAdd(id, terms), 409, "That terms check was already recorded.");
            return Task.CompletedTask;
        }
        // ADR 0047. Staged values (new versions and purged copies) sit over the committed ones under the same key.
        private readonly Dictionary<(string Owner, string Key, int Sequence), LabSourceVersionRecord> stagedVersions = [];
        private readonly Dictionary<(string Owner, Guid Id), LabIngestionRequestRecord> stagedRequests = [];
        private IEnumerable<LabSourceVersionRecord> Versions() =>
            boundary.LabSourceVersions.Where(p => !stagedVersions.ContainsKey(p.Key)).Select(p => p.Value).Concat(stagedVersions.Values);
        public Task<LabSourceVersionRecord?> ReadNewestLabSourceVersionAsync(string ownerScope, string sourceKey, string urlHash) =>
            Task.FromResult(Versions().Where(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey && x.UrlHash == urlHash).MaxBy(x => x.Sequence) is { } newest ? newest with { Text = null } : null);
        public Task<int> CountLabSourceVersionsAsync(string ownerScope, string sourceKey) =>
            Task.FromResult(Versions().Count(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey));
        public Task<IReadOnlyList<LabSourceVersionRecord>> ListLabSourceVersionsAsync(string ownerScope, string sourceKey, int take) =>
            Task.FromResult<IReadOnlyList<LabSourceVersionRecord>>(Versions().Where(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey)
                .OrderByDescending(x => x.Sequence).Take(Math.Max(0, take)).Select(x => x with { Text = null }).ToArray());
        public Task<long> SumLabSourceTextBytesAsync(string ownerScope) =>
            Task.FromResult(Versions().Where(x => x.OwnerScope == ownerScope).Sum(x => x.TextBytes));
        public Task AddLabSourceVersionAsync(LabSourceVersionRecord version)
        {
            var id = (version.OwnerScope, version.SourceKey, version.Sequence);
            Guard.Require(!boundary.LabSourceVersions.ContainsKey(id) && stagedVersions.TryAdd(id, version), 409, "That source version was already recorded.");
            return Task.CompletedTask;
        }
        public Task<int> PurgeLabSourceTextAsync(string ownerScope, string sourceKey, DateTimeOffset at)
        {
            var stored = Versions().Where(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey && x.Status == LabSourceVersionStatus.Stored).ToList();
            foreach (var version in stored)
                stagedVersions[(version.OwnerScope, version.SourceKey, version.Sequence)] =
                    version with { Text = null, TextBytes = 0, Status = LabSourceVersionStatus.Purged, TextPurgedAt = at };
            return Task.FromResult(stored.Count);
        }
        public Task<LabIngestionRequestRecord?> ReadLabIngestionRequestAsync(string ownerScope, Guid requestId) =>
            Task.FromResult(stagedRequests.GetValueOrDefault((ownerScope, requestId)) ?? boundary.LabIngestionRequests.GetValueOrDefault((ownerScope, requestId)));
        public Task<int> CountLabIngestionRequestsAsync(string ownerScope) => Task.FromResult(
            boundary.LabIngestionRequests.Where(p => !stagedRequests.ContainsKey(p.Key)).Select(p => p.Value).Concat(stagedRequests.Values).Count(x => x.OwnerScope == ownerScope));
        public Task SaveLabIngestionRequestAsync(LabIngestionRequestRecord request) { stagedRequests[(request.OwnerScope, request.RequestId)] = request; return Task.CompletedTask; }
        // ADR 0048. Staged values sit over the committed ones under the same key.
        private readonly Dictionary<(string Owner, Guid Id), LabDerivationRequestRecord> stagedDerivations = [];
        private readonly Dictionary<(string Owner, Guid Request, string Check), LabValidationRecord> stagedValidations = [];
        private readonly Dictionary<(string Owner, Guid Id), LabDerivedItemRecord> stagedDerived = [];
        private IEnumerable<LabDerivedItemRecord> DerivedItems() =>
            boundary.LabDerivedItems.Where(p => !stagedDerived.ContainsKey(p.Key)).Select(p => p.Value).Concat(stagedDerived.Values);
        public Task<LabDerivationRequestRecord?> ReadLabDerivationRequestAsync(string ownerScope, Guid requestId) =>
            Task.FromResult(stagedDerivations.GetValueOrDefault((ownerScope, requestId)) ?? boundary.LabDerivationRequests.GetValueOrDefault((ownerScope, requestId)));
        public Task<int> CountLabDerivationRequestsAsync(string ownerScope) => Task.FromResult(
            boundary.LabDerivationRequests.Where(p => !stagedDerivations.ContainsKey(p.Key)).Select(p => p.Value).Concat(stagedDerivations.Values).Count(x => x.OwnerScope == ownerScope));
        public Task SaveLabDerivationRequestAsync(LabDerivationRequestRecord request) { stagedDerivations[(request.OwnerScope, request.RequestId)] = request; return Task.CompletedTask; }
        public Task AddLabValidationRecordsAsync(IReadOnlyList<LabValidationRecord> records)
        {
            foreach (var record in records)
            {
                var id = (record.OwnerScope, record.RequestId, record.Check);
                Guard.Require(!boundary.LabValidationRecords.ContainsKey(id) && stagedValidations.TryAdd(id, record), 409, "That check was already recorded.");
            }
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<LabValidationRecord>> ListLabValidationRecordsAsync(string ownerScope, Guid requestId) =>
            Task.FromResult<IReadOnlyList<LabValidationRecord>>(boundary.LabValidationRecords.Values.Concat(stagedValidations.Values)
                .Where(x => x.OwnerScope == ownerScope && x.RequestId == requestId).OrderBy(x => x.Check, StringComparer.Ordinal).ToArray());
        public Task<int> CountLabDerivedItemsAsync(string ownerScope, string? sourceKey = null, int? versionSequence = null) =>
            Task.FromResult(DerivedItems().Count(x => x.OwnerScope == ownerScope && (sourceKey is null || x.SourceKey == sourceKey) &&
                (versionSequence is null || x.VersionSequence == versionSequence)));
        public Task AddLabDerivedItemAsync(LabDerivedItemRecord item)
        {
            var id = (item.OwnerScope, item.Id);
            Guard.Require(!boundary.LabDerivedItems.ContainsKey(id) && !stagedDerived.ContainsKey(id), 409, "That derived item was already recorded.");
            Guard.Require(item.Revision == 1 && !DerivedItems().Any(x => x.OwnerScope == item.OwnerScope && x.RequestId == item.RequestId), 409,
                "That request already stored its item.");
            RequirePublishingUnique(item);
            stagedDerived[id] = item; return Task.CompletedTask;
        }
        public Task<LabDerivedItemRecord?> ReadLabDerivedItemAsync(string ownerScope, Guid id) =>
            Task.FromResult(stagedDerived.GetValueOrDefault((ownerScope, id)) ?? boundary.LabDerivedItems.GetValueOrDefault((ownerScope, id)));
        public Task<IReadOnlyList<LabDerivedItemRecord>> ListLabDerivedItemsAsync(string ownerScope, string sourceKey, int take) =>
            Task.FromResult<IReadOnlyList<LabDerivedItemRecord>>(DerivedItems().Where(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey)
                .OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id).Take(Math.Max(0, take)).ToArray());
        public Task SaveLabDerivedItemAsync(LabDerivedItemRecord item)
        {
            var id = (item.OwnerScope, item.Id);
            var current = stagedDerived.GetValueOrDefault(id) ?? boundary.LabDerivedItems.GetValueOrDefault(id);
            Guard.Require(current is not null && item.Revision == current.Revision + 1, 409, "That lesson changed at the same time. Reload it.");
            RequirePublishingUnique(item);
            stagedDerived[id] = item; return Task.CompletedTask;
        }
        // The same uniqueness the database's filtered indexes enforce, on insert and update alike (LPST-L1).
        private void RequirePublishingUnique(LabDerivedItemRecord item)
        {
            Guard.Require(item.PromptHash is null || !DerivedItems().Any(x => x.OwnerScope == item.OwnerScope && x.Id != item.Id && x.PromptHash == item.PromptHash), 409,
                "That question is already in practice.");
            Guard.Require(item.PublishRequestId is null || !DerivedItems().Any(x => x.OwnerScope == item.OwnerScope && x.Id != item.Id && x.PublishRequestId == item.PublishRequestId), 409,
                "That publish request was already used.");
        }
        public Task<LabSourceVersionRecord?> ReadLabSourceVersionTextAsync(string ownerScope, string sourceKey, int sequence) =>
            Task.FromResult(Versions().SingleOrDefault(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey && x.Sequence == sequence));
        public Task<int> WithdrawLabDerivedItemsAsync(string ownerScope, string sourceKey, DateTimeOffset at, int? versionSequence = null)
        {
            var live = DerivedItems().Where(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey && x.Status != LabDerivedItemStatus.Withdrawn &&
                (versionSequence is null || x.VersionSequence == versionSequence)).ToList();
            foreach (var item in live)
                stagedDerived[(item.OwnerScope, item.Id)] = item with { Status = LabDerivedItemStatus.Withdrawn, Content = null, ContentBytes = 0, WithdrawnAt = at,
                    PromptHash = null, Revision = checked(item.Revision + 1) };
            return Task.FromResult(live.Count);
        }
        public Task<int> CountPublishedLabItemsAsync(string ownerScope) =>
            Task.FromResult(DerivedItems().Count(x => x.OwnerScope == ownerScope && x.Status == LabDerivedItemStatus.Published));
        public Task<IReadOnlyList<LabDerivedItemRecord>> ListPublishedLabItemsAsync(string ownerScope, string sourceKey, int? versionSequence = null) =>
            Task.FromResult<IReadOnlyList<LabDerivedItemRecord>>(DerivedItems().Where(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey &&
                x.Status == LabDerivedItemStatus.Published && (versionSequence is null || x.VersionSequence == versionSequence)).OrderBy(x => x.Id).ToArray());
        public Task<LabDerivedItemRecord?> FindLabItemByPublishRequestAsync(string ownerScope, Guid publishRequestId) =>
            Task.FromResult(DerivedItems().SingleOrDefault(x => x.OwnerScope == ownerScope && x.PublishRequestId == publishRequestId));
        public Task<bool> PublishedLabPromptExistsAsync(string ownerScope, string promptHash) =>
            Task.FromResult(DerivedItems().Any(x => x.OwnerScope == ownerScope && x.PromptHash == promptHash));
        // ADR 0050. A null staged overlay is a deletion.
        private readonly Dictionary<(string Owner, Guid Id), LabAskRequestRecord> stagedAsks = [];
        private readonly Dictionary<(string Owner, Guid Id), LabOverlayRecord?> stagedOverlays = [];
        private readonly Dictionary<(string Owner, Guid Id), LabOverlayDecisionRecord> stagedDecisions = [];
        private readonly Dictionary<(string Owner, int Revision), LabPlanRevisionRecord?> stagedPlans = [];
        private readonly Dictionary<(string Owner, Guid Id), LabSourceNoteRecord> stagedNotes = [];
        private readonly Dictionary<(string Owner, Guid Request), LabDiagnosticRecord?> stagedDiagnostics = [];
        private readonly Dictionary<(string Owner, Guid Id), InterviewRecord> stagedInterviews = [];
        private readonly Dictionary<(string Owner, Guid Id), InterviewQuestion> stagedInterviewQuestions = [];
        private readonly Dictionary<(string Owner, Guid Id), JobApplication> stagedApplications = [];
        private readonly Dictionary<(string Owner, Guid Id), HouseholdRoutine> stagedRoutines = [];
        private readonly Dictionary<(string Owner, Guid Id), Recipe> stagedRecipes = [];
        private readonly Dictionary<(string Owner, Guid Id), WorkShift?> stagedShifts = [];   // null: pruned
        private readonly Dictionary<(string Owner, Guid Id), Jarvis.Orchestrator.Mail.MailAccountRecord?> stagedMail = [];   // null: deleted
        private readonly Dictionary<string, StoredWorkoutPreferences> stagedWorkoutPreferences = [];
        private readonly Dictionary<(string Owner, Guid Id), WorkoutEntry?> stagedWorkoutEntries = [];   // null: pruned
        private IEnumerable<LabOverlayRecord> Overlays() =>
            boundary.LabNotebookOverlays.Where(p => !stagedOverlays.ContainsKey(p.Key)).Select(p => p.Value).Concat(stagedOverlays.Values.OfType<LabOverlayRecord>());
        public Task<LabAskRequestRecord?> ReadLabAskRequestAsync(string ownerScope, Guid requestId) =>
            Task.FromResult(stagedAsks.GetValueOrDefault((ownerScope, requestId)) ?? boundary.LabAskRequests.GetValueOrDefault((ownerScope, requestId)));
        public Task<int> CountLabAskRequestsAsync(string ownerScope) => Task.FromResult(
            boundary.LabAskRequests.Where(p => !stagedAsks.ContainsKey(p.Key)).Select(p => p.Value).Concat(stagedAsks.Values).Count(x => x.OwnerScope == ownerScope));
        public Task SaveLabAskRequestAsync(LabAskRequestRecord request) { stagedAsks[(request.OwnerScope, request.RequestId)] = request; return Task.CompletedTask; }
        public Task AddLabOverlayAsync(LabOverlayRecord overlay)
        {
            Guard.Require(overlay.Revision == 1 && overlay.Text.Length is > 0 and <= LabAskLimits.NoteMax, 409, "A new note starts at revision 1 with its text.");
            var id = (overlay.OwnerScope, overlay.Id);
            Guard.Require(!boundary.LabNotebookOverlays.ContainsKey(id) && !stagedOverlays.ContainsKey(id) &&
                !Overlays().Any(x => x.OwnerScope == overlay.OwnerScope && x.RequestId == overlay.RequestId), 409, "That request already stored its note.");
            stagedOverlays[id] = overlay; return Task.CompletedTask;
        }
        public Task<LabOverlayRecord?> ReadLabOverlayAsync(string ownerScope, Guid id) =>
            Task.FromResult(stagedOverlays.TryGetValue((ownerScope, id), out var staged) ? staged : boundary.LabNotebookOverlays.GetValueOrDefault((ownerScope, id)));
        public Task<IReadOnlyList<LabOverlayRecord>> ListLabOverlaysAsync(string ownerScope, Guid notebookId) =>
            Task.FromResult<IReadOnlyList<LabOverlayRecord>>(Overlays().Where(x => x.OwnerScope == ownerScope && x.NotebookId == notebookId)
                .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToArray());
        public async Task SaveLabOverlayAsync(LabOverlayRecord overlay)
        {
            var current = await ReadLabOverlayAsync(overlay.OwnerScope, overlay.Id);
            Guard.Require(current is not null && overlay.Revision == current.Revision + 1, 409, "That note changed at the same time. Reload it.");
            stagedOverlays[(overlay.OwnerScope, overlay.Id)] = overlay;
        }
        public async Task DeleteLabOverlayAsync(string ownerScope, Guid id)
        {
            Guard.Require(await ReadLabOverlayAsync(ownerScope, id) is not null, 404, "There's no note with that ID.");
            stagedOverlays[(ownerScope, id)] = null;
        }
        public Task<int> DeleteLabOverlaysForNotebookAsync(string ownerScope, Guid notebookId)
        {
            var gone = Overlays().Where(x => x.OwnerScope == ownerScope && x.NotebookId == notebookId).ToArray();
            foreach (var overlay in gone) stagedOverlays[(overlay.OwnerScope, overlay.Id)] = null;
            return Task.FromResult(gone.Length);
        }
        public Task<LabOverlayDecisionRecord?> ReadLabOverlayDecisionAsync(string ownerScope, Guid operationId) =>
            Task.FromResult(stagedDecisions.GetValueOrDefault((ownerScope, operationId)) ?? boundary.LabOverlayDecisions.GetValueOrDefault((ownerScope, operationId)));
        public Task AddLabOverlayDecisionAsync(LabOverlayDecisionRecord decision)
        {
            var id = (decision.OwnerScope, decision.OperationId);
            Guard.Require(!boundary.LabOverlayDecisions.ContainsKey(id) && stagedDecisions.TryAdd(id, decision), 409, "That decision was already recorded.");
            return Task.CompletedTask;
        }
        private IEnumerable<LabSourceNoteRecord> Notes(string ownerScope) =>
            boundary.LabSourceNotes.Where(p => !stagedNotes.ContainsKey(p.Key)).Select(p => p.Value).Concat(stagedNotes.Values).Where(x => x.OwnerScope == ownerScope);
        public Task<LabSourceNoteRecord?> ReadLabSourceNoteAsync(string ownerScope, Guid id) =>
            Task.FromResult(stagedNotes.GetValueOrDefault((ownerScope, id)) ?? boundary.LabSourceNotes.GetValueOrDefault((ownerScope, id)));
        public Task<LabSourceNoteRecord?> ReadLabSourceNoteByRequestAsync(string ownerScope, Guid requestId) =>
            Task.FromResult(Notes(ownerScope).FirstOrDefault(x => x.RequestId == requestId));
        public Task<IReadOnlyList<LabSourceNoteRecord>> ListLabSourceNotesAsync(string ownerScope, string sourceKey) =>
            Task.FromResult<IReadOnlyList<LabSourceNoteRecord>>(Notes(ownerScope).Where(x => x.SourceKey == sourceKey && x.DeletedAt is null).ToArray());
        public Task<(int Owner, int Source)> CountLabSourceNotesAsync(string ownerScope, string sourceKey)
        {
            var live = Notes(ownerScope).Where(x => x.DeletedAt is null).ToArray();
            return Task.FromResult((live.Length, live.Count(x => x.SourceKey == sourceKey)));
        }
        public Task SaveLabSourceNoteAsync(LabSourceNoteRecord note)
        {
            // E207-1: one note per owner and request id, as PostgreSQL's unique index; an accepted request is never rebound.
            Guard.Require(!Notes(note.OwnerScope).Any(x => x.RequestId == note.RequestId && x.Id != note.Id), 409, "That request id already belongs to another note.");
            stagedNotes[(note.OwnerScope, note.Id)] = note; return Task.CompletedTask;
        }
        private IEnumerable<InterviewRecord> Interviews(string ownerScope) =>
            boundary.InterviewRecords.Where(p => !stagedInterviews.ContainsKey(p.Key)).Select(p => p.Value).Concat(stagedInterviews.Values).Where(x => x.OwnerScope == ownerScope);
        public Task<InterviewRecord?> ReadInterviewRecordAsync(string ownerScope, Guid id) => Task.FromResult(Interviews(ownerScope).SingleOrDefault(x => x.Id == id));
        public Task<InterviewRecord?> ReadInterviewRecordByRequestAsync(string ownerScope, Guid requestId) =>
            Task.FromResult(Interviews(ownerScope).SingleOrDefault(x => x.RequestId == requestId));
        public Task<IReadOnlyList<InterviewRecord>> ListInterviewRecordsAsync(string ownerScope) =>
            Task.FromResult<IReadOnlyList<InterviewRecord>>(Interviews(ownerScope).OrderByDescending(x => x.Date).ThenBy(x => x.Id).ToArray());
        public Task SaveInterviewRecordAsync(InterviewRecord record)
        {
            var existing = Interviews(record.OwnerScope).ToArray();
            Guard.Require(!existing.Any(x => x.RequestId == record.RequestId && x.Id != record.Id), 409, "That request id already belongs to another interview.");
            Guard.Require(existing.Any(x => x.Id == record.Id) || existing.Count(x => x.DeletedAt is null) < InterviewLimits.Records, 409,
                $"You have {InterviewLimits.Records} interview records. Delete one before adding another.");
            stagedInterviews[(record.OwnerScope, record.Id)] = record; return Task.CompletedTask;
        }
        private IEnumerable<InterviewQuestion> InterviewQuestions(string ownerScope) =>
            boundary.InterviewQuestions.Where(p => !stagedInterviewQuestions.ContainsKey(p.Key)).Select(p => p.Value).Concat(stagedInterviewQuestions.Values)
                .Where(x => x.OwnerScope == ownerScope);
        public Task<IReadOnlyList<InterviewQuestion>> ListInterviewQuestionsAsync(string ownerScope, Guid recordId) =>
            Task.FromResult<IReadOnlyList<InterviewQuestion>>(InterviewQuestions(ownerScope).Where(x => x.RecordId == recordId).OrderBy(x => x.Position).ThenBy(x => x.Id).ToArray());
        public Task SaveInterviewQuestionAsync(InterviewQuestion question)
        {
            var siblings = InterviewQuestions(question.OwnerScope).Where(x => x.RecordId == question.RecordId).ToArray();
            var same = InterviewQuestions(question.OwnerScope).SingleOrDefault(x => x.Id == question.Id);
            Guard.Require(same is null || same.RecordId == question.RecordId, 409, "That question id belongs to another interview.");
            Guard.Require(siblings.Any(x => x.Id == question.Id) || siblings.Length < InterviewLimits.QuestionRows, 409, "That interview has too many questions.");
            Guard.Require(question.DeletedAt is not null || siblings.Any(x => x.Id == question.Id && x.DeletedAt is null) ||
                siblings.Count(x => x.DeletedAt is null) < InterviewLimits.Questions, 409, $"An interview can hold at most {InterviewLimits.Questions} questions.");
            stagedInterviewQuestions[(question.OwnerScope, question.Id)] = question; return Task.CompletedTask;
        }
        private IEnumerable<JobApplication> Applications(string ownerScope) =>
            boundary.JobApplications.Where(p => !stagedApplications.ContainsKey(p.Key)).Select(p => p.Value).Concat(stagedApplications.Values).Where(x => x.OwnerScope == ownerScope);
        public Task<JobApplication?> ReadJobApplicationAsync(string ownerScope, Guid id) => Task.FromResult(Applications(ownerScope).SingleOrDefault(x => x.Id == id));
        public Task<JobApplication?> ReadJobApplicationByRequestAsync(string ownerScope, Guid requestId) =>
            Task.FromResult(Applications(ownerScope).SingleOrDefault(x => x.RequestId == requestId));
        public Task<IReadOnlyList<JobApplication>> ListJobApplicationsAsync(string ownerScope) =>
            Task.FromResult<IReadOnlyList<JobApplication>>(Applications(ownerScope).OrderByDescending(x => x.UpdatedAt).ThenBy(x => x.Id).ToArray());
        public Task SaveJobApplicationAsync(JobApplication application)
        {
            var existing = Applications(application.OwnerScope).ToArray();
            Guard.Require(!existing.Any(x => x.RequestId == application.RequestId && x.Id != application.Id), 409, "That request id already belongs to another application.");
            Guard.Require(existing.Any(x => x.Id == application.Id) || existing.Count(x => x.DeletedAt is null) < JobApplicationLimits.Applications, 409,
                $"You have {JobApplicationLimits.Applications:N0} job applications. Delete one before adding another.");
            stagedApplications[(application.OwnerScope, application.Id)] = application; return Task.CompletedTask;
        }
        private HouseholdRoutine[] Routines(string ownerScope) =>
            boundary.HouseholdRoutines.Where(p => !stagedRoutines.ContainsKey(p.Key)).Select(p => p.Value).Concat(stagedRoutines.Values)
                .Where(x => x.OwnerScope == ownerScope).ToArray();
        public Task<HouseholdRoutine?> ReadHouseholdRoutineAsync(string ownerScope, Guid id) => Task.FromResult(Routines(ownerScope).SingleOrDefault(x => x.Id == id));
        public Task<HouseholdRoutine?> ReadHouseholdRoutineByRequestAsync(string ownerScope, Guid requestId) =>
            Task.FromResult(Routines(ownerScope).SingleOrDefault(x => x.RequestId == requestId));
        public Task<IReadOnlyList<HouseholdRoutine>> ListHouseholdRoutinesAsync(string ownerScope) =>
            Task.FromResult<IReadOnlyList<HouseholdRoutine>>(Routines(ownerScope).Where(x => x.DeletedAt is null).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToArray());
        public Task SaveHouseholdRoutineAsync(HouseholdRoutine routine)
        {
            HouseholdStorage.RequireSavable(routine, Routines(routine.OwnerScope));
            stagedRoutines[(routine.OwnerScope, routine.Id)] = routine;
            return Task.CompletedTask;
        }
        private Recipe[] RecipesOf(string ownerScope) =>
            boundary.Recipes.Where(p => !stagedRecipes.ContainsKey(p.Key)).Select(p => p.Value).Concat(stagedRecipes.Values).Where(x => x.OwnerScope == ownerScope).ToArray();
        public Task<Recipe?> ReadRecipeAsync(string ownerScope, Guid id) => Task.FromResult(RecipesOf(ownerScope).SingleOrDefault(x => x.Id == id));
        public Task<Recipe?> ReadRecipeByRequestAsync(string ownerScope, Guid requestId) => Task.FromResult(RecipesOf(ownerScope).SingleOrDefault(x => x.RequestId == requestId));
        public Task<IReadOnlyList<Recipe>> ListRecipesAsync(string ownerScope) =>
            Task.FromResult<IReadOnlyList<Recipe>>(RecipesOf(ownerScope).Where(x => x.DeletedAt is null).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToArray());
        public Task<long> ReadRecipeChangeNumberAsync(string ownerScope) => Task.FromResult(RecipesOf(ownerScope).Select(x => x.ChangeNumber).DefaultIfEmpty().Max());
        public async Task<Recipe> SaveRecipeAsync(Recipe recipe)
        {
            var stored = RecipeStorage.Savable(recipe, RecipesOf(recipe.OwnerScope), await ReadRecipeChangeNumberAsync(recipe.OwnerScope));
            return stagedRecipes[(recipe.OwnerScope, recipe.Id)] = stored;
        }
        private Jarvis.Orchestrator.Mail.MailAccountRecord[] MailOf(string ownerScope) =>
            boundary.MailAccounts.Where(p => !stagedMail.ContainsKey(p.Key)).Select(p => p.Value).Concat(stagedMail.Values.OfType<Jarvis.Orchestrator.Mail.MailAccountRecord>())
                .Where(x => x.OwnerScope == ownerScope).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToArray();
        public Task<IReadOnlyList<Jarvis.Orchestrator.Mail.MailAccountRecord>> ListMailAccountsAsync(string ownerScope) =>
            Task.FromResult<IReadOnlyList<Jarvis.Orchestrator.Mail.MailAccountRecord>>(MailOf(ownerScope));
        public Task SaveMailAccountAsync(Jarvis.Orchestrator.Mail.MailAccountRecord account)
        {
            Jarvis.Orchestrator.Mail.MailAccountStorage.RequireSavable(account, MailOf(account.OwnerScope));
            stagedMail[(account.OwnerScope, account.Id)] = account;
            return Task.CompletedTask;
        }
        public Task DeleteMailAccountAsync(string ownerScope, Guid id, int expectedRevision)
        {
            Jarvis.Orchestrator.Mail.MailAccountStorage.RequireDeletable(MailOf(ownerScope).SingleOrDefault(x => x.Id == id), expectedRevision);
            stagedMail[(ownerScope, id)] = null;
            return Task.CompletedTask;
        }
        private WorkShift[] ShiftsOf(string ownerScope) =>
            boundary.WorkShifts.Where(p => !stagedShifts.ContainsKey(p.Key)).Select(p => p.Value).Concat(stagedShifts.Values.OfType<WorkShift>()).Where(x => x.OwnerScope == ownerScope).ToArray();
        public Task<WorkShift?> ReadShiftAsync(string ownerScope, Guid id) => Task.FromResult(ShiftsOf(ownerScope).SingleOrDefault(x => x.Id == id));
        public Task<WorkShift?> ReadShiftByRequestAsync(string ownerScope, Guid requestId) => Task.FromResult(ShiftsOf(ownerScope).SingleOrDefault(x => x.RequestId == requestId));
        public Task<IReadOnlyList<WorkShift>> ListShiftsAsync(string ownerScope) =>
            Task.FromResult<IReadOnlyList<WorkShift>>(ShiftsOf(ownerScope).Where(x => x.DeletedAt is null).OrderBy(x => x.StartsAt).ThenBy(x => x.Id).ToArray());
        public Task SaveShiftAsync(WorkShift shift, DateTimeOffset at)
        {
            Jarvis.Orchestrator.Shifts.ShiftStorage.RequireSavable(shift, ShiftsOf(shift.OwnerScope), at);
            stagedShifts[(shift.OwnerScope, shift.Id)] = shift;
            return Task.CompletedTask;
        }
        public Task<int> PruneShiftsAsync(string ownerScope, DateTimeOffset endedBy)
        {
            var changed = 0;
            foreach (var shift in ShiftsOf(ownerScope).Where(x => x.EndsAt <= endedBy).ToArray())
            {
                var kept = Jarvis.Orchestrator.Shifts.WorkShifts.Pruned(shift, endedBy);
                if (ReferenceEquals(kept, shift)) continue;
                stagedShifts[(shift.OwnerScope, shift.Id)] = kept; changed++;
            }
            return Task.FromResult(changed);
        }
        public Task<StoredWorkoutPreferences?> ReadWorkoutPreferencesAsync(string ownerScope) => Task.FromResult(
            stagedWorkoutPreferences.TryGetValue(ownerScope, out var staged) ? staged : boundary.WorkoutPreferences.GetValueOrDefault(ownerScope));
        public Task SaveWorkoutPreferencesAsync(StoredWorkoutPreferences preferences)
        {
            stagedWorkoutPreferences[preferences.OwnerScope] = preferences;
            return Task.CompletedTask;
        }
        private WorkoutEntry[] EntriesOf(string ownerScope) =>
            boundary.WorkoutEntries.Where(p => !stagedWorkoutEntries.ContainsKey(p.Key)).Select(p => p.Value).Concat(stagedWorkoutEntries.Values.OfType<WorkoutEntry>()).Where(x => x.OwnerScope == ownerScope).ToArray();
        public Task<WorkoutEntry?> ReadWorkoutEntryAsync(string ownerScope, Guid id) => Task.FromResult(EntriesOf(ownerScope).SingleOrDefault(x => x.Id == id));
        public Task<WorkoutEntry?> ReadWorkoutEntryByRequestAsync(string ownerScope, Guid requestId) => Task.FromResult(EntriesOf(ownerScope).SingleOrDefault(x => x.RequestId == requestId));
        public Task<IReadOnlyList<WorkoutEntry>> ListWorkoutEntriesAsync(string ownerScope) =>
            Task.FromResult<IReadOnlyList<WorkoutEntry>>(EntriesOf(ownerScope).Where(x => x.DeletedAt is null).OrderBy(x => x.Date).ThenBy(x => x.Id).ToArray());
        public Task SaveWorkoutEntryAsync(WorkoutEntry entry)
        {
            Jarvis.Orchestrator.Shifts.WorkoutLog.RequireSavable(entry, EntriesOf(entry.OwnerScope));
            stagedWorkoutEntries[(entry.OwnerScope, entry.Id)] = entry;
            return Task.CompletedTask;
        }
        public Task<int> PruneWorkoutEntriesAsync(string ownerScope, DateOnly datedBy)
        {
            var gone = EntriesOf(ownerScope).Where(x => x.Date <= datedBy).ToArray();
            foreach (var entry in gone) stagedWorkoutEntries[(entry.OwnerScope, entry.Id)] = null;
            return Task.FromResult(gone.Length);
        }
        private IEnumerable<LabDiagnosticRecord> Diagnostics(string ownerScope) =>
            boundary.LabDiagnostics.Where(p => !stagedDiagnostics.ContainsKey(p.Key)).Select(p => p.Value)
                .Concat(stagedDiagnostics.Values.OfType<LabDiagnosticRecord>()).Where(x => x.OwnerScope == ownerScope);
        public Task<LabDiagnosticRecord?> ReadLabDiagnosticAsync(string ownerScope, Guid requestId) =>
            Task.FromResult(Diagnostics(ownerScope).SingleOrDefault(x => x.RequestId == requestId));
        public Task AddLabDiagnosticAsync(LabDiagnosticRecord diagnostic)
        {
            var kept = Diagnostics(diagnostic.OwnerScope).ToArray();
            Guard.Require(kept.All(x => x.RequestId != diagnostic.RequestId), 409, "That diagnostic request was already recorded.");
            stagedDiagnostics[(diagnostic.OwnerScope, diagnostic.RequestId)] = diagnostic;
            foreach (var old in kept.OrderByDescending(x => x.At).ThenByDescending(x => x.RequestId).Skip(LabDiagnosticLimits.Kept - 1))
                stagedDiagnostics[(old.OwnerScope, old.RequestId)] = null;
            return Task.CompletedTask;
        }
        private IEnumerable<LabPlanRevisionRecord> Plans(string ownerScope) =>
            boundary.LabPlanRevisions.Where(p => !stagedPlans.ContainsKey(p.Key)).Select(p => p.Value).Concat(stagedPlans.Values.OfType<LabPlanRevisionRecord>())
                .Where(x => x.OwnerScope == ownerScope);
        public Task<LabPlanRevisionRecord?> ReadLatestLabPlanRevisionAsync(string ownerScope) =>
            Task.FromResult(Plans(ownerScope).OrderByDescending(x => x.Revision).FirstOrDefault());
        public Task<LabPlanRevisionRecord?> ReadLabPlanRevisionByRequestAsync(string ownerScope, Guid requestId) =>
            Task.FromResult(Plans(ownerScope).FirstOrDefault(x => x.RequestId == requestId));
        public Task<IReadOnlyList<LabPlanRevisionRecord>> ListLabPlanRevisionsAsync(string ownerScope, int limit) =>
            Task.FromResult<IReadOnlyList<LabPlanRevisionRecord>>(Plans(ownerScope).OrderByDescending(x => x.Revision).Take(Math.Clamp(limit, 1, LabPlanLimits.Revisions)).ToArray());
        public Task AddLabPlanRevisionAsync(LabPlanRevisionRecord revision)
        {
            var plans = Plans(revision.OwnerScope).ToArray();
            Guard.Require(revision.Revision == (plans.Length == 0 ? 1 : plans.Max(x => x.Revision) + 1), 409, "The plan changed. Reload it and try again.");
            Guard.Require(plans.All(x => x.RequestId != revision.RequestId), 409, "That plan request was already recorded.");
            stagedPlans[(revision.OwnerScope, revision.Revision)] = revision;
            foreach (var old in plans.Where(x => x.Revision <= revision.Revision - LabPlanLimits.Revisions)) stagedPlans[(old.OwnerScope, old.Revision)] = null;
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<LabSourceIngestionTally>> TallyLabIngestionAsync(string ownerScope) =>
            Task.FromResult(LabIngestionTallies.From(boundary.LabSourceVersions.Values.Where(x => x.OwnerScope == ownerScope)
                    .Select(x => (x.SourceKey, x.Status, x.TextBytes, x.RetrievedAt)),
                boundary.LabIngestionRequests.Values.Where(x => x.OwnerScope == ownerScope).Select(x => (x.SourceKey, x.State, x.StartedAt))));
        // ADR 0046. A staged null means the PIN was deleted in this transaction.
        private readonly Dictionary<string, LabSourcePinRecord?> stagedPins = [];
        public Task<LabSourcePinRecord?> ReadLabSourcePinAsync(string ownerScope) =>
            Task.FromResult(stagedPins.TryGetValue(ownerScope, out var staged) ? staged : boundary.LabSourcePins.GetValueOrDefault(ownerScope));
        public async Task SaveLabSourcePinAsync(LabSourcePinRecord pin)
        {
            // The same guard the database gives through its concurrency token: each save advances the revision by exactly one.
            Guard.Require(!(stagedPins.TryGetValue(pin.OwnerScope, out var removed) && removed is null), 409, "The Lab-sources PIN changed at the same time. Try again.");
            var current = await ReadLabSourcePinAsync(pin.OwnerScope);
            Guard.Require(pin.Revision == (current?.Revision ?? 0) + 1, 409, "The Lab-sources PIN changed at the same time. Try again.");
            stagedPins[pin.OwnerScope] = pin;
        }
        public Task DeleteLabSourcePinAsync(string ownerScope) { stagedPins[ownerScope] = null; return Task.CompletedTask; }
        public Task<int> CountLabSourceChangesAsync(string ownerScope, string key) => Task.FromResult(
            boundary.LabSourceChanges.Values.Concat(stagedSourceChanges.Values).Count(x => x.OwnerScope == ownerScope && x.Key == key));
        public Task AddLabSourceChangeAsync(LabSourceChangeRecord change)
        {
            var id = (change.OwnerScope, change.Key, change.Sequence);
            Guard.Require(!boundary.LabSourceChanges.ContainsKey(id) && stagedSourceChanges.TryAdd(id, change), 409, "That change was already recorded.");
            return Task.CompletedTask;
        }
        public Task<LabNotebook?> ReadLabNotebookAsync(string ownerScope, Guid id) =>
            Task.FromResult(stagedLab.GetValueOrDefault((ownerScope, id)) ?? boundary.LabNotebooks.GetValueOrDefault((ownerScope, id)));
        public Task<IReadOnlyList<LabNotebookHeader>> ListLabNotebookHeadersAsync(string ownerScope) => Task.FromResult<IReadOnlyList<LabNotebookHeader>>(
            boundary.LabNotebooks.Values.Where(x => !stagedLab.ContainsKey((x.OwnerScope, x.Id))).Concat(stagedLab.Values)
                .Where(x => x.OwnerScope == ownerScope).OrderBy(x => x.Id)
                .Select(x => new LabNotebookHeader(x.Id, x.Incarnation, x.Revision, x.Title, x.UpdatedAt, x.DeletedAt is not null)).ToList());
        public Task<int> CountLabReceiptsAsync(string ownerScope) => Task.FromResult(
            boundary.LabReceipts.Values.Count(x => x.OwnerScope == ownerScope) + stagedLabReceipts.Values.Count(x => x.OwnerScope == ownerScope));
        public Task SaveLabNotebookAsync(LabNotebook notebook) { stagedLab[(notebook.OwnerScope, notebook.Id)] = notebook; return Task.CompletedTask; }
        public Task<LabMutationReceipt?> ReadLabReceiptAsync(string ownerScope, Guid operationId) =>
            Task.FromResult(stagedLabReceipts.GetValueOrDefault((ownerScope, operationId)) ?? boundary.LabReceipts.GetValueOrDefault((ownerScope, operationId)));
        public Task AddLabReceiptAsync(LabMutationReceipt receipt)
        {
            Guard.Require(!boundary.LabReceipts.ContainsKey((receipt.OwnerScope, receipt.OperationId)) && stagedLabReceipts.TryAdd((receipt.OwnerScope, receipt.OperationId), receipt),
                409, "Lab operation was already recorded.");
            return Task.CompletedTask;
        }
        private readonly List<ForgeProtectedRecord> stagedProtected = [];
        private Dictionary<Guid, DeviceGrant>? stagedGrants;
        private readonly Dictionary<Guid, DeviceCommand> stagedCommands = [];
        private readonly List<DeviceReceiptView> stagedReceipts = [];

        public RuntimeState Runtime => state;
        public Task<ForgeProgramme?> ReadForgeProgrammeAsync(string ownerScope, Guid id) =>
            Task.FromResult(stagedForge.GetValueOrDefault((ownerScope, id)) ?? boundary.ForgeProgrammes.GetValueOrDefault((ownerScope, id)));
        public Task<int> CountForgeProgrammesAsync(string ownerScope) => Task.FromResult(
            boundary.ForgeProgrammes.Values.Where(x => !stagedForge.ContainsKey((x.OwnerScope, x.Id))).Concat(stagedForge.Values)
                .Count(x => x.OwnerScope == ownerScope && x.DeletedAt is null));
        public Task<IReadOnlyList<ForgeProgramme>> ReadLiveForgeProgrammesAsync(string ownerScope) => Task.FromResult<IReadOnlyList<ForgeProgramme>>(
            boundary.ForgeProgrammes.Values.Where(x => !stagedForge.ContainsKey((x.OwnerScope, x.Id))).Concat(stagedForge.Values)
                .Where(x => x.OwnerScope == ownerScope && x.DeletedAt is null).OrderBy(x => x.Id).ToList());
        public Task SaveForgeProgrammeAsync(ForgeProgramme programme) {
            stagedForge[(programme.OwnerScope, programme.Id)] = programme;
            return Task.CompletedTask;
        }

        private IEnumerable<ForgeProtectedRecord> ProtectedRecords(ForgeProtectedKind kind, string owner, Guid programme) =>
            boundary.ForgeProtectedRecords.Concat(stagedProtected).Where(x => x.Kind == kind && x.OwnerScope == owner && x.ProgrammeId == programme);
        public async Task<ForgeProtectedRecord?> ReadForgeProtectedRecordAsync(ForgeProtectedKind kind, string ownerScope, Guid programmeId, Guid id) =>
            await ReadForgeProgrammeAsync(ownerScope, programmeId) is { DeletedAt: null }
                ? ProtectedRecords(kind, ownerScope, programmeId).Where(x => x.Id == id).OrderByDescending(x => x.Revision).FirstOrDefault()?.CopyCiphertext() : null;
        public async Task<ForgeProtectedRecord?> ReadForgeProtectedRequestAsync(ForgeProtectedKind kind, string ownerScope, Guid programmeId, Guid requestId) =>
            await ReadForgeProgrammeAsync(ownerScope, programmeId) is { DeletedAt: null }
                ? ProtectedRecords(kind, ownerScope, programmeId).SingleOrDefault(x => x.RequestId == requestId)?.CopyCiphertext() : null;
        public async Task AppendForgeProtectedRecordAsync(ForgeProtectedRecord record) {
            ct.ThrowIfCancellationRequested(); record.Validate(boundary.Status.Epoch);
            Guard.Require(await ReadForgeProgrammeAsync(record.OwnerScope, record.ProgrammeId) is { DeletedAt: null }, 404, "Forge programme not found.");
            var latest = await ReadForgeProtectedRecordAsync(record.Kind, record.OwnerScope, record.ProgrammeId, record.Id);
            Guard.Require((latest?.Revision ?? 0) == record.ExpectedRevision, 409, "Protected Forge record changed. Reload before editing.");
            Guard.Require(await ReadForgeProtectedRequestAsync(record.Kind, record.OwnerScope, record.ProgrammeId, record.RequestId) is null,
                409, "Protected Forge request ID is already committed.");
            stagedProtected.Add(record.CopyCiphertext());
        }

        public async Task<SessionAudioState?> ReadAudioStateAsync(Guid sessionId)
        {
            var session = await ReadSessionAsync(sessionId);
            return session is null ? null : new(session.Status, session.ActiveDeviceId);
        }

        public async Task<ConversationSession?> UpdateSessionAsync(Guid sessionId, Func<ConversationSession, ConversationSession> update)
        {
            var current = await ReadSessionAsync(sessionId);
            if (current is null) return null;
            var changed = update(current);
            stagedSessions[sessionId] = changed;
            return changed;
        }

        public Task<DeviceGrant> AddDeviceGrantAsync(DeviceGrant grant) =>
            Task.FromResult(InMemoryDeviceGrantStore.Add(Grants(), grant));

        public Task<int> RevokeDeviceGrantsAsync(string deviceId, DateTimeOffset now) =>
            Task.FromResult(InMemoryDeviceGrantStore.RevokeForDevice(Grants(), deviceId, now));

        public Task<DeviceGrant?> ReadDeviceGrantAsync(Guid id) =>
            Task.FromResult((stagedGrants ?? boundary.DeviceGrants).GetValueOrDefault(id));

        public Task<DeviceCommand?> ReadDeviceCommandAsync(Guid id) =>
            Task.FromResult(stagedCommands.GetValueOrDefault(id) ?? boundary.DeviceCommands.GetValueOrDefault(id));

        public Task<DeviceCommand?> ReadDeviceDispatchAsync(string deviceId, string credentialHash, Guid requestId) =>
            Task.FromResult(DeviceCommands().SingleOrDefault(x => x.DeviceId == deviceId && x.CredentialHash == credentialHash &&
                x.DispatchRequestId == requestId));

        public Task<IReadOnlyList<DeviceCommand>> ReadPendingDeviceCommandsAsync(string deviceId, string credentialHash,
            DateTimeOffset now, DeviceCommand? after) => Task.FromResult<IReadOnlyList<DeviceCommand>>(DeviceCommands()
                .Where(x => x.DeviceId == deviceId && x.CredentialHash == credentialHash &&
                    x.Status == DeviceCommandStatus.Pending && x.ExpiresAt > now &&
                    (after is null || x.CreatedAt > after.CreatedAt || x.CreatedAt == after.CreatedAt && x.Id.CompareTo(after.Id) > 0))
                .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Take(ICoreTransactionWrites.DeviceCommandBatchSize).ToArray());

        private IEnumerable<DeviceCommand> DeviceCommands() =>
            stagedCommands.Values.Concat(boundary.DeviceCommands.Values.Where(x => !stagedCommands.ContainsKey(x.Id)));

        public Task<bool> HasHomeDispatchCapacityAsync(string deviceId, string entityId, DateTimeOffset since, int limit)
        {
            var recent = DeviceCommands().Where(x => x.HomeEntityId is not null && x.DispatchedAt > since).ToArray();
            return Task.FromResult(recent.Count(x => x.DeviceId == deviceId) < limit && recent.Count(x => x.HomeEntityId == entityId) < limit);
        }

        public Task SaveDeviceCommandAsync(DeviceCommand command)
        {
            stagedCommands[command.Id] = command;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<DeviceReceiptView>> ReadDeviceReceiptsAsync(Guid commandId) =>
            Task.FromResult<IReadOnlyList<DeviceReceiptView>>((boundary.DeviceReceipts.GetValueOrDefault(commandId) ?? [])
                .Concat(stagedReceipts.Where(x => x.CommandId == commandId)).ToArray());

        public Task AddDeviceReceiptAsync(DeviceReceiptView receipt)
        {
            stagedReceipts.Add(receipt);
            return Task.CompletedTask;
        }

        public void Commit()
        {
            foreach (var group in stagedGeneratedTombstones.GroupBy(p => p.Value)) runtime.TombstoneGeneratedQuestions(group.Select(p => p.Key).ToHashSet(), group.Key);
            foreach (var (key, programme) in stagedForge) boundary.ForgeProgrammes[key] = programme;
            foreach (var (key, notebook) in stagedLab) boundary.LabNotebooks[key] = notebook;
            foreach (var (key, receipt) in stagedLabReceipts) boundary.LabReceipts[key] = receipt;
            foreach (var (key, source) in stagedSources) boundary.LabSources[key] = source;
            foreach (var (key, terms) in stagedSourceTerms) boundary.LabSourceTerms[key] = terms;
            foreach (var (key, change) in stagedSourceChanges) boundary.LabSourceChanges[key] = change;
            foreach (var (key, version) in stagedVersions) boundary.LabSourceVersions[key] = version;
            foreach (var (key, request) in stagedRequests) boundary.LabIngestionRequests[key] = request;
            foreach (var (key, request) in stagedDerivations) boundary.LabDerivationRequests[key] = request;
            foreach (var (key, record) in stagedValidations) boundary.LabValidationRecords[key] = record;
            foreach (var (key, item) in stagedDerived) boundary.LabDerivedItems[key] = item;
            foreach (var (key, ask) in stagedAsks) boundary.LabAskRequests[key] = ask;
            foreach (var (key, overlay) in stagedOverlays) { if (overlay is null) boundary.LabNotebookOverlays.Remove(key); else boundary.LabNotebookOverlays[key] = overlay; }
            foreach (var (key, decision) in stagedDecisions) boundary.LabOverlayDecisions[key] = decision;
            foreach (var (key, plan) in stagedPlans) { if (plan is null) boundary.LabPlanRevisions.Remove(key); else boundary.LabPlanRevisions[key] = plan; }
            foreach (var (key, note) in stagedNotes) boundary.LabSourceNotes[key] = note;
            foreach (var (key, d) in stagedDiagnostics) { if (d is null) boundary.LabDiagnostics.Remove(key); else boundary.LabDiagnostics[key] = d; }
            foreach (var (key, r) in stagedInterviews) boundary.InterviewRecords[key] = r;
            foreach (var (key, q) in stagedInterviewQuestions) boundary.InterviewQuestions[key] = q;
            foreach (var (key, a) in stagedApplications) boundary.JobApplications[key] = a;
            foreach (var (key, r) in stagedRoutines) boundary.HouseholdRoutines[key] = r;
            foreach (var (key, r) in stagedRecipes) boundary.Recipes[key] = r;
            foreach (var (key, shift) in stagedShifts) { if (shift is null) boundary.WorkShifts.Remove(key); else boundary.WorkShifts[key] = shift; }
            foreach (var (key, account) in stagedMail) { if (account is null) boundary.MailAccounts.Remove(key); else boundary.MailAccounts[key] = account; }
            foreach (var (key, preferences) in stagedWorkoutPreferences) boundary.WorkoutPreferences[key] = preferences;
            foreach (var (key, entry) in stagedWorkoutEntries) { if (entry is null) boundary.WorkoutEntries.Remove(key); else boundary.WorkoutEntries[key] = entry; }
            foreach (var (owner, pin) in stagedPins) { if (pin is null) boundary.LabSourcePins.Remove(owner); else boundary.LabSourcePins[owner] = pin; }
            boundary.ForgeProtectedRecords.AddRange(stagedProtected);
            // Remove every encrypted revision and its retry material, including newly staged values.
            boundary.ForgeProtectedRecords.RemoveAll(x => boundary.ForgeProgrammes.GetValueOrDefault((x.OwnerScope, x.ProgrammeId)) is not { DeletedAt: null });
            if (stagedGrants is not null) boundary.DeviceGrants = stagedGrants;
            foreach (var (id, command) in stagedCommands) boundary.DeviceCommands[id] = command;
            foreach (var receipt in stagedReceipts)
            {
                if (!boundary.DeviceReceipts.TryGetValue(receipt.CommandId, out var receipts))
                    boundary.DeviceReceipts[receipt.CommandId] = receipts = [];
                receipts.Add(receipt);
            }
            foreach (var (id, session) in stagedSessions)
                sessions.UpdateAsync(id, _ => session).GetAwaiter().GetResult();
        }

        private Task<ConversationSession?> ReadSessionAsync(Guid id)
        {
            ct.ThrowIfCancellationRequested();
            return stagedSessions.TryGetValue(id, out var staged)
                ? Task.FromResult<ConversationSession?>(staged) : sessions.GetAsync(id, ct);
        }

        private Dictionary<Guid, DeviceGrant> Grants() => stagedGrants ??= new(boundary.DeviceGrants);
    }
}

/// <summary>Builds per-source ingestion tallies from version and request facts. Shared by both stores so they count the same way.</summary>
public static class LabIngestionTallies
{
    public static IReadOnlyList<LabSourceIngestionTally> From(IEnumerable<(string SourceKey, LabSourceVersionStatus Status, long TextBytes, DateTimeOffset RetrievedAt)> versions,
        IEnumerable<(string SourceKey, LabIngestionState State, DateTimeOffset StartedAt)> requests) =>
        FromGroups(versions.GroupBy(v => (v.SourceKey, v.Status)).Select(g => (g.Key.SourceKey, g.Key.Status, g.Count(), g.Sum(v => v.TextBytes), g.Max(v => v.RetrievedAt))),
            requests.GroupBy(r => (r.SourceKey, r.State)).Select(g => (g.Key.SourceKey, g.Key.State, g.Count(), g.Max(r => r.StartedAt))));

    /// <summary>From rows already grouped by source and status (as a database returns them).</summary>
    public static IReadOnlyList<LabSourceIngestionTally> FromGroups(
        IEnumerable<(string SourceKey, LabSourceVersionStatus Status, int Count, long TextBytes, DateTimeOffset LastRetrievedAt)> versions,
        IEnumerable<(string SourceKey, LabIngestionState State, int Count, DateTimeOffset LastStartedAt)> requests)
    {
        var v = versions.ToLookup(x => x.SourceKey); var r = requests.ToLookup(x => x.SourceKey);
        return v.Select(x => x.Key).Union(r.Select(x => x.Key)).Order(StringComparer.Ordinal).Select(key =>
        {
            int Versions(LabSourceVersionStatus status) => v[key].Where(x => x.Status == status).Sum(x => x.Count);
            int Requests(LabIngestionState state) => r[key].Where(x => x.State == state).Sum(x => x.Count);
            return new LabSourceIngestionTally(key, Versions(LabSourceVersionStatus.Stored), Versions(LabSourceVersionStatus.Quarantined), Versions(LabSourceVersionStatus.Purged),
                v[key].Where(x => x.Status == LabSourceVersionStatus.Stored).Sum(x => x.TextBytes),
                v[key].Any() ? v[key].Max(x => x.LastRetrievedAt) : null,
                r[key].Sum(x => x.Count), Requests(LabIngestionState.Refused), Requests(LabIngestionState.Discarded), Requests(LabIngestionState.Started),
                r[key].Any() ? r[key].Max(x => x.LastStartedAt) : null);
        }).ToArray();
    }
}
