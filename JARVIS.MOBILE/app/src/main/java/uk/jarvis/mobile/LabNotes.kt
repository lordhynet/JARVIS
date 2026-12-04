package uk.jarvis.mobile

/**
 * AI notes and select-and-ask as the phone sees them (ADR 0050). Core decides everything: this file names what the phone may
 * send and how it reads Core's answers, and picks the owner strokes a selection box covers. Kept pure so it is unit-tested without
 * an Android runtime. Notes are drawn over the ink, never into it: they are their own rows on Core and never part of the canvas.
 */
data class LabNoteAnchorDto(val x: Float = 0f, val y: Float = 0f, val width: Float = 0f, val height: Float = 0f)

/** One AI note. [status] is Core's word: "Proposed", "Accepted" or "Stale". */
data class LabNoteDto(val id: String = "", val incarnation: String = "", val proposedAgainstRevision: Long = 0, val text: String = "",
    val anchor: LabNoteAnchorDto? = null, val status: String = "", val revision: Int = 0, val undoUsed: Boolean = false)

/** One question about part of the notebook: the revision being looked at, the selected owner strokes and a PNG of them. */
data class LabAskBody(val requestId: String, val incarnation: String, val revision: Long, val strokes: List<String>, val question: String,
    val image: String, val anchor: LabNoteAnchorDto?)

/** Core's answer to an ask: what happened and the note it made, if it made one. */
data class LabAskResultDto(val requestId: String = "", val state: String = "", val reason: String? = null, val note: LabNoteDto? = null)

/** One decision on a note. The operation ID is kept until Core answers, so a retry never decides twice. */
data class LabNoteDecisionBody(val operationId: String, val decision: String, val expectedRevision: Int)

data class LabNoteDecisionResultDto(val noteId: String = "", val decision: String = "", val note: LabNoteDto? = null, val replayed: Boolean = false)

enum class LabNoteDecision(val wire: String, val label: String) { Accept("Accept", "Accept"), Reject("Reject", "Reject"), Undo("Undo", "Undo") }

/** What a refused note or ask request means for the screen. */
enum class LabNoteFailure { Revoke, GrantLost, Locked, Gone, DrawingChanged, Refused, Retry }

/** A box in the canvas's own coordinates. */
data class InkBox(val left: Float, val top: Float, val right: Float, val bottom: Float) {
    val width get() = right - left
    val height get() = bottom - top
    fun contains(x: Float, y: Float) = x in left..right && y in top..bottom
    companion object {
        /** The box spanned by two corners dragged in either direction. */
        fun spanning(x1: Float, y1: Float, x2: Float, y2: Float) = InkBox(minOf(x1, x2), minOf(y1, y2), maxOf(x1, x2), maxOf(y1, y2))
    }
}

/**
 * LNS1: request and operation IDs kept until Core answers, one per key. A completion releases only the exact ID it was sent with, so
 * an older request finishing after the notes were closed and reopened can never remove a newer request's ID under the same key, and
 * that newer request's retry still replays instead of asking again.
 */
internal class LabPendingIds {
    private val ids = HashMap<String, String>()
    @Synchronized fun claim(key: String): String = ids.getOrPut(key) { java.util.UUID.randomUUID().toString() }
    @Synchronized fun release(key: String, id: String) { if (ids[key] == id) ids.remove(key) }
    @Synchronized fun held(key: String): String? = ids[key]
    @Synchronized fun clear() = ids.clear()
}

/**
 * LNS2: the one place the drawing revision that notes are judged against is decided and published.
 *
 * [local] reads, at that moment, the open notebook and the revision Core confirmed for exactly the drawing on screen, or null while
 * the drawing has unsynced changes. The revision is never captured early and carried to a later write: [publish] reads it and runs
 * the write under one lock, so whichever publication comes last reflects the latest edit, sync or refusal.
 *
 * When Core refuses a note action because its drawing moved on (409), that revision is [contradict]ed for that notebook: the phone's
 * own last-synced number is no longer treated as current, so Accept and Undo are not offered again (a notes-only refresh can't restore
 * them) until the existing reconciliation (reload or merge, then sync) gives this phone a newer revision.
 */
