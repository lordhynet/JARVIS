package uk.jarvis.mobile

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.RandomAccessFile
import javax.crypto.KeyGenerator

/** INK2 to INK4: scope binding, read-only damaged notebooks and in-order commands, on real encrypted logs. */
class InkEditorTest {
    @get:Rule val folder = TemporaryFolder()
    private val key = KeyGenerator.getInstance("AES").apply { init(256) }.generateKey()
    private fun stroke(id: String) = InkStroke(id, InkLayer.Owner, 3f, 0, listOf(InkPoint(1f, 2f, 0.5f, 0)))
    private fun log(name: String = "n.ink", scope: String = "scope-a", k: javax.crypto.SecretKey = key) =
        InkLog(folder.root.resolve(name), "notebook-1", k, scope)
    private fun editor(log: InkLog) = InkEditor(log, log.load())

    // INK4: Undo and Clear act on the latest document, in the same order as the saves queued before them.
    @Test
    fun undoAndClearFollowCommandOrderAndReplay() {
        val log = log()
        editor(log).execute(InkEditor.Command.Add(stroke("b")))
        val queued = editor(log)
        // Queued in this order while an earlier save was still pending: Add A, then Undo.
        assertNull(queued.execute(InkEditor.Command.Add(stroke("a"))))
        assertNull(queued.execute(InkEditor.Command.Undo))
        assertEquals(listOf("b"), queued.document.visible.map { it.id })            // Undo removed A, the newest stroke
        assertEquals(listOf("b"), editor(log).document.visible.map { it.id })       // and the log replays the same
        assertNull(queued.execute(InkEditor.Command.Add(stroke("c"))))
        assertNull(queued.execute(InkEditor.Command.Clear))
        assertTrue(editor(log).document.visible.isEmpty())                          // Clear included the stroke queued before it
        assertNull(queued.execute(InkEditor.Command.Undo))                          // nothing left: no-op, no write
    }

    // INK3: a complete frame that won't open makes the notebook read-only; nothing is acknowledged after it.
    @Test
    fun aDamagedNotebookIsReadOnlyAndKeepsItsCiphertext() {
        val file = folder.root.resolve("d.ink")
        val log = InkLog(file, "notebook-1", key, "scope-a")
        editor(log).apply { execute(InkEditor.Command.Add(stroke("a"))); execute(InkEditor.Command.Add(stroke("b"))) }
        RandomAccessFile(file, "rw").use { it.seek(file.length() - 3); it.write(it.read() xor 0xFF) }   // damage B's complete frame
        val length = file.length()
        val damaged = editor(log)
        assertTrue(damaged.readOnly)
        assertNotNull(damaged.openNotice)
        for (command in listOf(InkEditor.Command.Add(stroke("c")), InkEditor.Command.Undo, InkEditor.Command.Clear))
            assertNotNull(damaged.execute(command))                                  // refused, never acknowledged
        assertEquals(length, file.length())                                          // nothing appended; ciphertext kept
        assertEquals(listOf("a"), damaged.document.visible.map { it.id })
        // A wrong key is reported the same way and doesn't truncate.
        assertTrue(editor(InkLog(file, "notebook-1", KeyGenerator.getInstance("AES").apply { init(256) }.generateKey(), "scope-a")).readOnly)
        assertEquals(length, file.length())
        // Recovery keeps the damaged file aside and starts clean.
        assertTrue(log.setAside(".damaged-1"))
        assertTrue(folder.root.resolve("d.damaged-1.ink").exists())
        assertFalse(editor(InkLog(folder.root.resolve("fresh.ink"), "notebook-2", key, "scope-a")).readOnly)
    }

    @Test
    fun aTornTailStaysWritableAndOperationsThatDontReplayAreReadOnly() {
        val file = folder.root.resolve("t.ink")
        val log = InkLog(file, "notebook-1", key, "scope-a")
        editor(log).apply { execute(InkEditor.Command.Add(stroke("a"))); execute(InkEditor.Command.Add(stroke("b"))) }
        RandomAccessFile(file, "rw").use { it.setLength(file.length() - 5) }        // killed mid-write
        val torn = editor(log)
        assertFalse(torn.readOnly)
        assertNull(torn.execute(InkEditor.Command.Add(stroke("c"))))
        assertEquals(listOf("a", "c"), editor(log).document.visible.map { it.id })
        // A log whose decoded operations don't replay (a tombstone for an unknown stroke) is read-only, not silently "clean".
        val odd = InkLog(folder.root.resolve("o.ink"), "notebook-1", key, "scope-a")
        odd.append(InkOp.Tombstone("missing", InkLayer.Owner))
        assertTrue(editor(odd).readOnly)
    }

