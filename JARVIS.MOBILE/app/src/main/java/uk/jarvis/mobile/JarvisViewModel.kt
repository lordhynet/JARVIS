package uk.jarvis.mobile

import android.app.Application
import android.content.Intent
import android.net.Uri
import android.os.Build
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.google.gson.JsonObject
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import kotlinx.coroutines.sync.withLock
import uk.jarvis.mobile.contracts.*
import java.util.UUID
import java.net.URI

data class ScreenState(
    val connected: Boolean = false, val busy: Boolean = false, val notice: String = "",
    val url: String = "", val pairingOffered: Boolean = false, val offline: Boolean = false,
    val audioStarting: Boolean = false, val privacyRevoked: Boolean = false,
    val verified: Boolean = false, val voice: AiCapabilityStatus? = null, val legacyDrafts: Boolean = false,
    val certificateTrust: String? = null, val pairingHost: String? = null,
    val handoffs: CompanionHandoffView? = null,
    // Lab mode (ADR 0041): which experience is shown, and the latest Lab access check. Presentation only.
    val mode: AppMode = AppMode.AudioOnly, val lab: LabStatus? = null
)

// Offline: Core can't be reached, but this same connection confirmed Lab access recently, so the local notebook stays usable (no sync).
enum class LabStatus { Checking, Granted, NotGranted, Locked, Unreachable, Offline }

/** Connection/device/audio transport only. Conversation and feature state live on Core. */
class JarvisViewModel(application: Application) : AndroidViewModel(application) {
    private val vault = CredentialVault(application)
    private val mutable = MutableStateFlow(ScreenState())
    val state = mutable.asStateFlow()
    private var api: CoreApi? = null
    private var connection: SavedConnection? = null
    private var offer: SavedConnection? = null
    private var preparationId: String? = null
    private var acceptedSession: String? = null
    private var handoffOperation: Pair<String, String>? = null
    private var connectionRefreshNeeded = false
    private fun locked() = getApplication<Application>().getSystemService(android.app.KeyguardManager::class.java).isDeviceLocked
    private val uiPrefs = application.getSharedPreferences("jarvis.ui", android.content.Context.MODE_PRIVATE)
    private fun savedMode() = LabModePolicy.modeFrom(uiPrefs.getString("mode", null))
    init { mutable.update { it.copy(mode = savedMode()) } }

    /** Switch the shown experience. Voice and audio ownership are untouched; Lab access is decided by Core, not by this switch. */
    fun setMode(mode: AppMode) {
        uiPrefs.edit().putString("mode", mode.name).apply()
        endVideoExport()   // LEP-H1/M3: a mode switch ends any export
        mutable.update { it.copy(mode = mode, lab = null) }
        if (mode == AppMode.Lab) checkLab()
    }

    // Lab ink: the local encrypted notebook. One writer at a time; the lock is shared with close and wipe, and the generation
    // changes under it, so work queued before a close, wipe or Core change can't touch the notebook afterwards.
    private val inkLock = Any()
    private var inkGeneration = 0
    private var inkEditor: InkEditor? = null
    private var inkScope: String? = null
    private var labCheck = 0
    private val inkWriter = Dispatchers.IO.limitedParallelism(1)
    private val inkState = MutableStateFlow(InkView())
    val ink = inkState.asStateFlow()
    // Lab sources (ADR 0045 and 0046): what the phone last read from Core. Cleared whenever the Lab closes; never stored.
    private val sourcesState = MutableStateFlow(LabSourcesView())
    // ADR 0050: AI notes on the open notebook. Request and operation IDs are kept until Core answers, so a retry never asks or decides twice.
    private val notesState = MutableStateFlow(LabNotesView())
    val labNotes = notesState.asStateFlow()
    private val notesSession = LabNotesSession()   // LNS6: generation, notebook and pending IDs of the notes on screen
    private val pendingAsks get() = notesSession.asks
    private val pendingDecisions get() = notesSession.decisions
    // LNS2: bumped by every ask or decision that changed the list, so an older list response can't overwrite a newer result.
    private var notesChanges = 0
    // LNS2: decides the drawing revision notes are judged against, at the moment it is published. Lock order: notesFence, then inkLock.
    private val notesFence = LabNotesFence { syncedNotebook()?.let { (id, sync, _) -> id to sync.revision } }
    val sources = sourcesState.asStateFlow()
    private var sourcesGeneration = 0   // guarded by inkLock
    // ADR 0058: Core's public, authored explanations, shown below the Lab's own sections. Cleared whenever the Lab closes; the saved
    // copy holds public authored examples only, and is deleted whenever Lab data is wiped or the connection changes.
    private val explanationsState = MutableStateFlow(LabExplanationsView())
    val labExplanations = explanationsState.asStateFlow()
    private var explanationsGeneration = 0   // guarded by inkLock
    private val publicLessons = LabExplanationCache(application)
    // LEP-H1: the local MP4 export lives here, not in the player, so the "save as" screen (which stops the activity) can't lose it.
    private val videoState = MutableStateFlow(LabVideoExportView())
    val labVideo = videoState.asStateFlow()
    @Volatile private var videoPending: LabPendingVideoExport? = null
    @Volatile private var videoJob: Job? = null               // cancelled from any thread on a Lab data wipe

    /** Under inkLock: the open editor, only while Lab access is granted under the same verified Core scope it was opened for. */
    private fun currentEditor(generation: Int): InkEditor? {
        if (generation != inkGeneration) return null
        val editor = inkEditor ?: return null
        // INK5: a locked phone never uses the notebook, whatever an earlier answer said.
        if (!LabModePolicy.usable(state.value.lab) || locked() || api?.labScope() != inkScope) { closeInkLocked(); return null }
        return editor
    }

    // INK1: set when a Lab cleanup didn't fully finish (including its durable marker). Nothing opens until a retry succeeds.
    private var inkCleanupPending = false
    // The connection that last confirmed Lab access and when (elapsedRealtime). Cleared whenever Lab data is wiped.
    private var labConfirmed: Pair<CoreApi, Long>? = null

    /** Opens the local notebook once Lab access is granted, for the current verified Core scope only (INK2), and unlocked (INK5). */
    fun openInk() {
        if (!LabModePolicy.usable(state.value.lab) || locked()) return
        val scope = api?.labScope() ?: return
        val generation = synchronized(inkLock) { inkGeneration }
        viewModelScope.launch(inkWriter) {
            synchronized(inkLock) {
                if (generation != inkGeneration || !LabModePolicy.usable(state.value.lab) || locked() || api?.labScope() != scope) return@launch
                if (inkEditor != null && inkScope == scope) return@launch
                if (inkCleanupPending) {
                    inkCleanupPending = !InkStore.wipe(getApplication())
                    if (inkCleanupPending) { inkState.value = InkView(notice = CLEANUP_FAILED); return@launch }
                }
                try {
                    val log = InkStore.open(getApplication(), scope)   // wipes ink that belongs to another or unknown scope
                    val editor = InkEditor(log, log.load())
                    inkEditor = editor; inkScope = scope
                    inkState.value = InkView(editor.document.visible, editor.openNotice, loaded = true, readOnly = editor.readOnly)
                } catch (error: Exception) {
                    inkState.value = InkView(notice = "The Lab notebook couldn't be opened on this phone. Check Lab access again to retry.")
                }
            }
            scheduleInkSync()
        }
    }

    fun addStroke(stroke: InkStroke) = runInk(InkEditor.Command.Add(stroke))
    fun undoInk() = runInk(InkEditor.Command.Undo)
    fun clearInk() = runInk(InkEditor.Command.Clear)
    fun eraseInk(ids: Set<String>) { if (ids.isNotEmpty()) runInk(InkEditor.Command.Erase(ids)) }

    /** INK4: every edit is a command run in order on the writer, against the latest document. */
    private fun runInk(command: InkEditor.Command) {
        val generation = synchronized(inkLock) { inkGeneration }
        viewModelScope.launch(inkWriter) {
            synchronized(inkLock) {
                val editor = currentEditor(generation) ?: return@launch
                val notice = editor.execute(command)
                // INK3: the editor may have become read-only while recovering a failed save; writer and UI change together.
                inkState.value = inkState.value.copy(strokes = editor.document.visible, notice = notice, readOnly = editor.readOnly)
            }
            refreshNotesRevision()
            scheduleInkSync()
        }
    }

