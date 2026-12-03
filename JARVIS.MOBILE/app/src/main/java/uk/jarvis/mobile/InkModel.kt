package uk.jarvis.mobile

import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.DataOutputStream
import java.util.UUID

/**
 * Lab ink as delta operations (Phase 0 v1.2 supplement §2a and §7): every stroke has a client-generated immutable ID and
 * belongs to a layer; an edit is either "add stroke" or "tombstone stroke ID", never an in-place change. Only the owner layer
 * exists in this slice. Points are in dp, so a notebook looks the same at any screen density.
 */
enum class InkLayer(val code: Int) { Owner(uk.jarvis.mobile.contracts.CoreLabProtocol.CANVAS_OWNER_LAYER) }

data class InkPoint(val x: Float, val y: Float, val pressure: Float, val millis: Int)

data class InkStroke(val id: String, val layer: InkLayer, val widthDp: Float, val argb: Int, val points: List<InkPoint>)

sealed interface InkOp {
    data class Add(val stroke: InkStroke) : InkOp
    data class Tombstone(val strokeId: String, val layer: InkLayer) : InkOp
    // SYNC2: a removal learned from Core for a stroke this phone never had. Kept durably so every later upload still carries it
    // and the stroke can never be re-added from a stale copy.
    data class Removed(val strokeId: String) : InkOp
}

// SYNC4: stroke IDs are plain ASCII (letters, digits, - and _, at most 64), so their size on the wire is known exactly.
object InkIds {
    fun valid(id: String): Boolean = id.length in 1..64 && id.all { it in 'a'..'z' || it in 'A'..'Z' || it in '0'..'9' || it == '-' || it == '_' }
}

object InkLimits {
    const val MAX_POINTS = 4_000
    const val MAX_STROKES = 10_000
    const val MAX_IDENTITIES = 20_000   // strokes plus removals learned from Core
    const val MAX_OP_BYTES = 80_000
}

/** The visible notebook: strokes added and not tombstoned, in the order they were drawn. */
class InkDocument {
    private val strokes = LinkedHashMap<String, InkStroke>()
    private val ended = HashSet<String>()
    private val removedOnly = HashSet<String>()   // removals learned from Core for strokes never seen here
    val visible: List<InkStroke> get() = strokes.values.filter { it.id !in ended }
    val strokeCount: Int get() = strokes.size
    /** Every removed stroke ID, including ones this phone never had: uploaded with every snapshot, never forgotten. */
    val removedIds: Set<String> get() = ended + removedOnly
    fun knows(id: String): Boolean = id in strokes || id in removedOnly
    fun stroke(id: String): InkStroke? = strokes[id]
    fun copy(): InkDocument = InkDocument().also { d -> d.strokes.putAll(strokes); d.ended.addAll(ended); d.removedOnly.addAll(removedOnly) }

    /** Validates before changing anything; a rejected operation leaves the document as it was. */
    fun apply(op: InkOp) {
        when (op) {
            is InkOp.Removed -> {
                require(InkIds.valid(op.strokeId)) { "Stroke IDs must be short plain ASCII." }
                require(!knows(op.strokeId)) { "That removal is already known here." }
                require(strokes.size + removedOnly.size < InkLimits.MAX_IDENTITIES) { "This notebook is full." }
                removedOnly += op.strokeId
            }
            is InkOp.Add -> {
                val stroke = op.stroke
                require(InkIds.valid(stroke.id)) { "Stroke IDs must be short plain ASCII." }
                require(!knows(stroke.id)) { "Stroke IDs are immutable and unique, and a removed stroke never comes back." }
                require(strokes.size + removedOnly.size < InkLimits.MAX_IDENTITIES) { "This notebook is full." }
                require(strokes.size < InkLimits.MAX_STROKES) { "This notebook is full." }
                require(stroke.points.size in 1..InkLimits.MAX_POINTS) { "A stroke needs between 1 and ${InkLimits.MAX_POINTS} points." }
                require(stroke.widthDp > 0f && stroke.widthDp <= 64f && stroke.points.all { it.x.isFinite() && it.y.isFinite() && it.pressure in 0f..1f })
                strokes[stroke.id] = stroke
            }
            is InkOp.Tombstone -> {
                val target = strokes[op.strokeId]
                require(target != null && target.layer == op.layer && op.strokeId !in ended) { "Only a visible stroke of that layer can be removed." }
                ended += op.strokeId
            }
        }
    }