internal class LabNotesFence(private val local: () -> Pair<String, Long>?) {
    private var contradicted: Pair<String, Long>? = null

    @Synchronized fun contradict(notebook: String, revision: Long) {
        val previous = contradicted?.takeIf { it.first == notebook }?.second ?: Long.MIN_VALUE
        contradicted = notebook to maxOf(previous, revision)
    }

    @Synchronized fun current(): Long {
        val (notebook, revision) = local() ?: return LabNotesPolicy.NO_REVISION
        val refused = contradicted?.takeIf { it.first == notebook }?.second
        return if (refused != null && revision <= refused) LabNotesPolicy.NO_REVISION else revision
    }

    @Synchronized fun <T> publish(write: (Long) -> T): T = write(current())
}

/**
 * LNS6: the notes on screen belong to one notebook. [generation] fences every notes request (a result whose generation has moved on is
 * dropped) and the pending request and operation IDs belong to it too. [follow] is told the open notebook whenever the notes are used
 * and after any change of notebook (a copy saved as a new notebook, a fresh start after damage): a different notebook retires
 * everything from the previous one. A failed switch leaves the same notebook open, so nothing is retired. [retire] is the Lab closing.
 * Callers hold the Lab's lifecycle lock (the ViewModel's inkLock).
 */
internal class LabNotesSession {
    var generation = 0; private set
    var notebook: String? = null; private set
    val asks = LabPendingIds()
    val decisions = LabPendingIds()

    fun retire() { generation++; notebook = null; asks.clear(); decisions.clear() }

    /** A notes request admitted for the open notebook: the generation to tag it with, and whether the view had to be cleared. */
    data class Admission(val generation: Int, val cleared: Boolean)

    /**
     * Admits a list, ask or decision captured for [captured] only if that is still [open], the notebook actually open, read under the
     * lifecycle lock. An obsolete capture (taken before a copy or fresh start switched notebook) is refused and changes nothing: it
     * never decides which notebook is followed, never retires the newer notebook's context and never gets a generation.
     */
    fun admit(captured: String, open: String?): Admission? {
        if (open == null || captured != open) return null
        val cleared = follow(open)
        return Admission(generation, cleared)
    }

    /**
     * Returns true when [open] is a different notebook, so the notes view must be cleared. Only for the notebook actually open, read
     * under the lifecycle lock (a committed switch, or [admit] after its check); never for an identity captured earlier.
     */
    fun follow(open: String?): Boolean {
        if (notebook == open) return false
        val switched = notebook != null
        if (switched) retire()
        notebook = open
        return switched
    }
}

/**
 * What follows a 409 on an ask or decision (ADR 0050, LNS2 to LNS5). Not every 409 is a moved drawing, so Core's own notebook
 * revision is read. The calls are injected so the real transitions can be tested:
 *
 * - LNS4: the read can itself fail with a known loss of authority (401 or a privacy change, grant loss, the device locked). That goes
 *   straight to the Lab's existing handler ([authority], which ignores a client that has been replaced) and nothing else happens.
 *   Cancellation propagates. Any other failure leaves Core's revision unknown.
 * - LNS5: every effect (contradiction, the notes' revision and notice, the ink-conflict prompt) is applied only while [stillCurrent]
 *   says the action's own client, notes and ink generations and notebook are still the open ones. The check and all the effects run
 *   holding [lifecycle], the lock under which the Lab is closed, reopened or replaced (the ViewModel's inkLock), inside the fence
 *   (order: fence, then lifecycle). So a retirement either commits before the check (and nothing happens) or waits until the effects
 *   are done; an answer that arrives after a close, reopen, reload or switch changes nothing.
 */