    // Lab ink sync: one pass at a time, started shortly after drawing stops, only for the open notebook (granted, same verified
    // Core scope, unlocked). Background sync only uploads; when Core has moved on it pauses and the owner chooses a recovery.
    private val inkSyncLock = kotlinx.coroutines.sync.Mutex()
    private var inkSyncJob: Job? = null
    private val conflictMessage = "Core has a newer version of this notebook from another device. Your ink is safe on this phone. Choose how to continue."
    private val deletedMessage = "This notebook was deleted on Core. New strokes stay on this phone only."

    private fun scheduleInkSync() {
        if (inkSyncJob?.isActive == true) return
        inkSyncJob = viewModelScope.launch(Dispatchers.IO) {
            delay(1_500)
            inkSyncLock.withLock { repeat(3) { if (!syncInkOnce()) return@withLock } }
        }
    }

    /** Under inkLock: records sync state only while the same notebook is still open. */
    private fun persistInkSync(generation: Int, state: InkSyncState): Boolean = synchronized(inkLock) {
        currentEditor(generation) != null && InkStore.writeSync(getApplication(), state)
    }

    private fun inkSyncNotice(generation: Int, message: String?, conflict: Boolean = false) = synchronized(inkLock) {
        if (generation == inkGeneration) inkState.value = inkState.value.copy(sync = message, conflict = conflict)
    }

    /** One upload pass. Returns true when another pass may be needed (new strokes arrived meanwhile). */
    private suspend fun syncInkOnce(): Boolean {
        val client = api ?: return false
        if (locked()) return false
        if (state.value.lab != LabStatus.Granted) return false   // offline: strokes stay on the phone until access is confirmed again
        val app = getApplication<Application>()
        val snapshot = synchronized(inkLock) {
            val editor = currentEditor(inkGeneration) ?: return false
            if (editor.readOnly || inkState.value.conflict) return false
            InkSyncSnapshot(inkGeneration, InkSync.encode(InkSync.snapshot(editor.document)), editor.operations, InkStore.notebookId(app))
        }
        val (generation, canvas, ops, id) = snapshot
        id ?: return false
        val sync = InkStore.readSync(app)
        if (sync.deletedOnCore) { inkSyncNotice(generation, deletedMessage); return false }
        if (!InkSyncPolicy.needsSync(sync, ops)) { inkSyncNotice(generation, if (sync.incarnation != null) "Synced with Core." else null); return false }
        if (canvas == null) { inkSyncNotice(generation, "This notebook is too large to sync. It's saved on this phone."); return false }
        val (operation, pending) = InkSyncPolicy.operationFor(sync, ops) { UUID.randomUUID().toString() }
        if (!persistInkSync(generation, pending)) return false   // the operation ID is stored before it is sent
        try {
            val result = if (sync.incarnation == null) client.labCreateNotebook(locked(), LabCreateBody(operation, id, "Lab notebook", canvas))
                else client.labSaveCanvas(locked(), id, LabSaveBody(operation, sync.incarnation, sync.revision, canvas))
            if (!persistInkSync(generation, pending.copy(incarnation = result.incarnation, revision = result.revision, syncedOps = ops,
                    pendingOperation = null, pendingOps = -1))) return false
            inkSyncNotice(generation, "Synced with Core.")
            refreshNotesRevision()
            return synchronized(inkLock) { inkEditor?.operations != ops }
        } catch (error: Exception) {
            if (error is CancellationException) throw error
            when (LabModePolicy.syncFailure(error, revoked(error), notebookKnownOnCore = sync.incarnation != null)) {
                SyncFailure.Revoke, SyncFailure.GrantLost, SyncFailure.Locked -> labRefused(client, error)
                SyncFailure.Deleted -> { persistInkSync(generation, pending.copy(deletedOnCore = true)); inkSyncNotice(generation, deletedMessage) }
                // SYNC3: never merged in the background. The owner chooses a recovery; local ink is kept.
                SyncFailure.Conflict -> inkSyncNotice(generation, conflictMessage, conflict = true)
                SyncFailure.Retry -> inkSyncNotice(generation, "Not synced yet. Strokes are saved on this phone and will sync when Core can be reached.")
            }
            return false
        }
    }

    /**
     * SYNC5: Core refused a Lab notebook request for an authority reason. A credential or data loss goes through the existing
     * revocation; a known loss of the Lab grant clears Lab ink and shows "not granted"; a lock closes the notebook (ink kept,
     * encrypted). Any pending access check is superseded. Ordinary audio and legacy drafts are untouched.
     */
    private fun labRefused(client: CoreApi, error: Exception) {
        if (revoked(error)) { revoke(client, CompanionAccessPolicy.eraseLegacyFor(error)); return }
        if (api !== client) return
        val grantLost = LabModePolicy.knownGrantLoss(error)
        synchronized(inkLock) { labCheck++ }
        if (grantLost) wipeInk() else closeInk()
        mutable.update { it.copy(lab = if (grantLost) LabStatus.NotGranted else LabStatus.Locked) }
    }

    /** The owner's choice after a conflict: reload Core's version, save this phone's as a copy, or merge by stroke ID. */
    fun resolveInkConflict(choice: InkConflictChoice) {
        val client = api ?: return
        val generation = synchronized(inkLock) { inkGeneration }
        viewModelScope.launch(Dispatchers.IO) {
            inkSyncLock.withLock {
                val app = getApplication<Application>()
                // SYNC7: the notebook must still be open (granted, unlocked, same Core scope) before anything goes to Core.
                synchronized(inkLock) { currentEditor(generation) } ?: return@withLock
                val id = InkStore.notebookId(app) ?: return@withLock
                val sync = InkStore.readSync(app)
                if (choice == InkConflictChoice.SaveMineAsCopy) {
                    // A new notebook on Core with this phone's strokes; Core's notebook is left as it is. SYNC1-R2: the copy is
                    // written completely to a staged log first; only then does the notebook switch to it.
                    val failure = synchronized(inkLock) {
                        val editor = currentEditor(generation) ?: return@withLock
                        val newId = InkStore.newNotebookId()
                        replaceNotebook({ InkStore.stagedLog(app, inkScope!!, newId) }, InkSync.copyOf(editor.document)) { staged ->
                            InkStore.commitCopy(app, inkScope!!, editor.log, staged, newId)
                        }.also { followNotebookLocked(InkStore.notebookId(app)) }   // LNS6: only a committed switch changes the id
                    }
                    refreshInk(generation)
                    if (failure != null) { inkSyncNotice(generation, "Saving your version as a copy failed: $failure Nothing changed.", conflict = true); return@withLock }
                    inkSyncNotice(generation, "Saving your version as a new notebook…")
                    repeat(3) { if (!syncInkOnce()) return@withLock }
                    return@withLock
                }
                val server = try { client.labNotebook(locked(), id) } catch (error: Exception) {
                    if (error is CancellationException) throw error
                    when (LabModePolicy.syncFailure(error, revoked(error), notebookKnownOnCore = sync.incarnation != null)) {
                        SyncFailure.Revoke, SyncFailure.GrantLost, SyncFailure.Locked -> labRefused(client, error)
                        SyncFailure.Deleted -> { persistInkSync(generation, sync.copy(deletedOnCore = true)); inkSyncNotice(generation, deletedMessage) }
                        else -> inkSyncNotice(generation, "Core's version couldn't be read. Your ink is safe on this phone.", conflict = true)
                    }
                    return@withLock
                }
                if (sync.incarnation != null && server.incarnation != sync.incarnation) {
                    persistInkSync(generation, sync.copy(deletedOnCore = true)); inkSyncNotice(generation, deletedMessage); return@withLock
                }
                val theirs = try { InkSync.decode(server.canvas) } catch (error: IllegalArgumentException) {
                    inkSyncNotice(generation, error.message, conflict = true); return@withLock
                }
                // SYNC1: Core's revision is adopted only after every operation was durably saved here; any failure stops before an
                // upload could overwrite Core's strokes. SYNC1-R2: a reload is staged completely before anything current changes.
                val failure: String? = synchronized(inkLock) {
                    val editor = currentEditor(generation) ?: return@withLock
                    if (choice == InkConflictChoice.ReloadCore) {
                        val ops = try { InkSync.rebuild(theirs) } catch (error: IllegalArgumentException) { return@synchronized error.message }
                        replaceNotebook({ InkStore.stagedLog(app, inkScope!!, id) }, ops) { staged ->
                            InkStore.commitReload(app, inkScope!!, editor.log, staged, id, InkSyncState(server.incarnation, server.revision, ops.size))
                        }
                    } else when (val merged = runCatching { InkSync.merge(editor.document, theirs) }
                        .getOrElse { InkSync.Merge.Conflict(it.message ?: "Core's copy couldn't be merged.") }) {
                        is InkSync.Merge.Conflict -> "${merged.reason} Reload Core's version or save yours as a copy."
                        // SYNC7: adopting Core's revision also drops the old operation ID, so the next upload gets a fresh one.
                        is InkSync.Merge.Ops -> editor.execute(InkEditor.Command.Apply(merged.ops))
                            ?: if (InkStore.writeSync(app, sync.copy(incarnation = server.incarnation, revision = server.revision,
                                    pendingOperation = null, pendingOps = -1))) null
                               else "The merge was saved here but its sync state couldn't be; nothing was uploaded."
                    }
                }
                refreshInk(generation)
                if (failure != null) { inkSyncNotice(generation, failure, conflict = true); return@withLock }
                refreshNotesRevision()   // LNS2: a reload adopts Core's revision, which may lift a contradiction
                inkSyncNotice(generation, if (choice == InkConflictChoice.ReloadCore) "Reloaded Core's version." else "Merged. Syncing…")
                repeat(3) { if (!syncInkOnce()) return@withLock }   // a second conflict pauses again
            }
        }
    }

