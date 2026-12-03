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

    /** ADR 0050 §1a: the shared canvas fixtures are exactly what this phone writes, and its reader refuses another version. Core reads the same files. */
    @Test
    fun theSharedCanvasFixturesAreWhatThisPhoneWritesAndReads() {
        fun fixture(name: String) = javaClass.getResource("/lab-canvas/$name")!!.readText().trim()
        fun owner(id: String) = InkStroke(id, InkLayer.Owner, 3f, 1, listOf(InkPoint(1f, 2f, 0.5f, 8)))
        val document = doc(InkOp.Add(owner("a")), InkOp.Add(owner("b")), InkOp.Tombstone("b", InkLayer.Owner), InkOp.Add(owner("c")), InkOp.Removed("x"))
        assertEquals(fixture("v1-owner-strokes.json"), InkSync.encode(InkSync.snapshot(document)))
        assertEquals(InkSync.snapshot(document), InkSync.decode(fixture("v1-owner-strokes.json")))
        assertEquals(InkSync.Snapshot(), InkSync.decode(fixture("empty.json")))
        assertThrows(IllegalArgumentException::class.java) { InkSync.decode(fixture("future-version.json")) }
        assertEquals(CoreLabProtocol.CANVAS_OWNER_LAYER, InkLayer.Owner.code)
    }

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

    // SYNC5 and SYNC7: every failed notebook request is classified; only Core's explicit reasons change Lab authority.
    @Test
    fun syncFailuresAreClassifiedByCoresReason() {
        fun http(status: Int, refusal: String? = null) = CoreHttpException(status, "x", refusal)
        fun of(error: Exception, revoked: Boolean = false, known: Boolean = true) = LabModePolicy.syncFailure(error, revoked, known)
        assertEquals(SyncFailure.Revoke, of(http(401), revoked = true))
        assertEquals(SyncFailure.Revoke, of(CorePrivacyException(eraseLegacy = true), revoked = true))
        assertEquals(SyncFailure.GrantLost, of(http(403, CoreLabProtocol.REFUSAL_NOT_GRANTED)))
        assertEquals(SyncFailure.Locked, of(http(403, CoreLabProtocol.REFUSAL_LOCKED)))
        assertEquals(SyncFailure.Retry, of(http(403)))                    // no reason: uncertain, nothing erased
        assertEquals(SyncFailure.Conflict, of(http(409)))
        assertEquals(SyncFailure.Deleted, of(http(410)))
        assertEquals(SyncFailure.Deleted, of(http(404)))                  // a deleted notebook reads as 404
        assertEquals(SyncFailure.Retry, of(http(404), known = false))     // never synced: not a deletion
        assertEquals(SyncFailure.Retry, of(java.io.IOException("offline")))
        assertEquals(SyncFailure.Retry, of(http(503)))
    }

    // SYNC6: only an explicit version-1 snapshot is accepted; other schemas, missing versions and nulls are refused.
    @Test
    fun coresCanvasIsParsedStrictly() {
        for (bad in listOf(
            "{\"schema\":\"graph-v2\",\"nodes\":[{\"id\":\"n1\"}]}",   // another format, no version
            "{\"strokes\":[]}",                                           // missing version
            "{\"v\":\"1\"}", "{\"v\":2}", "{\"v\":1.5}", "[]", "\"text\"",
            "{\"v\":1,\"strokes\":null}", "{\"v\":1,\"removed\":null}",
            "{\"v\":1,\"strokes\":[null]}", "{\"v\":1,\"removed\":[null]}",
            "{\"v\":1,\"strokes\":[{\"id\":null,\"layer\":0,\"w\":3,\"c\":0,\"p\":[[1,2,0.5,0]]}]}",
            "{\"v\":1,\"strokes\":[{\"id\":\"s\",\"layer\":0,\"w\":3,\"c\":0,\"p\":null}]}",
            "{\"v\":1,\"strokes\":[{\"id\":\"s\",\"layer\":0,\"w\":3,\"c\":0,\"p\":[null]}]}",
            "{\"v\":1,\"strokes\":{}}"))
            assertThrows(bad, IllegalArgumentException::class.java) { InkSync.decode(bad) }
        assertEquals(InkSync.Snapshot(), InkSync.decode("{}"))            // an empty object is an empty notebook
        assertEquals(InkSync.Snapshot(), InkSync.decode("{\"v\":1}"))
        assertEquals(listOf("a"), InkSync.decode(InkSync.encode(InkSync.snapshot(doc(InkOp.Add(stroke("a"))))))!!.strokes.map { it.id })
    }

    // SYNC1-R2: a replacement is staged completely before anything current changes; a failure leaves no partial notebook behind.
    @Test
    fun aReplacementIsStagedCompletelyOrNotAtAll() {
        val key = KeyGenerator.getInstance("AES").apply { init(256) }.generateKey()
        val current = InkLog(folder.root.resolve("n.ink"), "n", key, "scope")
        val mine = listOf(InkOp.Add(stroke("s1")), InkOp.Add(stroke("s2")), InkOp.Add(stroke("s3")), InkOp.Add(stroke("s4")), InkOp.Add(stroke("s5")))
        mine.forEach(current::append)
        val before = current.file.readBytes()
        // A failure on the third operation: the staged file is removed, the current notebook is untouched.
        val failing = object : InkLog(folder.root.resolve("n.staged-1.ink"), "n", key, "scope") {
            var count = 0
            override fun append(op: InkOp) { if (++count == 3) throw java.io.IOException("ENOSPC on stroke 3"); super.append(op) }
        }
        assertEquals("ENOSPC on stroke 3", InkSync.stage(failing, mine))
        assertFalse(failing.file.exists())
        assertTrue(before.contentEquals(current.file.readBytes()))
        assertEquals(mine, current.load().ops)
        // An invalid replacement (a duplicate ID) is refused the same way, before it's committed.
        val invalid = InkLog(folder.root.resolve("n.staged-2.ink"), "n", key, "scope")
        assertTrue(InkSync.stage(invalid, listOf(InkOp.Add(stroke("d")), InkOp.Add(stroke("d")))) != null)
        assertFalse(invalid.file.exists())
        // A complete staged log, sealed for the final notebook ID and scope, opens normally once it takes the notebook's name.
        val staged = InkLog(folder.root.resolve("m.staged-3.ink"), "m", key, "scope")
        assertNull(InkSync.stage(staged, mine.take(2)))
        assertTrue(staged.file.renameTo(folder.root.resolve("m.ink")))
        assertEquals(mine.take(2), InkLog(folder.root.resolve("m.ink"), "m", key, "scope").load().ops)
    }

    // SYNC1-R3: an empty replacement (reloading an empty Core notebook, or copying an empty one) is a real file the commit can move.
    @Test
    fun anEmptyReplacementIsStillARealFile() {
        val key = KeyGenerator.getInstance("AES").apply { init(256) }.generateKey()
        val emptyCore = InkSync.rebuild(InkSync.decode("{}"))
        assertTrue(emptyCore.isEmpty())
        val staged = InkLog(folder.root.resolve("e.staged-1.ink"), "e", key, "scope")
        assertNull(InkSync.stage(staged, emptyCore))
        assertTrue(staged.file.exists())
        assertTrue(staged.file.renameTo(folder.root.resolve("e.ink")))
        assertEquals(InkLog.Loaded(emptyList(), InkLog.Recovery.Clean), InkLog(folder.root.resolve("e.ink"), "e", key, "scope").load())
    }

    // SYNC6-R3: a malformed value anywhere in Core's canvas is refused with the normal notice, never a crash.
    @Test
    fun malformedValuesInCoresCanvasAreRefusedNotThrown() {
        val unknown = "Core's copy of this notebook isn't in a format this app understands."
        fun stroke(body: String) = "{\"v\":1,\"strokes\":[$body]}"
        for (bad in listOf(
            stroke("{\"id\":\"s\",\"layer\":0,\"w\":3,\"c\":0,\"p\":[[1,2,0.5,null]]}"),
            stroke("{\"id\":\"s\",\"layer\":0,\"w\":3,\"c\":0,\"p\":[[null,2,0.5,0]]}"),
            stroke("{\"id\":\"s\",\"layer\":0,\"w\":3,\"c\":0,\"p\":[[1,2,0.5,\"nan\"]]}"),
            stroke("{\"id\":\"s\",\"layer\":0,\"w\":3,\"c\":0,\"p\":[[1,2,0.5]]}"),
            stroke("{\"id\":\"s\",\"layer\":0,\"w\":3,\"c\":0,\"p\":[1,2,0.5,0]}"),
            stroke("{\"id\":7,\"layer\":0,\"w\":3,\"c\":0,\"p\":[[1,2,0.5,0]]}"),
            stroke("{\"id\":\"s\",\"layer\":\"0\",\"w\":3,\"c\":0,\"p\":[[1,2,0.5,0]]}"),
            stroke("{\"id\":\"s\",\"layer\":0,\"w\":3,\"c\":99999999999999,\"p\":[[1,2,0.5,0]]}"),
            stroke("{\"id\":\"s\",\"layer\":0,\"w\":3,\"p\":[[1,2,0.5,0]]}"),
            stroke("\"just a string\""),
            "{\"v\":1,\"removed\":[7]}"))
        {
            val error = assertThrows(bad, IllegalArgumentException::class.java) { InkSync.decode(bad) }
            assertEquals(bad, unknown, error.message)
        }
        val good = InkSync.decode(stroke("{\"id\":\"s\",\"layer\":0,\"w\":3,\"c\":-10627400,\"p\":[[1,2,0.5,0],[3,4,1,16]]}"))
        assertEquals(listOf("s"), good.strokes.map { it.id })
    }
}
