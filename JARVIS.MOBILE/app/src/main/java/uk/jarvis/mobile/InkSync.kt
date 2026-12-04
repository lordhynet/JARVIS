package uk.jarvis.mobile

import com.google.gson.Gson
import com.google.gson.JsonParseException
import uk.jarvis.mobile.contracts.CoreLabProtocol

/**
 * Lab ink sync with Core. Core keeps one current canvas per notebook (ADR 0043), as bounded JSON it never interprets. The
 * phone uploads a snapshot of its visible strokes plus every removed stroke ID (never removed content), guarded by Core's
 * revision. When Core has moved on, nothing is merged in the background: sync pauses and the owner chooses one of the approved
 * recoveries (reload Core's version, save mine as a copy, or merge). A merge works by stroke ID, refuses when the same ID has
 * different content, and keeps every removal, including removals of strokes this phone never had (SYNC2).
 */
object InkSync {
    private val gson = Gson()

    data class SnapStroke(val id: String = "", val layer: Int = 0, val w: Float = 0f, val c: Int = 0, val p: List<List<Float>> = emptyList())
    data class Snapshot(val v: Int = CoreLabProtocol.CANVAS_VERSION, val strokes: List<SnapStroke> = emptyList(), val removed: List<String> = emptyList())

    fun snapshot(document: InkDocument): Snapshot = Snapshot(
        strokes = document.visible.map { s -> SnapStroke(s.id, s.layer.code, s.widthDp, s.argb, s.points.map { listOf(it.x, it.y, it.pressure, it.millis.toFloat()) }) },
        removed = document.removedIds.sorted())

    /**
     * SYNC4: an upper bound on the canvas's size inside Core's notebook response: 1 byte for characters no JSON encoder escapes,
     * 6 (a \uXXXX escape) for anything else, per UTF-16 unit. Core's serialisation is proven against this in LabAccessTests.
     */
    fun wireBound(canvas: String): Long = canvas.sumOf { c ->
        (if (c in 'a'..'z' || c in 'A'..'Z' || c in '0'..'9' || c in " ,.:-_[]{}") 1 else 6).toLong()
    }

    /** The canvas JSON to upload, or null when Core's response carrying it might exceed what the phone can read back. */
    fun encode(snapshot: Snapshot): String? = gson.toJson(snapshot).takeIf {
        wireBound(it) + CoreLabProtocol.DEVICE_RESPONSE_HEADROOM <= CoreLabProtocol.DEVICE_RESPONSE_BYTES
    }

    /** Parses Core's canvas. Anything that isn't a version-1 snapshot is refused, never partially applied. */
    /**
     * SYNC6: parses Core's canvas strictly. Only a JSON object with an explicit integer "v": 1 and non-null strokes, removed IDs
     * and points is accepted; an empty object ({}) or no canvas is an empty notebook. Anything else (another schema, a missing
     * version, explicit nulls) is refused rather than read as an empty notebook.
     */
    fun decode(canvas: String?): Snapshot {
        if (canvas.isNullOrEmpty()) return Snapshot()
        val unknown = "Core's copy of this notebook isn't in a format this app understands."
        require(canvas.length <= CoreLabProtocol.DEVICE_RESPONSE_BYTES) { "Core's copy is too large for this phone." }
        val root = try { com.google.gson.JsonParser.parseString(canvas) } catch (e: JsonParseException) { null }
        require(root != null && root.isJsonObject) { unknown }
        val obj = root.asJsonObject
        if (obj.size() == 0) return Snapshot()
        val version = obj.get("v")
        require(version != null && version.isJsonPrimitive && version.asJsonPrimitive.isNumber && version.asString == CoreLabProtocol.CANVAS_VERSION.toString()) { unknown }
        // SYNC6-R3: the JSON structure is checked directly, before any Kotlin object exists, so a null or non-numeric value can't
        // reach a non-null field (and its unboxing) at all.
        require(wellFormed(obj)) { unknown }
        val snapshot = try { gson.fromJson(obj, Snapshot::class.java) } catch (e: RuntimeException) { null }
        require(snapshot != null) { unknown }
        return snapshot
    }

    private fun com.google.gson.JsonElement?.isNumber() = this != null && isJsonPrimitive && asJsonPrimitive.isNumber
    private fun com.google.gson.JsonElement?.isString() = this != null && isJsonPrimitive && asJsonPrimitive.isString
    private fun com.google.gson.JsonElement?.isInt() = isNumber() && runCatching { this!!.asJsonPrimitive.asBigDecimal.intValueExact() }.isSuccess

