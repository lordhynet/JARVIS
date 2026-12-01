package uk.jarvis.mobile

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import uk.jarvis.mobile.contracts.CoreCompanionRoutes
import uk.jarvis.mobile.contracts.CoreLabProtocol

/** Slice 4b: snapshot upload, merge by stroke ID, retry-safe operation IDs and the Lab notebook allowlist. */
class InkSyncTest {
    private fun stroke(id: String = InkDocument.newStrokeId(), points: Int = 3) =
        InkStroke(id, InkLayer.Owner, 3f, 0xFF5EE6B8.toInt(), List(points) { InkPoint(it.toFloat(), it * 2f, 0.5f, it * 8) })
    private fun doc(vararg ops: InkOp) = InkDocument().also { d -> ops.forEach(d::apply) }

    @Test
    fun snapshotsCarryVisibleStrokesAndRemovedIdsButNotRemovedContent() {
        val a = stroke("a"); val b = stroke("b")
        val document = doc(InkOp.Add(a), InkOp.Add(b), InkOp.Tombstone("b", InkLayer.Owner))
        val json = InkSync.encode(InkSync.snapshot(document))!!
        val back = InkSync.decode(json)
        assertEquals(listOf("a"), back.strokes.map { it.id })
        assertEquals(listOf("b"), back.removed)
        assertEquals(3, back.strokes[0].p.size)
        assertFalse(json.contains("\"id\":\"b\""))   // the removed stroke's content isn't uploaded
    }

    @Test
    fun mergeAddsCoresNewStrokesAppliesItsRemovalsAndKeepsLocalChanges() {
        val shared = stroke("shared"); val mine = stroke("mine"); val removedHere = stroke("gone")
        val local = doc(InkOp.Add(shared), InkOp.Add(mine), InkOp.Add(removedHere), InkOp.Tombstone("gone", InkLayer.Owner))
        // Core has: shared (which it removed), a stroke from elsewhere, and the stroke removed here (still visible there).
        val server = InkSync.Snapshot(strokes = InkSync.snapshot(doc(InkOp.Add(stroke("theirs")), InkOp.Add(removedHere))).strokes,
            removed = listOf("shared", "unknown"))
        val ops = InkSync.merge(local, server)
        assertEquals(listOf(InkOp.Add(InkSync.snapshot(doc(InkOp.Add(stroke("theirs")))).strokes.single().let {
            InkStroke(it.id, InkLayer.Owner, it.w, it.c, it.p.map { p -> InkPoint(p[0], p[1], p[2], p[3].toInt()) }) }),
            InkOp.Tombstone("shared", InkLayer.Owner)), ops)
        ops.forEach(local::apply)
        assertEquals(setOf("mine", "theirs"), local.visible.map { it.id }.toSet())   // removed here stays removed; unknown IDs ignored
    }

    @Test
    fun aBadCopyFromCoreIsRefusedAndChangesNothing() {
        val local = doc(InkOp.Add(stroke("a")))
        assertThrows(IllegalArgumentException::class.java) { InkSync.decode("{\"v\":2}") }
        assertThrows(IllegalArgumentException::class.java) { InkSync.decode("not json") }
        val badPoints = InkSync.Snapshot(strokes = listOf(InkSync.SnapStroke("x", 0, 3f, 0, listOf(listOf(1f, 2f)))))
        assertThrows(IllegalArgumentException::class.java) { InkSync.merge(local, badPoints) }
        val badLayer = InkSync.Snapshot(strokes = listOf(InkSync.SnapStroke("y", 7, 3f, 0, listOf(listOf(1f, 2f, 0.5f, 0f)))))
        assertThrows(IllegalArgumentException::class.java) { InkSync.merge(local, badLayer) }
        val zeroWidth = InkSync.Snapshot(strokes = listOf(InkSync.SnapStroke("z", 0, 0f, 0, listOf(listOf(1f, 2f, 0.5f, 0f)))))
        assertThrows(IllegalArgumentException::class.java) { InkSync.merge(local, zeroWidth) }
        assertEquals(listOf("a"), local.visible.map { it.id })   // merge validated on a copy
        assertEquals(0, InkSync.decode(null).strokes.size)
    }

    @Test
    fun aSnapshotLargerThanThePhoneCanReadBackIsNotUploaded() {
        val big = InkDocument()
        var i = 0
        while (InkSync.encode(InkSync.snapshot(big)) != null) big.apply(InkOp.Add(stroke("s${i++}", points = InkLimits.MAX_POINTS)))
        assertNull(InkSync.encode(InkSync.snapshot(big)))
        assertTrue(i > 1)
    }

    @Test
    fun retriesReuseTheOperationIdOnlyForTheSameContent() {
        var n = 0; val fresh = { "op-${++n}" }
        val (first, pending) = InkSyncPolicy.operationFor(InkSyncState(), 5, fresh)
        assertEquals("op-1", first)
        assertEquals("op-1", InkSyncPolicy.operationFor(pending, 5, fresh).first)   // same content: same ID, so Core replays
        assertEquals("op-2", InkSyncPolicy.operationFor(pending, 6, fresh).first)   // new strokes: new ID
        assertTrue(InkSyncPolicy.needsSync(InkSyncState(), 1))
        assertFalse(InkSyncPolicy.needsSync(InkSyncState(), 0))
        assertFalse(InkSyncPolicy.needsSync(InkSyncState(incarnation = "i", syncedOps = 4), 4))
        assertTrue(InkSyncPolicy.needsSync(InkSyncState(incarnation = "i", syncedOps = 4), 5))
        assertFalse(InkSyncPolicy.needsSync(InkSyncState(incarnation = "i", syncedOps = 4, deletedOnCore = true), 5))   // never resurrected
    }

    @Test
    fun labModeReachesOnlyItsNotebookRoutes() {
        val id = "0f8fad5b-d9cb-469f-a165-70867728950e"
        assertTrue(LabRoutes.allowed(CoreLabProtocol.NOTEBOOKS, "POST"))
        assertTrue(LabRoutes.allowed(LabRoutes.notebook(id), "GET"))
        assertTrue(LabRoutes.allowed(LabRoutes.canvas(id), "PUT"))
        assertFalse(LabRoutes.allowed(CoreLabProtocol.NOTEBOOKS, "GET"))                  // no listing
        assertFalse(LabRoutes.allowed("${CoreLabProtocol.NOTEBOOKS}/$id/delete", "POST")) // no delete from the phone
        assertFalse(LabRoutes.allowed(LabRoutes.notebook(id), "PUT"))
        assertFalse(LabRoutes.allowed("${CoreLabProtocol.NOTEBOOKS}/../access", "GET"))
        assertFalse(LabRoutes.allowed("${CoreLabProtocol.NOTEBOOKS}/${id.uppercase()}", "GET"))
        assertFalse(LabRoutes.allowed(LabRoutes.notebook(id) + "/canvas/x", "PUT"))
        for (path in CoreCompanionRoutes.getPaths) assertFalse(LabRoutes.allowed(path, "GET"))
        assertFalse(CompanionRoutes.allowed(LabRoutes.canvas(id), "PUT"))                 // the audio companion never reaches them
    }
}