internal class LabNoteRecovery(
    private val fence: LabNotesFence,
    private val read: suspend (notebook: String) -> Long,
    private val classify: (Exception) -> LabNoteFailure,
    private val authority: (Exception) -> Unit,
    private val stillCurrent: () -> Boolean,
    private val present: (Outcome, revision: Long) -> Unit,
    private val conflict: () -> Unit,
    private val lifecycle: Any,
) {
    /** Ahead: Core holds a newer drawing. Unknown: Core couldn't be read. NotMoved: the 409 was about something else. */
    enum class Outcome { Authority, Ahead, Unknown, NotMoved, Gone, Stale }

    suspend fun afterRefusal(notebook: String, revision: Long): Outcome {
        val core = try { read(notebook) } catch (error: Exception) {
            if (error is kotlin.coroutines.cancellation.CancellationException) throw error
            when (classify(error)) {
                LabNoteFailure.Revoke, LabNoteFailure.GrantLost, LabNoteFailure.Locked -> { authority(error); return Outcome.Authority }
                LabNoteFailure.Gone -> return commit(Outcome.Gone, notebook, revision)
                else -> null
            }
        }
        return commit(when { core == null -> Outcome.Unknown; core > revision -> Outcome.Ahead; else -> Outcome.NotMoved }, notebook, revision)
    }

    private fun commit(outcome: Outcome, notebook: String, revision: Long): Outcome = synchronized(fence) { synchronized(lifecycle) {
        if (!stillCurrent()) return Outcome.Stale
        // A revision Core is ahead of, or one that couldn't be confirmed, is withheld until reconciliation (Reject stays).
        if (outcome == Outcome.Ahead || outcome == Outcome.Unknown) fence.contradict(notebook, revision)
        fence.publish { current -> present(outcome, current) }
        if (outcome == Outcome.Ahead) conflict()
        outcome
    } }
}

internal object LabNotesPolicy {
    /** The notes' view of the drawing when it isn't exactly Core's copy (unsynced edits, a sync in flight): no Accept or Undo. */
    const val NO_REVISION = -1L

    /** Whether the open notebook is exactly Core's copy: created there, nothing unsynced, not deleted. Only then is a question asked. */
    fun askReady(sync: InkSyncState, ops: Int): Boolean =
        sync.incarnation != null && !sync.deletedOnCore && sync.pendingOperation == null && !InkSyncPolicy.needsSync(sync, ops)

    /** What identifies one question for keeping its request ID: the notebook, the revision, the sorted selection and the question. */
    fun askKey(notebookId: String, revision: Long, strokes: List<String>, question: String): String =
        listOf(notebookId, revision.toString(), strokes.sorted().joinToString(","), question.trim()).joinToString("\n")

    const val MAX_SELECTED = 500
    const val MAX_QUESTION = 500
    const val MAX_IMAGE_SIDE = 1_024
    const val LABEL = "AI note, not verified"
    const val STALE = "Your drawing changed since this was written."

    /**
     * The owner strokes a selection box covers: a stroke is selected when every one of its points lies inside the box. Only owner
     * strokes can be selected (ADR 0050 §1a); at most [MAX_SELECTED], in drawing order. An empty box selects nothing.
     */
    fun selected(document: InkDocument, box: InkBox): List<InkStroke> {
        if (box.width <= 0f || box.height <= 0f) return emptyList()
        return document.visible.filter { s -> s.layer == InkLayer.Owner && s.points.isNotEmpty() && s.points.all { box.contains(it.x, it.y) } }
            .take(MAX_SELECTED)
    }

    /**
     * The box the selected ink covers, where the note is anchored, or null for nothing selected. It includes the pen's width
     * around every point, so a dot or a straight horizontal or vertical line still has a positive width and height, as Core
     * requires of an anchor (LNPM1).
     */
    fun bounds(strokes: List<InkStroke>): InkBox? {
        val inked = strokes.filter { it.points.isNotEmpty() }
        if (inked.isEmpty()) return null
        fun reach(s: InkStroke) = maxOf(MIN_HALF_WIDTH, s.widthDp / 2f).takeIf { it.isFinite() } ?: MIN_HALF_WIDTH
        return InkBox(
            inked.minOf { s -> s.points.minOf { it.x } - reach(s) }, inked.minOf { s -> s.points.minOf { it.y } - reach(s) },
            inked.maxOf { s -> s.points.maxOf { it.x } + reach(s) }, inked.maxOf { s -> s.points.maxOf { it.y } + reach(s) })
    }

