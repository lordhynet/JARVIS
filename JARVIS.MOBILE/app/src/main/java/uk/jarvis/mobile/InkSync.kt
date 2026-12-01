package uk.jarvis.mobile

import com.google.gson.Gson
import com.google.gson.JsonParseException
import uk.jarvis.mobile.contracts.CoreLabProtocol

/**
 * Lab ink sync with Core (slice 4b). Core keeps one current canvas per notebook (ADR 0043), as bounded JSON it never
 * interprets. The phone uploads a snapshot of its visible strokes plus the IDs it removed, guarded by Core's revision. When
 * Core has moved on (another save landed first), the phone reads Core's snapshot and merges by stroke ID, never by position:
 * strokes it doesn't have are added, strokes Core removed are tombstoned locally, and a stroke removed here stays removed.
 * Removed strokes' content is never uploaded, only their IDs.
 */
object InkSync {
    private val gson = Gson()

    data class SnapStroke(val id: String = "", val layer: Int = 0, val w: Float = 0f, val c: Int = 0, val p: List<List<Float>> = emptyList())
    data class Snapshot(val v: Int = 1, val strokes: List<SnapStroke> = emptyList(), val removed: List<String> = emptyList())

    fun snapshot(document: InkDocument): Snapshot = Snapshot(
        strokes = document.visible.map { s -> SnapStroke(s.id, s.layer.code, s.widthDp, s.argb, s.points.map { listOf(it.x, it.y, it.pressure, it.millis.toFloat()) }) },
        removed = document.removedIds.sorted())

    /** The canvas JSON to upload, or null when it is larger than the phone can read back from Core. */
    fun encode(snapshot: Snapshot): String? = gson.toJson(snapshot).takeIf { it.length <= CoreLabProtocol.DEVICE_CANVAS_CHARS }

    /** Parses Core's canvas. Anything that isn't a version-1 snapshot of valid strokes is refused, never partially applied. */
    fun decode(canvas: String?): Snapshot {
        if (canvas.isNullOrEmpty()) return Snapshot()
        require(canvas.length <= CoreLabProtocol.DEVICE_CANVAS_CHARS) { "Core's copy is too large for this phone." }
        val snapshot = try { gson.fromJson(canvas, Snapshot::class.java) } catch (e: JsonParseException) { null }
        require(snapshot != null && snapshot.v == 1) { "Core's copy of this notebook isn't in a format this app understands." }
        return snapshot
    }

    private fun toStroke(s: SnapStroke): InkStroke {
        val layer = InkLayer.entries.firstOrNull { it.code == s.layer } ?: throw IllegalArgumentException("Unknown ink layer.")
        require(s.p.all { it.size == 4 }) { "Malformed stroke points." }
        return InkStroke(s.id, layer, s.w, s.c, s.p.map { InkPoint(it[0], it[1], it[2], it[3].toInt()) })
    }

    /**
     * The local operations that bring this phone up to date with Core's snapshot, validated against a copy of the document
     * so a bad server copy changes nothing. Strokes removed here are not re-added, and strokes added here are kept.
     */
    fun merge(local: InkDocument, server: Snapshot): List<InkOp> {
        val trial = local.copy()
        val ops = ArrayList<InkOp>()
        for (s in server.strokes) {
            if (local.knows(s.id)) continue
            val op = InkOp.Add(toStroke(s)); trial.apply(op); ops += op
        }
        for (id in server.removed) {
            val stroke = trial.visible.firstOrNull { it.id == id } ?: continue
            val op = InkOp.Tombstone(id, stroke.layer); trial.apply(op); ops += op
        }
        return ops
    }
}

/** What this phone knows about its notebook on Core. Persisted with the notebook and wiped with it. */
data class InkSyncState(
    val incarnation: String? = null, val revision: Long = 0, val syncedOps: Int = 0,
    val pendingOperation: String? = null, val pendingOps: Int = -1, val deletedOnCore: Boolean = false)

internal object InkSyncPolicy {
    /** Retries of the same content reuse the operation ID (Core replays it); new content gets a new one. */
    fun operationFor(state: InkSyncState, ops: Int, fresh: () -> String): Pair<String, InkSyncState> =
        if (state.pendingOperation != null && state.pendingOps == ops) state.pendingOperation to state
        else fresh().let { it to state.copy(pendingOperation = it, pendingOps = ops) }

    fun needsSync(state: InkSyncState, ops: Int): Boolean = !state.deletedOnCore && (state.incarnation == null && ops > 0 || ops != state.syncedOps)
}

// Core's Lab notebook JSON (Jarvis.Contracts Lab.cs), as the phone reads and writes it.
data class LabNotebookDto(val id: String = "", val incarnation: String = "", val revision: Long = 0, val title: String = "", val canvas: String? = null)
data class LabMutationDto(val notebookId: String = "", val incarnation: String = "", val revision: Long = 0, val replayed: Boolean = false)
data class LabCreateBody(val operationId: String, val notebookId: String, val title: String, val canvas: String?)
data class LabSaveBody(val operationId: String, val incarnation: String, val baseRevision: Long, val canvas: String)

internal data class InkSyncSnapshot(val generation: Int, val canvas: String?, val ops: Int, val notebookId: String?)
