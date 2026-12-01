package uk.jarvis.mobile

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import uk.jarvis.mobile.contracts.CoreCompanionRoutes
import uk.jarvis.mobile.contracts.CoreLabProtocol
import javax.crypto.KeyGenerator

/** Lab sync: snapshot upload, explicit merge by stroke ID, durable removals, bounded wire size and the notebook allowlist. */
class InkSyncTest {
    @get:Rule val folder = TemporaryFolder()
    private fun stroke(id: String, width: Float = 3f, points: Int = 3) =
        InkStroke(id, InkLayer.Owner, width, 0xFF5EE6B8.toInt(), List(points) { InkPoint(it.toFloat(), it * 2f, 0.5f, it * 8) })
    private fun doc(vararg ops: InkOp) = InkDocument().also { d -> ops.forEach(d::apply) }
    private fun ops(merge: InkSync.Merge) = (merge as InkSync.Merge.Ops).ops
    private fun snapshotOf(document: InkDocument) = InkSync.decode(InkSync.encode(InkSync.snapshot(document)))

    @Test
    fun snapshotsCarryVisibleStrokesAndEveryRemovedIdButNotRemovedContent() {
        val document = doc(InkOp.Add(stroke("a")), InkOp.Add(stroke("b")), InkOp.Tombstone("b", InkLayer.Owner), InkOp.Removed("x"))
        val json = InkSync.encode(InkSync.snapshot(document))!!
        val back = InkSync.decode(json)
        assertEquals(listOf("a"), back.strokes.map { it.id })
        assertEquals(listOf("b", "x"), back.removed)
        assertFalse(json.contains("\"id\":\"b\""))   // the removed stroke's content isn't uploaded
    }

    @Test
    fun mergeKeepsBothSidesAndEveryRemoval() {
        val local = doc(InkOp.Add(stroke("shared")), InkOp.Add(stroke("mine")), InkOp.Add(stroke("gone")), InkOp.Tombstone("gone", InkLayer.Owner))
        val core = InkSync.Snapshot(strokes = InkSync.snapshot(doc(InkOp.Add(stroke("theirs")), InkOp.Add(stroke("gone")), InkOp.Add(stroke("shared")))).strokes,
            removed = listOf("shared", "never-here"))
        val merged = ops(InkSync.merge(local, core))
        assertEquals(listOf(InkOp.Add(stroke("theirs")), InkOp.Tombstone("shared", InkLayer.Owner), InkOp.Removed("never-here")), merged)
        merged.forEach(local::apply)
        assertEquals(setOf("mine", "theirs"), local.visible.map { it.id }.toSet())   // removed here stays removed
        assertEquals(setOf("gone", "shared", "never-here"), local.removedIds)
    }

    // SYNC3: the same stroke ID with different content on each side is a conflict, never silently resolved.
    @Test
    fun theSameStrokeIdWithDifferentContentIsAConflict() {
        val local = doc(InkOp.Add(stroke("s", width = 3f)))
        val core = InkSync.Snapshot(strokes = InkSync.snapshot(doc(InkOp.Add(stroke("s", width = 9f)))).strokes)
        assertTrue(InkSync.merge(local, core) is InkSync.Merge.Conflict)
        assertEquals(emptyList<InkOp>(), ops(InkSync.merge(local, snapshotOf(local))))   // identical content: nothing to do
    }

    // SYNC2: a removal of a stroke this phone never had is kept and uploaded, so a stale copy can't bring the stroke back.
    @Test
    fun aRemovalLearnedFromCoreIsNeverForgottenAcrossReplicasAndRestart() {
        val coreHead = InkSync.Snapshot(removed = listOf("x"))                       // Core: X removed, no X content
        val phoneA = doc(InkOp.Add(stroke("y")))
        ops(InkSync.merge(phoneA, coreHead)).forEach(phoneA::apply)
        val aHead = snapshotOf(phoneA)
        assertTrue("x" in aHead.removed)                                              // A's upload still carries the removal
        val staleB = doc(InkOp.Add(stroke("x")))                                      // B still has X
        ops(InkSync.merge(staleB, aHead)).forEach(staleB::apply)
        assertEquals(setOf("y"), staleB.visible.map { it.id }.toSet())               // X stays removed
        assertThrows(IllegalArgumentException::class.java) { phoneA.apply(InkOp.Add(stroke("x"))) }   // can't be re-added here either
        // The learned removal is durable: it survives the encrypted log and a restart.
        val log = InkLog(folder.root.resolve("r.ink"), "n", KeyGenerator.getInstance("AES").apply { init(256) }.generateKey(), "scope")
        InkSync.copyOf(phoneA).forEach(log::append)
        val reopened = InkEditor(log, log.load())
        assertFalse(reopened.readOnly)
        assertTrue("x" in reopened.document.removedIds)
        assertTrue("x" in InkSync.snapshot(reopened.document).removed)
    }