    /** The least ink drawn around a point, so even a hairline stroke covers a box. */
    const val MIN_HALF_WIDTH = 0.5f

    /**
     * The scale that fits the selection into a PNG of at most [MAX_IMAGE_SIDE] on its longer side, never enlarging it, and the
     * resulting width and height (each at least 1). The PNG itself is drawn by the screen.
     */
    fun imageSize(box: InkBox, padding: Float = 8f): Triple<Float, Int, Int> {
        val w = box.width + 2 * padding; val h = box.height + 2 * padding
        val scale = minOf(1f, MAX_IMAGE_SIDE / maxOf(w, h, 1f))
        return Triple(scale, maxOf(1, minOf(MAX_IMAGE_SIDE, Math.round(w * scale))), maxOf(1, minOf(MAX_IMAGE_SIDE, Math.round(h * scale))))
    }

    /** Whether a question can be sent at all. Core alone decides whether it is answered. */
    fun askable(question: String, selected: List<InkStroke>): Boolean = question.trim().length in 1..MAX_QUESTION && selected.isNotEmpty()

    /**
     * The decisions offered for a note, mirroring Core's rules (ADR 0050 §3): accept a proposed note while the drawing is unchanged;
     * reject any note (final); undo an accepted note once while the drawing is unchanged. Offering one decides nothing: Core re-checks.
     */
    fun decisionsFor(note: LabNoteDto, notebookRevision: Long): List<LabNoteDecision> {
        val current = notebookRevision == note.proposedAgainstRevision
        return buildList {
            if (note.status == "Proposed" && current) add(LabNoteDecision.Accept)
            add(LabNoteDecision.Reject)
            if (note.status == "Accepted" && !note.undoUsed && current) add(LabNoteDecision.Undo)
        }
    }

    /**
     * The text shown with a note: its label, and why it's greyed when the drawing has moved on. LNS2: a proposed note is shown as
     * moved on as soon as the current drawing isn't the one it was written against, before Core's own Stale reaches the list.
     */
    fun caption(note: LabNoteDto, currentRevision: Long = note.proposedAgainstRevision): String =
        if (moved(note, currentRevision)) "$LABEL · $STALE" else LABEL

    /** Whether a note is shown greyed: Core marked it Stale, or it is proposed against a drawing that has since changed. */
    fun moved(note: LabNoteDto, currentRevision: Long): Boolean =
        note.status == "Stale" || note.status == "Proposed" && note.proposedAgainstRevision != currentRevision

    /** What a failed ask or decision means. Losses of authority go through the Lab's own paths, as for every other Lab request. */
    fun failure(error: Exception, revoked: Boolean): LabNoteFailure = when {
        revoked -> LabNoteFailure.Revoke
        LabModePolicy.knownGrantLoss(error) -> LabNoteFailure.GrantLost
        error is CoreHttpException && error.status == 403 && error.labRefusal == uk.jarvis.mobile.contracts.CoreLabProtocol.REFUSAL_LOCKED -> LabNoteFailure.Locked
        error is CoreHttpException && error.status in setOf(404, 410) -> LabNoteFailure.Gone
        error is CoreHttpException && error.status == 409 -> LabNoteFailure.DrawingChanged
        error is CoreHttpException && error.status in setOf(400, 403, 503) -> LabNoteFailure.Refused
        else -> LabNoteFailure.Retry
    }

    /** One line for an ask's outcome, from Core's own state and reason. */
    fun outcome(result: LabAskResultDto): String = when (result.state) {
        "Stored" -> "Answered: the note is on your drawing."
        "Discarded" -> result.reason ?: "The answer wasn't kept."
        else -> result.reason ?: "The question wasn't answered."
    }
}