    /** Undo removes the newest visible owner stroke, as a tombstone operation (nothing is rewritten). */
    /** Takes back an operation that was just applied but couldn't be saved (INK3-LOAD). Only for the most recent apply. */
    internal fun revert(op: InkOp) {
        when (op) {
            is InkOp.Add -> strokes.remove(op.stroke.id)
            is InkOp.Tombstone -> ended.remove(op.strokeId)
            is InkOp.Removed -> removedOnly.remove(op.strokeId)
        }
    }

    fun undo(): InkOp? = visible.lastOrNull { it.layer == InkLayer.Owner }?.let { InkOp.Tombstone(it.id, it.layer) }
    fun clear(): List<InkOp> = visible.filter { it.layer == InkLayer.Owner }.map { InkOp.Tombstone(it.id, it.layer) }
    /** The pen's eraser end: tombstones for those of [ids] that are visible owner strokes (other layers are never erased). */
    fun erase(ids: Set<String>): List<InkOp> = visible.filter { it.layer == InkLayer.Owner && it.id in ids }.map { InkOp.Tombstone(it.id, it.layer) }

    companion object {
        fun newStrokeId(): String = UUID.randomUUID().toString()
    }
}

/** Compact, versioned plaintext encoding of one operation, before it is sealed. */
object InkCodec {
    private const val VERSION = 1
    fun encode(op: InkOp): ByteArray {
        val bytes = ByteArrayOutputStream()
        DataOutputStream(bytes).use { out ->
            out.writeByte(VERSION)
            when (op) {
                is InkOp.Add -> {
                    out.writeByte(1); out.writeUTF(op.stroke.id); out.writeByte(op.stroke.layer.code)
                    out.writeFloat(op.stroke.widthDp); out.writeInt(op.stroke.argb); out.writeInt(op.stroke.points.size)
                    for (p in op.stroke.points) { out.writeFloat(p.x); out.writeFloat(p.y); out.writeFloat(p.pressure); out.writeInt(p.millis) }
                }
                is InkOp.Tombstone -> { out.writeByte(2); out.writeUTF(op.strokeId); out.writeByte(op.layer.code) }
                is InkOp.Removed -> { out.writeByte(3); out.writeUTF(op.strokeId) }
            }
        }
        return bytes.toByteArray().also { require(it.size <= InkLimits.MAX_OP_BYTES) { "Stroke too large." } }
    }

    fun decode(bytes: ByteArray): InkOp {
        require(bytes.size <= InkLimits.MAX_OP_BYTES)
        DataInputStream(ByteArrayInputStream(bytes)).use { input ->
            require(input.readUnsignedByte() == VERSION) { "Unknown ink version." }
            return when (input.readUnsignedByte()) {
                1 -> {
                    val id = input.readUTF(); val layer = layer(input.readUnsignedByte())
                    val width = input.readFloat(); val argb = input.readInt(); val count = input.readInt()
                    require(count in 1..InkLimits.MAX_POINTS)
                    InkOp.Add(InkStroke(id, layer, width, argb, List(count) { InkPoint(input.readFloat(), input.readFloat(), input.readFloat(), input.readInt()) }))
                }
                 2 -> InkOp.Tombstone(input.readUTF(), layer(input.readUnsignedByte()))
                 3 -> InkOp.Removed(input.readUTF())
                else -> throw IllegalArgumentException("Unknown ink operation.")
            }.also { require(input.available() == 0) { "Trailing bytes in an ink operation." } }
        }
    }

    private fun layer(code: Int) = InkLayer.entries.firstOrNull { it.code == code } ?: throw IllegalArgumentException("Unknown ink layer.")
}

/** What the Lab screen shows of the local notebook. */
data class InkView(val strokes: List<InkStroke> = emptyList(), val notice: String? = null, val loaded: Boolean = false, val readOnly: Boolean = false,
                   val sync: String? = null, val conflict: Boolean = false)

/** The approved recoveries when Core has a newer version (design v4). */
enum class InkConflictChoice { ReloadCore, SaveMineAsCopy, Merge }

internal object InkViewPolicy {
    fun notice(recovery: InkLog.Recovery): String? = when (recovery) {
        InkLog.Recovery.Clean -> null
        is InkLog.Recovery.TornTailRemoved -> "The last stroke wasn't finished saving before the app closed, so it was removed."
        is InkLog.Recovery.Damaged -> "Part of this notebook couldn't be read. Strokes after that point aren't shown."
    }
}