    /**
     * Under inkLock: stages a complete replacement, commits it and swaps it in. Returns why it didn't, or null. A failure while
     * staging changes nothing. SYNC8: any other failure (a key or storage error, or a commit that may have left the in-memory
     * settings different from the files) closes the notebook and reopens it from what is actually saved, never from memory.
     */
    private fun replaceNotebook(makeStaged: () -> InkLog, ops: List<InkOp>, commit: (InkLog) -> InkLog?): String? {
        var staged: InkLog? = null
        return try {
            staged = makeStaged()
            InkSync.stage(staged, ops)?.let { return it }
            val log = commit(staged) ?: return reopenFromDisk("This notebook couldn't be replaced on this phone, so it was reopened from what's saved.")
            inkEditor = InkEditor(log, log.load())
            null
        } catch (error: Exception) {
            runCatching { staged?.delete() }
            reopenFromDisk("This notebook couldn't be replaced on this phone, so it was reopened from what's saved.")
        }
    }

    /** Under inkLock: closes the notebook (invalidating queued work) and reopens it from durable storage. */
    private fun reopenFromDisk(message: String): String {
        closeInkLocked()
        inkState.value = InkView(notice = message)
        openInk()
        return message
    }

    private fun refreshInk(generation: Int) = synchronized(inkLock) {
        val editor = currentEditor(generation) ?: return@synchronized
        inkState.value = inkState.value.copy(strokes = editor.document.visible, readOnly = editor.readOnly)
    }

    /** INK3 recovery: the owner chooses to keep the damaged notebook aside and start a new one. */
    fun startNewNotebook() {
        val generation = synchronized(inkLock) { inkGeneration }
        viewModelScope.launch(inkWriter) {
            synchronized(inkLock) {
                val editor = currentEditor(generation) ?: return@launch
                if (!editor.readOnly) return@launch
                try {
                    val log = InkStore.startFresh(getApplication(), inkScope!!, editor.log)
                    val fresh = InkEditor(log, InkLog.Loaded(emptyList(), InkLog.Recovery.Clean))
                    // SYNC8: a new notebook is a new generation, so a conflict resolution or edit already in flight for the
                    // damaged one can never be applied to it.
                    inkGeneration++
                    inkEditor = fresh
                    followNotebookLocked(InkStore.notebookId(getApplication()))   // LNS6: the damaged notebook's notes go with it
                    inkState.value = InkView(emptyList(), "Started a new notebook. The damaged one is kept on this phone.", loaded = true)
                } catch (error: Exception) {
                    inkState.value = inkState.value.copy(notice = "A new notebook couldn't be started: ${error.message}")
                }
            }
        }
    }

    /** Under inkLock: hide and release the notebook without deleting it (temporary lock, uncertain access, Core change). */
    private fun closeInkLocked() {
        inkGeneration++; inkEditor = null; inkScope = null; inkState.value = InkView()
        sourcesGeneration++; sourcesState.value = LabSourcesView()   // the source list and any PIN prompt close with the Lab
        explanationsGeneration++; explanationsState.value = LabExplanationsView()   // and the explanations on screen
        notesSession.retire(); notesState.value = LabNotesView()   // and the notes, with their pending request IDs
    }

    private fun sourcesCurrent(client: CoreApi, generation: Int) = api === client && generation == synchronized(inkLock) { sourcesGeneration }

    private fun notesCurrent(client: CoreApi, generation: Int) = api === client && generation == synchronized(inkLock) { notesSession.generation }

    /** Under inkLock: the open notebook is [id]; notes of any other notebook are retired and cleared from the screen (LNS6). */
    private fun followNotebookLocked(id: String?): Boolean = notesSession.follow(id).also { if (it) notesState.value = LabNotesView() }

    /**
     * LNS6: a currentness check and the notes change it allows, in one inkLock commit, the lock the Lab closes and switches notebook
     * under. Nothing a retired request does can reach a newer view.
     */
    private fun publishNotesIfCurrent(client: CoreApi, generation: Int, change: (LabNotesView) -> LabNotesView) =
        synchronized(inkLock) { if (notesCurrent(client, generation)) notesState.update(change) }

    /** Under inkLock: admits a notes request captured for [captured] only if it is still the open notebook (LNS6). */
    private fun admitNotesLocked(captured: String): LabNotesSession.Admission? =
        notesSession.admit(captured, InkStore.notebookId(getApplication()))?.also { if (it.cleared) notesState.value = LabNotesView() }

    /** The open notebook as Core last confirmed it, or null when it isn't fully synced: an ask names an exact revision of Core's copy. */
    private fun syncedNotebook(): Triple<String, InkSyncState, InkDocument>? {
        val app = getApplication<Application>()
        val (id, document, ops) = synchronized(inkLock) {
            val editor = currentEditor(inkGeneration) ?: return null
            Triple(InkStore.notebookId(app) ?: return null, editor.document.copy(), editor.operations)
        }
        val sync = InkStore.readSync(app)
        return if (LabNotesPolicy.askReady(sync, ops)) Triple(id, sync, document) else null
    }

    /** Re-judges the listed notes against the drawing as it is now, after an edit, a sync or a reconciliation. */
    private fun refreshNotesRevision() {
        notesFence.publish { revision -> notesState.update { if (it.shown) it.copy(revision = revision) else it } }
    }

    /** Lists the open notebook's AI notes. Only with confirmed Lab access, online and unlocked. */
    fun loadNotes() {
        val client = api ?: return
        if (state.value.lab != LabStatus.Granted || locked() || notesState.value.loading || notesState.value.busy) return
        val (id, _, _) = syncedNotebook() ?: run { notesState.update { it.copy(shown = true, notice = NOT_SYNCED) }; return }
        // LNS6: an id captured before a switch of notebook is dropped here; it never changes which notebook the notes follow.
        // Admission and the loading flag commit together: a switch can't land between them and leave the new notebook "loading".
        val (generation, changes) = synchronized(inkLock) {
            admitNotesLocked(id)?.let { admitted -> notesState.update { it.copy(shown = true, loading = true, notice = null) }; admitted.generation to notesChanges }
        } ?: return
        viewModelScope.launch(Dispatchers.IO) {
            try {
                val list = client.labNotes(locked(), id)
                // An ask or decision that finished meanwhile is newer than this list: keep it, and drop the list. The revision is the
                // one current at this publication, never one read before an edit that happened meanwhile.
                notesFence.publish { revision ->
                    synchronized(inkLock) {
                        if (notesCurrent(client, generation)) notesState.update {
                            if (changes == notesChanges) it.copy(loading = false, notes = list, revision = revision) else it.copy(loading = false, revision = revision)
                        }
                    }
                }
            } catch (error: Exception) { noteFailed(client, generation, error) }
        }
    }