    // INK2: ink is bound to its verified Core scope; another scope can't read it, and an unknown scope isn't current.
    @Test
    fun inkIsBoundToItsCoreScope() {
        val a = log(name = "s.ink", scope = "scope-a")
        editor(a).execute(InkEditor.Command.Add(stroke("a")))
        val underB = editor(log(name = "s.ink", scope = "scope-b"))
        assertTrue(underB.readOnly)                                                   // Core B can't open Core A's frames
        assertTrue(underB.document.visible.isEmpty())
        assertFalse(InkScopePolicy.mustWipe("scope-a", "scope-a", hasData = true))
        assertTrue(InkScopePolicy.mustWipe("scope-a", "scope-b", hasData = true))    // switching Core wipes the old ink
        assertTrue(InkScopePolicy.mustWipe(null, "scope-b", hasData = true))         // unknown scope is not current
        assertFalse(InkScopePolicy.mustWipe(null, "scope-b", hasData = false))       // nothing there yet
    }

    /** A log whose next append fails, after which loading reports [afterFailure] (a controlled fault, as in the review probe). */
    private inner class FaultLog(private val afterFailure: InkLog.Loaded) : InkLog(folder.root.resolve("f.ink"), "notebook-1", key, "scope-a") {
        var failNext = false; private var failed = false
        override fun append(op: InkOp) { if (failNext) { failNext = false; failed = true; throw java.io.IOException("disk") }; super.append(op) }
        override fun load(): Loaded = if (failed) afterFailure else super.load()
    }

    // INK3: damage discovered while recovering a failed save makes the notebook read-only, and nothing later is acknowledged.
    @Test
    fun damageFoundAfterAFailedSaveMakesTheNotebookReadOnly() {
        val a = stroke("a")
        val damagedAfter = FaultLog(InkLog.Loaded(listOf(InkOp.Add(a)), InkLog.Recovery.Damaged(1)))
        val editor = editor(damagedAfter)
        assertNull(editor.execute(InkEditor.Command.Add(a)))
        damagedAfter.failNext = true
        assertEquals(InkEditor.DAMAGED, editor.execute(InkEditor.Command.Add(stroke("b"))))
        assertTrue(editor.readOnly)
        for (command in listOf(InkEditor.Command.Add(stroke("c")), InkEditor.Command.Undo, InkEditor.Command.Clear))
            assertNotNull(editor.execute(command))                                    // refused, never acknowledged
        assertEquals(listOf("a"), editor.document.visible.map { it.id })
        // A reload whose operations don't replay is treated the same way.
        val badReplay = FaultLog(InkLog.Loaded(listOf(InkOp.Tombstone("missing", InkLayer.Owner)), InkLog.Recovery.Clean))
        val second = editor(badReplay)
        badReplay.failNext = true
        assertNotNull(second.execute(InkEditor.Command.Add(stroke("d"))))
        assertTrue(second.readOnly)
        // Control: a failed save whose reload is clean or only torn stays writable.
        for (recovery in listOf(InkLog.Recovery.Clean, InkLog.Recovery.TornTailRemoved(3))) {
            val fine = FaultLog(InkLog.Loaded(emptyList(), recovery))
            val control = editor(fine)
            fine.failNext = true
            assertEquals("That change couldn't be saved on this phone.", control.execute(InkEditor.Command.Add(stroke("e"))))
            assertFalse(control.readOnly)
        }
    }

    // INK1: cleanup reports success only when the durable marker was set, everything was removed and the marker was cleared.
    @Test
    fun cleanupCountsAsCompleteOnlyAcrossBothDurableMarkerBoundaries() {
        var removals = 0
        val removed = { removals++; true }
        assertTrue(InkCleanup.complete(guardSet = true, removed = removed, guardCleared = { true }))
        assertFalse(InkCleanup.complete(guardSet = false, removed = removed, guardCleared = { true }))   // marker never durable
        assertFalse(InkCleanup.complete(guardSet = true, removed = { false }, guardCleared = { true }))  // data may remain
        assertFalse(InkCleanup.complete(guardSet = true, removed = removed, guardCleared = { false }))  // marker may survive restart
        assertEquals(3, removals)                                                                         // removal is always attempted
    }

    // INK5: an access answer never shows "granted" for a phone that is locked now.
    @Test
    fun grantedIsNeverPublishedWhileLocked() {
        assertEquals(LabStatus.Locked, LabModePolicy.published(LabStatus.Granted, lockedNow = true))
        assertEquals(LabStatus.Granted, LabModePolicy.published(LabStatus.Granted, lockedNow = false))
        assertEquals(LabStatus.NotGranted, LabModePolicy.published(LabStatus.NotGranted, lockedNow = true))
    }
}