    /** Every stroke is an object with a string ID, numeric layer, width and colour, and points that are 4-number arrays; removed IDs are strings. */
    private fun wellFormed(obj: com.google.gson.JsonObject): Boolean {
        val strokes = obj.get("strokes") ?: com.google.gson.JsonArray()
        val removed = obj.get("removed") ?: com.google.gson.JsonArray()
        if (!strokes.isJsonArray || !removed.isJsonArray) return false
        if (!removed.asJsonArray.all { it.isString() }) return false
        return strokes.asJsonArray.all { element ->
            element.isJsonObject && element.asJsonObject.let { s ->
                s.get("id").isString() && s.get("layer").isInt() && s.get("w").isNumber() && s.get("c").isInt() &&
                    s.get("p")?.isJsonArray == true && s.get("p").asJsonArray.all { point ->
                        point.isJsonArray && point.asJsonArray.size() == 4 && point.asJsonArray.all { it.isNumber() }
                    }
            }
        }
    }

    /**
     * SYNC1-R2: writes a complete replacement notebook to a staged log before anything current changes. Returns null when every
     * operation was durably appended; otherwise deletes the staged file and returns why, leaving the current notebook untouched.
     */
    fun stage(staged: InkLog, ops: List<InkOp>): String? {
        val check = InkDocument()
        return try {
            // SYNC1-R3: an empty replacement (an empty Core notebook, say) is still a real, durable file the commit can move.
            if (ops.isEmpty()) staged.createEmpty()
            for (op in ops) { check.apply(op); staged.append(op) }
            null
        } catch (error: Exception) {
            staged.delete()
            error.message ?: "The replacement notebook couldn't be saved on this phone."
        }
    }

    private fun toStroke(s: SnapStroke): InkStroke {
        val layer = InkLayer.entries.firstOrNull { it.code == s.layer } ?: throw IllegalArgumentException("Unknown ink layer.")
        require(s.p.all { it.size == 4 }) { "Malformed stroke points." }
        return InkStroke(s.id, layer, s.w, s.c, s.p.map { InkPoint(it[0], it[1], it[2], it[3].toInt()) })
    }

    sealed interface Merge {
        data class Ops(val ops: List<InkOp>) : Merge
        data class Conflict(val reason: String) : Merge
    }

    /**
     * The local operations that bring this phone's notebook together with Core's copy, validated against a copy of the document
     * so a bad server copy changes nothing. Strokes and removals from both sides are kept; a stroke removed on either side stays
     * removed. The same stroke ID with different content on each side is a conflict, never silently resolved.
     */
    fun merge(local: InkDocument, server: Snapshot): Merge {
        val trial = local.copy()
        val ops = ArrayList<InkOp>()
        for (s in server.strokes) {
            val theirs = toStroke(s)
            val mine = local.stroke(s.id)
            if (mine != null) {
                if (mine != theirs) return Merge.Conflict("A stroke has different content here and on Core.")
                continue
            }
            if (local.knows(s.id)) continue   // removed here (or learned removed): it stays removed
            val op = InkOp.Add(theirs); trial.apply(op); ops += op
        }
        for (id in server.removed) {
            val visible = trial.visible.firstOrNull { it.id == id }
            val op = when {
                visible != null -> InkOp.Tombstone(id, visible.layer)
                !trial.knows(id) -> InkOp.Removed(id)   // never seen here: remembered so later uploads still carry it
                else -> null
            } ?: continue
            trial.apply(op); ops += op
        }
        return Merge.Ops(ops)
    }

    /** The operations that rebuild Core's copy as a fresh local notebook ("Reload Core's version"). */
    fun rebuild(server: Snapshot): List<InkOp> {
        val fresh = InkDocument()
        return when (val merged = merge(fresh, server)) { is Merge.Ops -> merged.ops; is Merge.Conflict -> error(merged.reason) }
    }

    /** The operations that copy this phone's notebook into a new one ("Save mine as a copy"): visible strokes and removals. */
    fun copyOf(document: InkDocument): List<InkOp> =
        document.visible.map { InkOp.Add(it) } + document.removedIds.sorted().map { InkOp.Removed(it) }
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
