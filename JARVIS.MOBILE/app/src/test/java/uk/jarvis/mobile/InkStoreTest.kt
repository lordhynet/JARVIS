package uk.jarvis.mobile

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.RandomAccessFile
import javax.crypto.KeyGenerator

/** Slice 4a: delta-shaped ink with immutable stroke IDs, and an encrypted append-only local log that survives a crash. */
class InkStoreTest {
    @get:Rule val folder = TemporaryFolder()
    private val key = KeyGenerator.getInstance("AES").apply { init(256) }.generateKey()

    private fun stroke(points: Int = 3, id: String = InkDocument.newStrokeId()) =
        InkStroke(id, InkLayer.Owner, 3f, 0xFF5EE6B8.toInt(), List(points) { InkPoint(it.toFloat(), it * 2f, 0.5f, it * 8) })

    @Test
    fun strokesAreAddedOnceAndRemovedOnlyByTombstone() {
        val doc = InkDocument()
        val a = stroke(); val b = stroke()
        doc.apply(InkOp.Add(a)); doc.apply(InkOp.Add(b))
        assertThrows(IllegalArgumentException::class.java) { doc.apply(InkOp.Add(a)) }   // IDs are immutable and unique
        assertEquals(InkOp.Tombstone(b.id, InkLayer.Owner), doc.undo())                     // undo removes the newest owner stroke
        doc.apply(doc.undo()!!)
        assertEquals(listOf(a.id), doc.visible.map { it.id })
        assertThrows(IllegalArgumentException::class.java) { doc.apply(InkOp.Tombstone(b.id, InkLayer.Owner)) }   // already removed
        assertThrows(IllegalArgumentException::class.java) { doc.apply(InkOp.Tombstone("missing", InkLayer.Owner)) }
        doc.clear().forEach(doc::apply)
        assertTrue(doc.visible.isEmpty()); assertEquals(2, doc.strokeCount)   // history stays as add and tombstone operations
        assertNull(doc.undo())
    }

    @Test
    fun invalidStrokesAreRejectedWithoutChangingTheDocument() {
        val doc = InkDocument()
        assertThrows(IllegalArgumentException::class.java) { doc.apply(InkOp.Add(stroke(points = 0))) }
        assertThrows(IllegalArgumentException::class.java) { doc.apply(InkOp.Add(stroke(points = InkLimits.MAX_POINTS + 1))) }
        assertThrows(IllegalArgumentException::class.java) { doc.apply(InkOp.Add(stroke().copy(widthDp = 0f))) }
        assertEquals(0, doc.strokeCount)
    }

    @Test
    fun operationsRoundTripThroughTheVersionedCodec() {
        val add = InkOp.Add(stroke(points = 50)); val tomb = InkOp.Tombstone("s-1", InkLayer.Owner)
        assertEquals(add, InkCodec.decode(InkCodec.encode(add)))
        assertEquals(tomb, InkCodec.decode(InkCodec.encode(tomb)))
        val bad = InkCodec.encode(tomb).also { it[0] = 9 }
        assertThrows(IllegalArgumentException::class.java) { InkCodec.decode(bad) }
        assertThrows(IllegalArgumentException::class.java) { InkCodec.decode(InkCodec.encode(tomb) + byteArrayOf(1)) }
    }