    fun startSelecting() { if (!notesState.value.busy) notesState.update { it.copy(selecting = true, box = null, selected = emptyList(), notice = null) } }
    fun cancelSelecting() { if (!notesState.value.busy) notesState.update { it.copy(selecting = false, box = null, selected = emptyList()) } }

    /** Picks the owner strokes wholly inside the dragged box. Nothing is sent. */
    fun selectBox(box: InkBox) {
        val document = synchronized(inkLock) { currentEditor(inkGeneration)?.document?.copy() } ?: return
        notesState.update { it.copy(box = box, selected = LabNotesPolicy.selected(document, box).map { s -> s.id }) }
    }

    /** One question about the selection: a PNG of the selected strokes, the question and the revision Core holds. */
    fun askNotes(question: String) {
        val client = api ?: return
        val view = notesState.value
        if (state.value.lab != LabStatus.Granted || locked() || view.busy || view.loading) return
        val (id, sync, document) = syncedNotebook() ?: run { notesState.update { it.copy(notice = NOT_SYNCED) }; return }
        val strokes = view.selected.mapNotNull { document.stroke(it) }.filter { it.layer == InkLayer.Owner && it in document.visible }
        val box = LabNotesPolicy.bounds(strokes)
        if (box == null || !LabNotesPolicy.askable(question, strokes)) return
        // LNS6: a selection or note from a notebook that has since been switched away from is not acted on.
        val key = LabNotesPolicy.askKey(id, sync.revision, strokes.map { it.id }, question)
        // Admission, the request ID and the busy flag commit together under inkLock.
        val (generation, actionInk, requestId) = synchronized(inkLock) {
            admitNotesLocked(id)?.takeIf { !it.cleared }?.let { admitted ->
                val claimed = pendingAsks.claim(key); notesState.update { it.copy(busy = true, notice = null) }
                Triple(admitted.generation, inkGeneration, claimed)
            }
        } ?: return
        viewModelScope.launch(Dispatchers.IO) {
            try {
                val image = android.util.Base64.encodeToString(LabSelectionImage.png(strokes, box), android.util.Base64.NO_WRAP)
                val result = client.labAsk(locked(), id, LabAskBody(requestId, sync.incarnation!!, sync.revision, strokes.map { it.id }, question.trim(), image,
                    LabNoteAnchorDto(box.left, box.top, box.width, box.height)))
                pendingAsks.release(key, requestId)
                notesFence.publish { revision ->
                    synchronized(inkLock) {
                        if (notesCurrent(client, generation)) {
                            notesChanges++
                            notesState.update { v ->
                                v.copy(busy = false, selecting = result.state != "Stored" && v.selecting, box = null, selected = emptyList(), notice = LabNotesPolicy.outcome(result),
                                    notes = result.note?.let { n -> v.notes.filter { it.id != n.id } + n } ?: v.notes, revision = revision)
                            }
                        }
                    }
                }
            } catch (error: Exception) {
                // A refusal is final for this request; only an unreachable Core keeps its ID for a retry.
                if (LabNotesPolicy.failure(error, revoked(error)) != LabNoteFailure.Retry) pendingAsks.release(key, requestId)
                noteFailed(client, generation, error, NoteAction(id, sync.revision, actionInk))
            }
        }
    }

    /** Accept, reject or undo one note. Core re-checks everything; the operation ID is kept until it answers. */
    fun decideNote(note: LabNoteDto, decision: LabNoteDecision) {
        val client = api ?: return
        if (state.value.lab != LabStatus.Granted || locked() || notesState.value.busy || notesState.value.loading) return
        val id = InkStore.notebookId(getApplication()) ?: return
        // LNS2: Accept and Undo only against the drawing the note was written for, as Core holds it now. Reject is always offered.
        if (decision != LabNoteDecision.Reject && notesFence.current() != note.proposedAgainstRevision) {
            notesFence.publish { revision -> notesState.update { it.copy(notice = DRAWING_MOVED, revision = revision) } }; return
        }
        // LNS6: a selection or note from a notebook that has since been switched away from is not acted on.
        val key = "${note.id}:${decision.wire}:${note.revision}"
        // Admission, the operation ID and the busy flag commit together under inkLock.
        val (generation, actionInk, operation) = synchronized(inkLock) {
            admitNotesLocked(id)?.takeIf { !it.cleared }?.let { admitted ->
                val claimed = pendingDecisions.claim(key); notesState.update { it.copy(busy = true, notice = null) }
                Triple(admitted.generation, inkGeneration, claimed)
            }
        } ?: return
        viewModelScope.launch(Dispatchers.IO) {
            try {
                val result = client.labDecide(locked(), id, note.id, LabNoteDecisionBody(operation, decision.wire, note.revision))
                pendingDecisions.release(key, operation)
                synchronized(inkLock) {
                    if (notesCurrent(client, generation)) {
                        notesChanges++
                        notesState.update { v ->
                            v.copy(busy = false, notes = result.note?.let { n -> v.notes.map { if (it.id == n.id) n else it } } ?: v.notes.filter { it.id != note.id })
                        }
                    }
                }
            } catch (error: Exception) {
                if (LabNotesPolicy.failure(error, revoked(error)) != LabNoteFailure.Retry) pendingDecisions.release(key, operation)
                noteFailed(client, generation, error, NoteAction(id, note.proposedAgainstRevision, actionInk))
            }
        }
    }

    /** The drawing a refused ask or decision was made against, and the ink generation it belonged to (LNS5). */
    private data class NoteAction(val notebook: String, val revision: Long, val inkGeneration: Int)

    private fun noteRecovery(client: CoreApi, generation: Int, action: NoteAction) = LabNoteRecovery(notesFence,
        read = { client.labNotebook(locked(), it).revision },
        classify = { LabNotesPolicy.failure(it, revoked(it)) },
        authority = { labRefused(client, it) },
        stillCurrent = {
            notesCurrent(client, generation) && synchronized(inkLock) { inkGeneration == action.inkGeneration } &&
                InkStore.notebookId(getApplication()) == action.notebook
        },
        present = { outcome, revision ->
            notesState.update { it.copy(loading = false, busy = false, revision = revision, notice = when (outcome) {
                LabNoteRecovery.Outcome.Ahead -> CORE_NEWER
                LabNoteRecovery.Outcome.Gone -> GONE
                else -> DRAWING_MOVED
            }) }
        },
        // The action's own ink generation: inkSyncNotice does nothing for a generation that has been replaced.
        conflict = { inkSyncNotice(action.inkGeneration, CORE_NEWER, conflict = true) },
        lifecycle = inkLock)   // closeInkLocked runs under inkLock: the check and the effects can't straddle a close

    private suspend fun noteFailed(client: CoreApi, generation: Int, error: Exception, action: NoteAction? = null) {
        if (error is CancellationException) throw error
        when (LabNotesPolicy.failure(error, revoked(error))) {
            LabNoteFailure.Revoke, LabNoteFailure.GrantLost, LabNoteFailure.Locked -> labRefused(client, error)
            LabNoteFailure.Gone -> publishNotesIfCurrent(client, generation) { it.copy(loading = false, busy = false, notice = error.message ?: GONE) }
            // LNS2: a 409 means Core holds a newer drawing; re-judge the notes so the obsolete offer goes, not just a notice.
            // Not every 409 is a moved drawing, so Core's own notebook revision decides, through LabNoteRecovery (LNS2, LNS4, LNS5).
            LabNoteFailure.DrawingChanged ->
                if (action != null) noteRecovery(client, generation, action).afterRefusal(action.notebook, action.revision)
                else notesFence.publish { current ->   // fence, then inkLock
                    publishNotesIfCurrent(client, generation) { it.copy(loading = false, busy = false, notice = error.message ?: DRAWING_MOVED, revision = current) }
                }
            LabNoteFailure.Refused -> publishNotesIfCurrent(client, generation) { it.copy(loading = false, busy = false, notice = error.message ?: REFUSED) }
            LabNoteFailure.Retry -> publishNotesIfCurrent(client, generation) { it.copy(loading = false, busy = false, notice = LabSourcesReducer.UNREACHABLE) }
        }
    }