    @Test
    fun aBadCopyFromCoreIsRefusedAndChangesNothing() {
        val local = doc(InkOp.Add(stroke("a")))
        assertThrows(IllegalArgumentException::class.java) { InkSync.decode("{\"v\":2}") }
        assertThrows(IllegalArgumentException::class.java) { InkSync.decode("not json") }
        val bad = listOf(
            InkSync.SnapStroke("p", 0, 3f, 0, listOf(listOf(1f, 2f))),                 // wrong point arity
            InkSync.SnapStroke("l", 7, 3f, 0, listOf(listOf(1f, 2f, 0.5f, 0f))),       // unknown layer
            InkSync.SnapStroke("w", 0, 0f, 0, listOf(listOf(1f, 2f, 0.5f, 0f))),       // zero width
            InkSync.SnapStroke("汉字", 0, 3f, 0, listOf(listOf(1f, 2f, 0.5f, 0f))))   // SYNC4: non-ASCII ID
        for (s in bad) assertThrows(IllegalArgumentException::class.java) { InkSync.merge(local, InkSync.Snapshot(strokes = listOf(s))) }
        assertThrows(IllegalArgumentException::class.java) { InkSync.merge(local, InkSync.Snapshot(removed = listOf("x".repeat(65)))) }
        assertEquals(listOf("a"), local.visible.map { it.id })                       // merge validated on a copy
    }

    // SYNC4: the upload rule bounds the canvas's escaped size inside Core's response, not just its characters.
    @Test
    fun theWireBoundCountsEscapesAndStopsOversizedUploads() {
        assertEquals(1L, InkSync.wireBound("a"))
        assertEquals(6L, InkSync.wireBound("\""))
        assertEquals(6L, InkSync.wireBound("é"))
        assertEquals(6L, InkSync.wireBound("<"))
        assertThrows(IllegalArgumentException::class.java) { InkDocument().apply(InkOp.Add(stroke("é"))) }
        val big = InkDocument(); var i = 0
        while (InkSync.encode(InkSync.snapshot(big)) != null) big.apply(InkOp.Add(stroke("s${i++}", points = InkLimits.MAX_POINTS)))
        val json = com.google.gson.Gson().toJson(InkSync.snapshot(big))
        assertTrue(InkSync.wireBound(json) + CoreLabProtocol.DEVICE_RESPONSE_HEADROOM > CoreLabProtocol.DEVICE_RESPONSE_BYTES)
        assertTrue(i > 1)
    }

    @Test
    fun reloadAndCopyBuildCleanNotebooks() {
        val core = snapshotOf(doc(InkOp.Add(stroke("c")), InkOp.Add(stroke("d")), InkOp.Tombstone("d", InkLayer.Owner)))
        val reloaded = doc(*InkSync.rebuild(core).toTypedArray())
        assertEquals(listOf("c"), reloaded.visible.map { it.id }); assertEquals(setOf("d"), reloaded.removedIds)
        val mine = doc(InkOp.Add(stroke("m")), InkOp.Add(stroke("n")), InkOp.Tombstone("n", InkLayer.Owner))
        val copy = doc(*InkSync.copyOf(mine).toTypedArray())
        assertEquals(listOf("m"), copy.visible.map { it.id }); assertEquals(setOf("n"), copy.removedIds)
    }

    @Test
    fun retriesReuseTheOperationIdOnlyForTheSameContent() {
        var n = 0; val fresh = { "op-${++n}" }
        val (first, pending) = InkSyncPolicy.operationFor(InkSyncState(), 5, fresh)
        assertEquals("op-1", first)
        assertEquals("op-1", InkSyncPolicy.operationFor(pending, 5, fresh).first)
        assertEquals("op-2", InkSyncPolicy.operationFor(pending, 6, fresh).first)
        assertTrue(InkSyncPolicy.needsSync(InkSyncState(), 1))
        assertFalse(InkSyncPolicy.needsSync(InkSyncState(), 0))
        assertFalse(InkSyncPolicy.needsSync(InkSyncState(incarnation = "i", syncedOps = 4), 4))
        assertTrue(InkSyncPolicy.needsSync(InkSyncState(incarnation = "i", syncedOps = 4), 5))
        assertFalse(InkSyncPolicy.needsSync(InkSyncState(incarnation = "i", syncedOps = 4, deletedOnCore = true), 5))
        assertNull(InkSync.decode(null).strokes.firstOrNull())
    }

    @Test
    fun labModeReachesOnlyItsNotebookRoutes() {
        val id = "0f8fad5b-d9cb-469f-a165-70867728950e"
        assertTrue(LabRoutes.allowed(CoreLabProtocol.NOTEBOOKS, "POST"))
        assertTrue(LabRoutes.allowed(LabRoutes.notebook(id), "GET"))
        assertTrue(LabRoutes.allowed(LabRoutes.canvas(id), "PUT"))
        assertFalse(LabRoutes.allowed(CoreLabProtocol.NOTEBOOKS, "GET"))
        assertFalse(LabRoutes.allowed("${CoreLabProtocol.NOTEBOOKS}/$id/delete", "POST"))
        assertFalse(LabRoutes.allowed(LabRoutes.notebook(id), "PUT"))
        assertFalse(LabRoutes.allowed("${CoreLabProtocol.NOTEBOOKS}/../access", "GET"))
        assertFalse(LabRoutes.allowed("${CoreLabProtocol.NOTEBOOKS}/${id.uppercase()}", "GET"))
        assertFalse(LabRoutes.allowed(LabRoutes.notebook(id) + "/canvas/x", "PUT"))
        for (path in CoreCompanionRoutes.getPaths) assertFalse(LabRoutes.allowed(path, "GET"))
        assertFalse(CompanionRoutes.allowed(LabRoutes.canvas(id), "PUT"))
    }
}
