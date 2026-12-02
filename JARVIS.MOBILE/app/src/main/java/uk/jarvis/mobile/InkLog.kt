package uk.jarvis.mobile

import java.io.DataInputStream
import java.io.File
import java.io.FileOutputStream
import java.io.RandomAccessFile
import javax.crypto.SecretKey

/**
 * One notebook's local ink: an append-only file of length-prefixed frames, each an operation sealed with AES-GCM under the
 * Lab ink key and bound (as associated data) to this notebook, so a frame copied into another notebook won't open.
 * A stroke is confirmed only once its frame has been written and synced to storage.
 *
 * Recovery: only an incomplete final frame (the app was killed mid-write) is cut off, and that is reported. A complete frame
 * that fails to open (damage, or a key that no longer matches) stops reading there; the file is left untouched and nothing is
 * invented or skipped.
 */
open class InkLog(val file: File, private val notebookId: String, private val key: SecretKey, private val scope: String = "") {
    // Bound to the notebook and to the verified Core scope (INK2), so a frame never opens under another notebook or Core.
    private val identity get() = "jarvis-lab-ink-v1|$scope|$notebookId"

    sealed interface Recovery {
        data object Clean : Recovery
        data class TornTailRemoved(val bytes: Long) : Recovery
        data class Damaged(val validFrames: Int) : Recovery
    }

    data class Loaded(val ops: List<InkOp>, val recovery: Recovery)

    open fun load(): Loaded {
        if (!file.exists()) return Loaded(emptyList(), Recovery.Clean)
        val ops = ArrayList<InkOp>(); var goodEnd = 0L
        val length = file.length()
        DataInputStream(file.inputStream().buffered()).use { input ->
            while (true) {
                if (goodEnd == length) break
                if (length - goodEnd < 4) return truncate(ops, goodEnd)            // a torn length prefix
                val size = input.readInt()
                if (size !in 28..(InkLimits.MAX_OP_BYTES + 28)) return Loaded(ops, Recovery.Damaged(ops.size))
                val frameEnd = goodEnd + 4 + size
                if (frameEnd > length) return truncate(ops, goodEnd)               // a torn final frame
                val sealed = ByteArray(size); input.readFully(sealed)
                val op = runCatching { InkCodec.decode(PracticeCipher.open(sealed, key, identity)) }.getOrNull()
                    ?: return Loaded(ops, Recovery.Damaged(ops.size))   // never truncated: a complete frame that won't open may be a key problem
                ops += op; goodEnd = frameEnd
            }
        }
        return Loaded(ops, Recovery.Clean)
    }

    private fun truncate(ops: List<InkOp>, goodEnd: Long): Loaded {
        val removed = file.length() - goodEnd
        RandomAccessFile(file, "rw").use { it.setLength(goodEnd); it.fd.sync() }
        return Loaded(ops, Recovery.TornTailRemoved(removed))
    }

    /** Appends one sealed operation and syncs it to storage before returning. */
    open fun append(op: InkOp) {
        val sealed = PracticeCipher.seal(InkCodec.encode(op), key, identity)
        file.parentFile?.mkdirs()
        FileOutputStream(file, true).use { out ->
            val frame = java.nio.ByteBuffer.allocate(4 + sealed.size).putInt(sealed.size).put(sealed).array()
            out.write(frame); out.flush(); out.fd.sync()
        }
    }

    fun delete(): Boolean = !file.exists() || file.delete()

    /** Creates this log as an empty, synced file (an empty notebook is a valid replacement). */
    fun createEmpty() {
        file.parentFile?.mkdirs()
        FileOutputStream(file, false).use { it.fd.sync() }
    }

    /** Keeps a damaged file under another name (still encrypted, still removed by a wipe). */
    fun setAside(suffix: String): Boolean = !file.exists() || file.renameTo(File(file.parentFile, file.nameWithoutExtension + suffix + ".ink"))
}