    /** Reads the source registry from Core. Only with confirmed Lab access, online and unlocked. */
    fun loadSources() {
        val client = api ?: return
        if (state.value.lab != LabStatus.Granted || locked() || sourcesState.value.loading || sourcesState.value.busy) return
        val generation = synchronized(inkLock) { sourcesGeneration }
        sourcesState.update { it.copy(shown = true, loading = true, notice = null) }
        viewModelScope.launch(Dispatchers.IO) {
            try {
                val list = client.labSources(locked())
                if (sourcesCurrent(client, generation)) sourcesState.update { LabSourcesReducer.refreshed(it, list) }
            } catch (error: Exception) { sourceFailed(client, generation, error) }
        }
    }

    /** Reads what has been stored for one source (ADR 0047). Manifests only; no PIN is needed to read. */
    fun loadSourceVersions(source: LabSourceDto) {
        val client = api ?: return
        if (state.value.lab != LabStatus.Granted || locked() || sourcesState.value.loading || sourcesState.value.busy) return
        val generation = synchronized(inkLock) { sourcesGeneration }
        sourcesState.update { it.copy(loading = true, notice = null) }
        viewModelScope.launch(Dispatchers.IO) {
            try {
                val view = client.labSourceVersions(locked(), source.key)
                if (sourcesCurrent(client, generation)) sourcesState.update { it.copy(loading = false, versions = it.versions + (source.key to view)) }
            } catch (error: Exception) { sourceFailed(client, generation, error) }
        }
    }

    /** Reads one source's notes (ADR 0054). Core shows each excerpt and link only while the source's permission allows it. */
    fun loadSourceNotes(source: LabSourceDto) {
        val client = api ?: return
        if (state.value.lab != LabStatus.Granted || locked() || sourcesState.value.loading || sourcesState.value.busy) return
        val generation = synchronized(inkLock) { sourcesGeneration }
        sourcesState.update { it.copy(loading = true, notice = null) }
        viewModelScope.launch(Dispatchers.IO) {
            try {
                val page = client.labSourceNotes(locked(), source.key)
                if (sourcesCurrent(client, generation)) sourcesState.update { it.copy(loading = false, notes = it.notes + (source.key to page)) }
            } catch (error: Exception) { sourceFailed(client, generation, error) }
        }
    }

    /**
     * Adds a video note to a source: the owner's text, the video's address and a time. Checked here only for shape; Core checks the
     * address is under the source and the time is in bounds. The request id is kept until Core answers, so a retry after a lost
     * answer finds the same note; a refusal Core explains (400 or 409) shows its words.
     */
    fun addVideoNote(source: LabSourceDto, text: String, url: String, time: String) {
        val client = api ?: return
        if (state.value.lab != LabStatus.Granted || locked() || sourcesState.value.loading || sourcesState.value.busy) return
        LabSourceNotesPolicy.problem(text, url, time)?.let { problem -> sourcesState.update { it.copy(notice = problem) }; return }
        val seconds = LabSourceNotesPolicy.seconds(time)!!
        val pending = LabSourceNotesReducer.pendingFor(sourcesState.value, source.key, text, url, seconds) { java.util.UUID.randomUUID().toString() }
        val generation = synchronized(inkLock) { sourcesGeneration }
        sourcesState.update { it.copy(busy = true, notice = null, pendingNote = pending) }
        viewModelScope.launch(Dispatchers.IO) {
            try {
                client.labAddVideoNote(locked(), source.key, LabSourceVideoNoteBody(pending.requestId, text.trim(), url.trim(), seconds))
                if (!sourcesCurrent(client, generation)) return@launch
                val page = client.labSourceNotes(locked(), source.key)
                if (sourcesCurrent(client, generation)) sourcesState.update { LabSourceNotesReducer.added(it, source, page, pending) }
            } catch (error: Exception) {
                if (error is CancellationException) throw error
                if (error is CoreHttpException && LabSourceNotesReducer.explainedByCore(error.status) && !revoked(error)) {
                    // Core refused this exact note and explained why: a changed note gets a new request id.
                    if (sourcesCurrent(client, generation)) sourcesState.update { LabSourceNotesReducer.refusedByCore(it, error.message) }
                } else sourceFailed(client, generation, error)
            }
        }
    }

    /**
     * ADR 0058: loads the explanation catalogue after Lab access is confirmed (never as part of the access check). With access
     * granted it reads Core and saves the public catalogue on this phone; offline it shows only the saved public examples. Fenced by
     * its own generation, so an answer that arrives after the Lab closed, locked or changed Core is dropped.
     */
    fun loadExplanations() {
        val client = api ?: return
        val status = state.value.lab
        if (state.value.mode != AppMode.Lab || !LabModePolicy.usable(status) || locked()) return
        val generation = synchronized(inkLock) { explanationsGeneration }
        val cacheGeneration = publicLessons.generation()
        viewModelScope.launch(Dispatchers.IO) {
            val view = if (status == LabStatus.Offline) LabExplanationsView(publicLessons.read(), LabExplanationsView.OFFLINE)
            else try {
                val lessons = client.labExplanations(locked())
                runCatching { publicLessons.save(lessons, cacheGeneration) }   // a wipe since then wins: nothing is saved
                LabExplanationsView(lessons)
            } catch (error: Exception) {
                if (error is CancellationException) throw error
                // LEP-M1: only a loss of authority (revoked, the Lab grant gone, or Core's explicit "locked") closes the Lab; anything else,
                // including a 403 without Core's Lab reason, keeps the Lab open and shows the saved public examples.
                if (LabExplanationsView.authorityLoss(error, revoked(error))) { labRefused(client, error); return@launch }
                LabExplanationsView(publicLessons.read(), LabExplanationsView.NOT_REFRESHED)
            }
            // LEP-M2: the currentness check and the publication happen under the same lock that closes the Lab.
            synchronized(inkLock) { if (api === client && generation == explanationsGeneration && !locked()) explanationsState.value = view }
        }
    }

    /** LEP-H1: records what to export before the "save as" screen opens. False when an export is already pending or running. */
    fun requestVideoExport(lesson: LabExplanation, narrated: Boolean, reducedMotion: Boolean): Boolean {
        if (videoPending != null || videoState.value.exporting || locked() || state.value.mode != AppMode.Lab) return false
        videoPending = LabPendingVideoExport(lesson, narrated, reducedMotion)
        videoState.value = LabVideoExportView(pending = true)
        return true
    }

    /**
     * LEP-H1: the "save as" screen returned. With a document, wait (bounded) for the access check that runs on returning to the app,
     * then start only if the phone is unlocked, in Lab mode and the Lab is usable; otherwise delete the empty document it created.
     */
    fun onVideoDocument(uri: Uri?) {
        val pending = videoPending; videoPending = null
        if (uri == null) { videoState.value = LabVideoExportView(); return }
        // LEP-M3: the wait is tracked in videoJob, and a cancelled wait still discards the document (see LabVideoExportPolicy.settle).
        videoJob = viewModelScope.launch {
            LabVideoExportPolicy.settle(
                awaitGate = {
                    withTimeoutOrNull(LabVideoExportPolicy.SETTLE_MILLIS) {
                        state.first { LabVideoExportPolicy.gate(pending != null, locked(), it.mode, it.lab) != LabExportGate.Wait }
                    }
                    LabVideoExportPolicy.gate(pending != null, locked(), state.value.mode, state.value.lab)
                },
                discard = { discardVideoDocument(uri) },
                run = { runVideoExport(checkNotNull(pending), uri) },
                publish = { videoState.value = it })
        }
    }