    @Test
    fun savedStrokesReloadAndAreUnreadableWithoutTheKeyOrInAnotherNotebook() {
        val file = folder.newFile("n.ink").also { it.delete() }
        val log = InkLog(file, "notebook-1", key)
        val a = stroke(); log.append(InkOp.Add(a)); log.append(InkOp.Tombstone(a.id, InkLayer.Owner))
        assertEquals(listOf(InkOp.Add(a), InkOp.Tombstone(a.id, InkLayer.Owner)), log.load().ops)
        assertFalse(String(file.readBytes(), Charsets.ISO_8859_1).contains(a.id))   // encrypted at rest
        val otherKey = KeyGenerator.getInstance("AES").apply { init(256) }.generateKey()
        val copy = file.copyTo(folder.root.resolve("k.ink"))
        assertEquals(InkLog.Loaded(emptyList(), InkLog.Recovery.Damaged(0)), InkLog(copy, "notebook-1", otherKey).load())
        assertEquals(file.length(), copy.length())                                   // a key mismatch never truncates the file
        // Even a single complete frame that won't open is reported, not cut off.
        val single = folder.root.resolve("s.ink"); InkLog(single, "notebook-1", key).append(InkOp.Add(stroke()))
        val before = single.length()
        assertTrue(InkLog(single, "notebook-1", otherKey).load().recovery is InkLog.Recovery.Damaged)
        assertEquals(before, single.length())
        // A frame copied into another notebook doesn't open there (bound to the notebook ID).
        assertTrue(InkLog(file.copyTo(folder.root.resolve("x.ink")), "notebook-2", key).load().ops.isEmpty())
    }

    @Test
    fun aTornLastFrameIsCutOffAndEarlierStrokesSurvive() {
        val file = folder.root.resolve("t.ink")
        val log = InkLog(file, "notebook-1", key)
        val a = stroke(); val b = stroke()
        log.append(InkOp.Add(a)); val confirmed = file.length(); log.append(InkOp.Add(b))
        RandomAccessFile(file, "rw").use { it.setLength(file.length() - 7) }        // killed mid-write
        val loaded = log.load()
        assertEquals(listOf(InkOp.Add(a)), loaded.ops)
        assertTrue(loaded.recovery is InkLog.Recovery.TornTailRemoved)
        assertEquals(confirmed, file.length())                                       // the file is repaired to the last good frame
        log.append(InkOp.Add(b))                                                     // and keeps working
        assertEquals(listOf(InkOp.Add(a), InkOp.Add(b)), log.load().ops)
        assertEquals(InkLog.Recovery.Clean, log.load().recovery)
        // A torn length prefix (1-3 bytes) is also cut off, so the next save stays aligned.
        val good = file.length(); file.appendBytes(byteArrayOf(0, 0))
        assertTrue(log.load().recovery is InkLog.Recovery.TornTailRemoved)
        assertEquals(good, file.length())
    }

    @Test
    fun damageBeforeTheEndStopsReadingWithoutInventingContent() {
        val file = folder.root.resolve("d.ink")
        val log = InkLog(file, "notebook-1", key)
        val a = stroke(); val b = stroke(); val c = stroke()
        log.append(InkOp.Add(a)); val firstEnd = file.length(); log.append(InkOp.Add(b)); log.append(InkOp.Add(c))
        RandomAccessFile(file, "rw").use { it.seek(firstEnd + 20); it.write(it.read() xor 0xFF) }   // corrupt the middle frame
        val loaded = log.load()
        assertEquals(listOf(InkOp.Add(a)), loaded.ops)
        assertEquals(InkLog.Recovery.Damaged(1), loaded.recovery)
        assertTrue(file.length() > firstEnd)                                         // damage is reported, not silently truncated
    }

    @Test
    fun theStrokeBuilderRecordsDpSamplesAndRespectsTheCap() {
        val builder = StrokeBuilder(3f, 0)
        builder.add(1f, 1f, 1.7f, 1_000); builder.add(1f, 1f, 0.5f, 1_010); builder.add(2f, 3f, -1f, 1_020)
        assertEquals(listOf(InkPoint(1f, 1f, 1f, 0), InkPoint(2f, 3f, 0f, 20)), builder.current)   // repeats skipped, pressure clamped
        repeat(InkLimits.MAX_POINTS + 10) { builder.add(it.toFloat() + 10f, 0f, 0.5f, 2_000L + it) }
        assertEquals(InkLimits.MAX_POINTS, builder.current.size)
        assertEquals(InkLayer.Owner, builder.finish()!!.layer)
        assertNull(StrokeBuilder(3f, 0).finish())
    }
}