    fun cancelVideoExport() { videoJob?.cancel() }

    /** LEP-M3: ends any export. A running or waiting one is cancelled (its finally cleans up); a request on the picker is dropped. */
    private fun endVideoExport() {
        videoPending = null
        val job = videoJob
        if (job != null && job.isActive) job.cancel() else if (videoState.value.pending) videoState.value = LabVideoExportView()
    }

    private suspend fun discardVideoDocument(uri: Uri): Boolean = withContext(NonCancellable + Dispatchers.IO) {
        runCatching { android.provider.DocumentsContract.deleteDocument(getApplication<Application>().contentResolver, uri) }.getOrDefault(false)
    }

    private suspend fun runVideoExport(request: LabPendingVideoExport, uri: Uri) {
        val context = getApplication<Application>()
        videoState.value = LabVideoExportView(exporting = true)
        val directory = java.io.File(context.cacheDir, "lab-video-${UUID.randomUUID()}")
        var published = false; var message = ""
        try {
            check(directory.mkdir())
            val file = LabVideoExport.render(context, request.lesson, request.narrated, request.reducedMotion, directory) { text ->
                videoState.update { it.copy(progress = text) }
            }
            withContext(Dispatchers.IO) {
                check(!locked()) { "Unlock and export again." }
                context.contentResolver.openOutputStream(uri, "wt")?.use { output ->
                    file.inputStream().use { input ->
                        val bytes = ByteArray(32_768)
                        while (true) {
                            currentCoroutineContext().ensureActive(); check(!locked()) { "Export stopped because this device locked." }
                            val count = input.read(bytes); if (count < 0) break
                            output.write(bytes, 0, count)
                        }
                    }
                } ?: error("The chosen file could not be opened.")
            }
            published = true
            message = "${if (request.narrated) "Narrated" else "Caption-only"} video saved. It can be played offline."
        } catch (error: CancellationException) { message = LabVideoExportPolicy.CANCELLED; throw error }
        catch (error: Exception) { message = error.message ?: "Video export failed. No paid fallback was used." }
        finally {
            withContext(NonCancellable + Dispatchers.IO) {
                directory.deleteRecursively()
                // Never keep a partial file as a completed lesson; a provider that refuses the delete is reported.
                if (!published && !discardVideoDocument(uri)) message = LabVideoExportPolicy.REMOVE_INCOMPLETE
            }
            videoState.value = LabVideoExportView(message = message)
        }
    }

    /** Opens the PIN prompt for one action. Nothing is sent until the PIN is entered. */
    fun askSourceAction(source: LabSourceDto, action: LabSourceAction) {
        if (state.value.lab != LabStatus.Granted || sourcesState.value.busy) return
        sourcesState.update { it.copy(pending = LabPendingAction(source.key, source.name, action, source.revision), promptNotice = null, notice = null) }
    }

    fun cancelSourceAction() { if (!sourcesState.value.busy) sourcesState.update { it.copy(pending = null, promptNotice = null) } }

    /**
     * Sends the pending action: a challenge for exactly it, then the action with that challenge and the PIN. The PIN is passed
     * straight into the one request body and kept nowhere else; it is never written to state, preferences or logs.
     */
    fun confirmSourceAction(pin: String) {
        val client = api ?: return
        val pending = sourcesState.value.pending ?: return
        if (sourcesState.value.busy || state.value.lab != LabStatus.Granted || locked() || !LabSourcesPolicy.pinShaped(pin)) return
        val generation = synchronized(inkLock) { sourcesGeneration }
        sourcesState.update { it.copy(busy = true, promptNotice = null) }
        viewModelScope.launch(Dispatchers.IO) {
            try {
                val challenge = client.labSourceChallenge(locked(), pending.key, LabSourceChallengeBody(pending.action.wire, pending.revision))
                if (!sourcesCurrent(client, generation)) return@launch
                val updated = client.labSourceAction(locked(), pending.key, LabSourceActionBody(pending.action.wire, pending.revision, challenge.token, pin))
                if (sourcesCurrent(client, generation)) sourcesState.update { LabSourcesReducer.applied(it, updated) }
            } catch (error: Exception) { sourceFailed(client, generation, error) }
        }
    }

    private fun sourceFailed(client: CoreApi, generation: Int, error: Exception) {
        if (error is CancellationException) throw error   // a cancelled coroutine is not a refusal from Core
        when (val kind = LabSourcesPolicy.failure(error, revoked(error))) {
            LabSourceFailure.Revoke, LabSourceFailure.GrantLost, LabSourceFailure.Locked -> labRefused(client, error)
            else -> if (sourcesCurrent(client, generation)) sourcesState.update { LabSourcesReducer.refused(it, kind, (error as? CoreHttpException)?.message) }
        }
    }
    private fun closeInk() = synchronized(inkLock) { closeInkLocked() }

    /** Deletes the local notebook, its identity and key (known grant loss, revocation, Core erasure, disconnect). */
    private fun wipeInk(): Boolean = synchronized(inkLock) {
        closeInkLocked()
        endVideoExport()   // LEP-H1/M3: revocation, grant loss or disconnect ends an export; its finally deletes the partial file
        labConfirmed = null
        publicLessons.clear()   // ADR 0058: the saved public examples go with the rest of this phone's Lab data
        InkStore.wipe(getApplication()).also { done ->
            inkCleanupPending = !done
            if (!done) inkState.value = InkView(notice = CLEANUP_FAILED)
        }
    }

    /** INK5: leaving the app (including locking the phone) closes the Lab and voids any pending or cached access answer. */
    fun onBackground() {
        // LEP-H1: a rendering export stops when the app leaves the foreground; a request waiting on the "save as" screen is kept.
        if (LabVideoExportPolicy.cancelOnBackground(videoState.value.exporting)) videoJob?.cancel()
        synchronized(inkLock) { labCheck++; closeInkLocked() }
        if (state.value.mode == AppMode.Lab) mutable.update { it.copy(lab = null) }
    }

    /** INK5: back in the foreground, the Lab asks Core again before anything opens. */
    fun onForeground() { if (state.value.connected && state.value.mode == AppMode.Lab) checkLab() }

    /** Ask Core whether this device may use the Lab, reporting the current lock state. A locked phone is not asked at all. */
    fun checkLab() {
        // INK5: every check (including the early returns below) supersedes all earlier ones.
        val check = synchronized(inkLock) { ++labCheck }
        val client = api ?: run { closeInk(); mutable.update { it.copy(lab = LabStatus.Unreachable) }; return }
        if (locked()) { closeInk(); mutable.update { it.copy(lab = LabStatus.Locked) }; return }
        mutable.update { it.copy(lab = LabStatus.Checking) }
        closeInk()   // hidden while checking; reopened only after a fresh "granted"
        viewModelScope.launch {
            var grantLost = false
            var networkFailure = false
            val status = try { if (client.labAccess(keyguardLocked = locked()).granted) LabStatus.Granted else LabStatus.NotGranted }
                catch (error: Exception) {
                    if (error is CancellationException) throw error
                    // A loss of authority (revoked credential, erased or changed Core data) goes through the existing
                    // revocation: stop voice, clear the connection, mark privacy revoked.
                    grantLost = LabModePolicy.knownGrantLoss(error)
                    networkFailure = LabModePolicy.networkFailure(error)
                    LabModePolicy.statusFor(error, revoked(error)) ?: run { revoke(client, CompanionAccessPolicy.eraseLegacyFor(error)); return@launch }
                }
            // A superseded check (a newer one started, or the connection changed) never applies its result.
            if (api !== client || check != synchronized(inkLock) { labCheck }) return@launch
            // INK1: a known loss of the Lab grant clears Lab data on this phone; ordinary audio and legacy drafts are untouched.
            // A temporary lock or an uncertain answer keeps the encrypted ink, hidden.
            if (grantLost) wipeInk()
            // Offline drawing: remember when this connection last confirmed access (monotonic clock, in memory only, so a cold start
            // always needs a real check); a later network-only failure within the window keeps the notebook usable, unsynced.
            val now = android.os.SystemClock.elapsedRealtime()
            if (status == LabStatus.Granted) labConfirmed = client to now
            // OFFLINE2: Core's own "not granted" ends any earlier confirmation, so a later network drop can't reopen the notebook.
            if (status == LabStatus.NotGranted) labConfirmed = null
            val confirmedAt = labConfirmed?.takeIf { it.first === client }?.second
            // INK5: a "granted" (or offline) answer is never published for a phone that is locked now.
            mutable.update { it.copy(lab = LabModePolicy.published(LabModePolicy.offline(status, networkFailure, confirmedAt, now), locked())) }
        }
    }
    fun sendHandoff(target: CompanionHandoffTarget) = work { client ->
        check(!locked()) { "Unlock before moving a conversation." }
        val session = mutable.value.handoffs?.activeSessionId ?: error("Start a conversation on this phone first.")
        val key = "$session:${target.deviceId}"
        val operation = handoffOperation?.takeIf { it.first == key }?.second ?: UUID.randomUUID().toString().also { handoffOperation = key to it }
        val view = client.send(CoreCompanionRoutes.VOICE_HANDOFF, CompanionHandoffRequest(deviceId, "start", session,
            targetDeviceId = target.deviceId, requestId = operation, locked = false), CompanionHandoffView::class.java)
        handoffOperation = null; if (api === client) mutable.update { it.copy(handoffs = view, notice = "Waiting for the other device to accept. Keep this voice connection open.") }
    }
    fun acceptHandoff(offer: CompanionHandoffItem, start: () -> Unit) = work { client ->
        HandoffTransfer(deviceId) { request -> client.send(CoreCompanionRoutes.VOICE_HANDOFF, request, CompanionHandoffView::class.java) }.accept(offer, ::locked)
        check(api === client && !locked()) { "Connection or lock state changed. Accept again when ready." }
        acceptedSession = offer.sessionId
        mutable.update { it.copy(busy = false) }; start()
    }
    fun declineHandoff(offer: CompanionHandoffItem) = work { client ->
        val view = HandoffTransfer(deviceId) { request -> client.send(CoreCompanionRoutes.VOICE_HANDOFF, request, CompanionHandoffView::class.java) }.decline(offer, locked())
        if (acceptedSession == offer.sessionId) acceptedSession = null
        if (api === client) mutable.update { it.copy(handoffs = view, notice = "Conversation transfer cancelled.") }
    }
    private val prefs = application.getSharedPreferences("installation", 0)
    private var deviceId = prefs.getString("id", null) ?: ("android-" + UUID.randomUUID()).also { prefs.edit().putString("id", it).apply() }
    init {
        application.cacheDir.listFiles()?.filter { it.name.startsWith("answer-") }?.forEach { it.delete() }
        vault.read()?.let { connect(it.url, it.token, it.certificateSha256) }
    }

    fun offerPairing(encoded: String) {
        runCatching {
            val parsed = Provisioning.parse(encoded)
            offer = parsed
            mutable.update { it.copy(pairingOffered = true, pairingHost = URI(parsed.url).rawAuthority,
                certificateTrust = CertificatePin.trustLabel(parsed.certificateSha256, connected = false), notice = "") }
        }.onFailure {
            offer = null
            mutable.update { it.copy(pairingOffered = false, pairingHost = null, certificateTrust = connection?.let { saved -> CertificatePin.trustLabel(saved.certificateSha256) },
                notice = "Pairing details were invalid. Send them again from your trusted Core computer.") }
        }
    }
    private var qrOffer: QrPairingOffer? = null
    fun offerQrPairing(link: String) {
        runCatching { QrPairing.parse(link) }.onSuccess { parsed ->
            qrOffer = parsed; offer = null
            mutable.update { it.copy(pairingOffered = true, pairingHost = parsed.host, certificateTrust = CertificatePin.trustLabel(null, connected = false), notice = "") }
        }.onFailure { error ->
            qrOffer = null
            mutable.update { it.copy(pairingOffered = offer != null, notice = error.message ?: "This is not a JARVIS pairing code.") }
        }
    }
    fun acceptPairing() {
        val scanned = qrOffer
        if (scanned == null) { offer?.let { connect(it.url, it.token, it.certificateSha256) }; return }
        if (mutable.value.busy) return
        viewModelScope.launch {
            mutable.update { it.copy(busy = true, notice = "") }
            try {
                val (saved, assigned) = QrPairing.exchange(scanned, deviceId, "Android ${Build.MODEL}")
                qrOffer = null; deviceId = assigned; prefs.edit().putString("id", assigned).apply()
                connect(saved.url, saved.token, null)
            } catch (error: Exception) {
                if (error is CancellationException) throw error
                mutable.update { it.copy(busy = false, notice = error.message ?: "Pairing failed. Try a new code.") }
            }
        }
    }
    fun connect(url: String, token: String, pin: String? = null) {
        if (vault.read() != SavedConnection(url.trim().trimEnd('/'), token.trim(), pin)) { stopAudio(); publicLessons.clear() }
        api?.invalidate(); viewModelScope.coroutineContext.cancelChildren(); api = null; connection = null; preparationId = null; acceptedSession = null; handoffOperation = null
        viewModelScope.launch {
            val offeredTrust = offer?.let { CertificatePin.trustLabel(it.certificateSha256, connected = false) }
            val offeredHost = offer?.let { URI(it.url).rawAuthority }
            mutable.value = ScreenState(busy = true, pairingOffered = offer != null, certificateTrust = offeredTrust, pairingHost = offeredHost, mode = savedMode())
            var client: CoreApi? = null
            try {
                require(token.isNotBlank()) { "Enter the Core connection key." }
                val saved = SavedConnection(CoreAddress.validate(url), token.trim(), pin)
                client = CoreApi(saved.url, saved.token, saved.certificateSha256); api = client; connection = saved
                val privacy = client.get(CoreCompanionRoutes.PRIVACY_STATUS, PrivacyStatus::class.java); client.bindEpoch(privacy.epoch)
                val devices = client.list(CoreCompanionRoutes.DEVICES, DeviceView::class.java)
                if (saved.token.startsWith("jdv1_")) {
                    val enrolled = devices.singleOrNull() ?: error("Ask the owner to enrol this audio companion on Core.")
                    deviceId = enrolled.device.registration.deviceId
                    prefs.edit().putString("id", deviceId).apply()
                }
                val existing = devices.firstOrNull { it.device.registration.deviceId == deviceId }
                if (CompanionRegistrationPolicy.shouldRegister(saved.token.startsWith("jdv1_"), existing != null,
                    existing?.device?.registration?.capabilities?.extra?.contains("audio-only") == true)) {
                    client.send(CoreCompanionRoutes.DEVICES, mapOf("deviceId" to deviceId, "name" to "Android ${Build.MODEL}", "kind" to "AndroidCompanion",
                        "capabilities" to mapOf("canListen" to true, "canSpeak" to true, "hasDisplay" to false, "canControlHome" to false, "extra" to listOf("native-android", "audio-only"))), JsonObject::class.java)
                } else client.send(CoreCompanionRoutes.heartbeat(deviceId), emptyMap<String, String>(), JsonObject::class.java)
                val voice = client.get(CoreCompanionRoutes.VOICE_STATUS, AiCapabilityStatus::class.java)
                vault.save(saved.url, saved.token, saved.certificateSha256); offer = null
                mutable.value = ScreenState(connected = true, url = saved.url, voice = voice, mode = savedMode(),
                    certificateTrust = CertificatePin.trustLabel(saved.certificateSha256),
                    verified = existing?.let { it.device.capabilitiesVerified && "audio-only" in it.device.registration.capabilities.extra } == true,
                    legacyDrafts = LegacyDraftRecovery.available(getApplication(), saved))
                connectionRefreshNeeded = false
                if (savedMode() == AppMode.Lab) checkLab()   // one current access check after a saved-Lab connection
            } catch (error: Exception) {
                if (error is CancellationException) throw error
                if (client != null && revoked(error)) revoke(client, CompanionAccessPolicy.eraseLegacyFor(error))
                else mutable.value = ScreenState(pairingOffered = offer != null, certificateTrust = offeredTrust, pairingHost = offeredHost, mode = savedMode(),
                    notice = CertificatePin.failureMessage(error) ?: if (error is CompanionSetupException) error.message.orEmpty() else "Could not reach Core: ${error.message.orEmpty()}")
            } finally { mutable.update { it.copy(busy = false) } }
        }
    }
    private fun revoked(error: Exception) = error is CorePrivacyException || error is CoreHttpException && error.status == 401
    private fun work(action: suspend (CoreApi) -> Unit) {
        val client = api ?: return
        if (mutable.value.busy) return
        viewModelScope.launch {
            mutable.update { it.copy(busy = true, notice = "") }
            try { action(client) }
            catch (error: Exception) {
                if (error is CancellationException) throw error
                if (revoked(error)) revoke(client, CompanionAccessPolicy.eraseLegacyFor(error))
                else if (api === client) mutable.update { it.copy(
                    notice = CertificatePin.failureMessage(error) ?: error.message ?: "Core could not complete the request.",
                    offline = error is java.io.IOException) }
            } finally { if (api === client) mutable.update { it.copy(busy = false, audioStarting = false) } }
        }
    }
    fun prepareLive(onReady: (String) -> Unit) = work { client ->
        startWithConnectionCheck(start = {
            check(mutable.value.verified) { "Confirm your microphone and earbuds in connection settings first." }
            check(mutable.value.voice?.ready == true) { mutable.value.voice?.detail ?: "Voice is not ready on Core." }
            val id = preparationId ?: UUID.randomUUID().toString().also { preparationId = it }
            client.send(CoreCompanionRoutes.heartbeat(deviceId), emptyMap<String, String>(), JsonObject::class.java)
            try {
                val prepared = client.send(CoreCompanionRoutes.VOICE_PREPARE, CompanionVoiceRequest(id, deviceId, true, locked()), CompanionVoiceSession::class.java)
                preparationId = null; val expected = acceptedSession; acceptedSession = null
                HandoffTransfer.continuePrepared(expected, prepared.sessionId) { onReady(prepared.sessionId) }
            } catch (error: CoreHttpException) { if (error.status in listOf(400, 409)) preparationId = null; throw error }
        }, check = { refreshConnection(client) }, accessRevoked = ::revoked)
    }
    private suspend fun refreshConnection(client: CoreApi): String {
        client.get(CoreCompanionRoutes.PRIVACY_STATUS, PrivacyStatus::class.java)
        client.send(CoreCompanionRoutes.heartbeat(deviceId), emptyMap<String, String>(), JsonObject::class.java)
        val voice = client.get(CoreCompanionRoutes.VOICE_STATUS, AiCapabilityStatus::class.java)
        val device = client.list(CoreCompanionRoutes.DEVICES, DeviceView::class.java).firstOrNull { it.device.registration.deviceId == deviceId }
        check(api === client) { "Core connection changed. Try again on the current connection." }
        val summary = if (voice.ready) "Connected to Core. Voice is ready." else "Connected to Core. ${voice.detail}"
        mutable.update { it.copy(voice = voice, verified = device?.device?.let { enrolled -> enrolled.capabilitiesVerified && "audio-only" in enrolled.registration.capabilities.extra } == true, offline = false) }
        connectionRefreshNeeded = false
        return summary
    }
    fun refresh() = work { client ->
        val summary = refreshConnection(client)
        mutable.update { it.copy(notice = summary) }
    }
    fun verifyAudio() = work { client ->
        val device = client.list(CoreCompanionRoutes.DEVICES, DeviceView::class.java).firstOrNull { it.device.registration.deviceId == deviceId }
        mutable.update { it.copy(verified = device?.device?.capabilitiesVerified == true,
            notice = "Confirm this device's audio on the trusted Core computer, then refresh. The phone cannot verify itself.") }
    }
    suspend fun poll() {
        if (!mutable.value.connected || mutable.value.busy) return
        val client = api ?: return
        try {
            client.get(CoreCompanionRoutes.PRIVACY_STATUS, PrivacyStatus::class.java)
            client.send(CoreCompanionRoutes.heartbeat(deviceId), emptyMap<String, String>(), JsonObject::class.java)
            val handoffs = client.send(CoreCompanionRoutes.VOICE_HANDOFF, CompanionHandoffRequest(deviceId, "poll", locked = locked()), CompanionHandoffView::class.java)
            val refreshed = if (connectionRefreshNeeded && api === client) refreshConnection(client) else null
            if (api === client) { mutable.update { it.copy(offline = false, handoffs = handoffs, notice = refreshed ?: it.notice) }; HandoffNotifications.show(getApplication(), handoffs) }
        } catch (error: Exception) {
            if (error is CancellationException) throw error
            if (revoked(error)) revoke(client, CompanionAccessPolicy.eraseLegacyFor(error))
            else if (api === client) {
                connectionRefreshNeeded = true
                mutable.update { it.copy(offline = true,
                    notice = CertificatePin.failureMessage(error) ?: "Core is unreachable. Voice requires a live connection.") }
            }
        }
    }
    fun reportAudioIssue(message: String) { mutable.update { it.copy(notice = message, audioStarting = false) } }
    fun setAudioStarting(value: Boolean) { mutable.update { it.copy(audioStarting = value) } }
    fun exportLegacy(uri: Uri) {
        val saved = connection ?: return
        val client = api ?: return
        viewModelScope.launch {
            try { client.get(CoreCompanionRoutes.PRIVACY_STATUS, PrivacyStatus::class.java); withContext(Dispatchers.IO) {
                val plain = LegacyDraftRecovery.export(getApplication(), saved)
                getApplication<Application>().contentResolver.openOutputStream(uri, "w")?.use { it.write(plain) } ?: error("The chosen file could not be opened.")
            }; reportAudioIssue("Legacy local drafts exported. Nothing was uploaded or replayed.") }
            catch (error: Exception) { if (error is CancellationException) throw error; if (revoked(error)) revoke(client, CompanionAccessPolicy.eraseLegacyFor(error)) else reportAudioIssue("Export failed; the encrypted originals remain on this phone.") }
        }
    }
    private fun stopAudio() {
        if (LiveVoiceService.state.value.active) getApplication<Application>().startService(Intent(getApplication(), LiveVoiceService::class.java).setAction(LiveVoiceService.STOP))
    }
    private fun revoke(client: CoreApi, eraseLegacy: Boolean) {
        client.invalidate(); if (api !== client) return
        stopAudio(); val saved = connection; api = null; connection = null; preparationId = null; acceptedSession = null; handoffOperation = null
        viewModelScope.coroutineContext.cancelChildren()
        var cleaned = true
        if (eraseLegacy && saved != null) runCatching { LegacyDraftRecovery.eraseIdentity(getApplication(), saved) }.onFailure { cleaned = false }
        if (!wipeInk()) cleaned = false
        if (vault.read()?.let { client.uses(it) } == true) vault.clear()
        mutable.value = ScreenState(privacyRevoked = true, notice = if (cleaned) "Core access changed. Voice stopped; reconnect with the current Core." else "Core access changed. Voice stopped; local legacy-file cleanup needs retry in Settings.")
    }
    fun disconnect() {
        stopAudio(); api?.invalidate(); api = null; connection = null; offer = null; preparationId = null; acceptedSession = null; handoffOperation = null
        viewModelScope.coroutineContext.cancelChildren()
        vault.clear()
        val inkWiped = wipeInk()
        try { LegacyDraftRecovery.eraseAll(getApplication()); check(inkWiped); mutable.value = ScreenState() }
        catch (_: Exception) { mutable.value = ScreenState(notice = "Connection removed, but local legacy files could not be erased. Retry cleanup.") }
    }

    private companion object {
        const val NOT_SYNCED = "Wait until this notebook has synced with Core, then try again."
        const val GONE = "This notebook or note is no longer on Core."
        const val DRAWING_MOVED = "The drawing has changed since this note. You can still reject it."
        const val CORE_NEWER = "Core has a newer version of this drawing. Reload it or merge to act on its notes."
        const val REFUSED = "Core refused that request."
        const val CLEANUP_FAILED = "Lab data couldn't be fully cleared from this phone. The Lab stays closed until it is; check access again to retry."
    }
}
