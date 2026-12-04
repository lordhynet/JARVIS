package uk.jarvis.mobile

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import uk.jarvis.mobile.contracts.CoreLabProtocol

/** ADR 0050 on the phone: the routes it may reach, which strokes a box selects, the image size, the decisions offered and failures. */
class LabNotesTest {
    private val id = "0b6f1c2e-7a1d-4c3e-9f00-123456789abc"
    private val note = "1a2b3c4d-5e6f-4a1b-8c2d-0123456789ab"
    private fun stroke(sid: String, vararg xy: Pair<Float, Float>) = InkStroke(sid, InkLayer.Owner, 3f, 1, xy.map { InkPoint(it.first, it.second, 0.5f, 0) })
    private fun doc(vararg strokes: InkStroke) = InkDocument().also { d -> strokes.forEach { d.apply(InkOp.Add(it)) } }

    // LNPM1: Core refuses an anchor without a positive width and height, so a dot, a horizontal line and a vertical line, as
    // ordinary selections, must still give one; and the anchor covers the ink as drawn.
    @Test
    fun everySelectionGivesAnAnchorCoreAccepts() {
        val dot = stroke("dot", 10f to 10f)
        val across = stroke("across", 10f to 10f, 20f to 10f)
        val down = stroke("down", 10f to 10f, 10f to 20f)
        val slant = stroke("slant", 10f to 10f, 20f to 20f)
        val hairline = InkStroke("hair", InkLayer.Owner, 0f, 1, listOf(InkPoint(5f, 5f, 0.5f, 0)))
        for (s in listOf(dot, across, down, slant, hairline)) {
            val box = LabNotesPolicy.bounds(listOf(s))!!
            assertTrue("${s.id}: $box", box.width > 0f && box.height > 0f && box.width.isFinite() && box.height.isFinite())
            assertTrue(s.points.all { box.contains(it.x, it.y) })
        }
        assertEquals(InkBox(8.5f, 8.5f, 11.5f, 11.5f), LabNotesPolicy.bounds(listOf(dot)))
        assertEquals(InkBox(8.5f, 8.5f, 21.5f, 11.5f), LabNotesPolicy.bounds(listOf(across)))
        assertEquals(InkBox(4.5f, 4.5f, 5.5f, 5.5f), LabNotesPolicy.bounds(listOf(hairline)))
        // Several strokes: each with its own pen.
        val wide = InkStroke("wide", InkLayer.Owner, 10f, 1, listOf(InkPoint(30f, 30f, 0.5f, 0)))
        assertEquals(InkBox(8.5f, 8.5f, 35f, 35f), LabNotesPolicy.bounds(listOf(dot, wide)))
    }

    @Test
    fun thePhoneReachesANotebooksNotesAskAndDecisionsOnly() {
        assertTrue(LabRoutes.allowed(LabRoutes.notes(id), "GET"))
        assertTrue(LabRoutes.allowed(LabRoutes.ask(id), "POST"))
        assertTrue(LabRoutes.allowed(LabRoutes.decision(id, note), "POST"))
        assertFalse(LabRoutes.allowed(LabRoutes.notes(id), "POST"))
        assertFalse(LabRoutes.allowed(LabRoutes.ask(id), "GET"))
        assertFalse(LabRoutes.allowed("${CoreLabProtocol.NOTEBOOKS}/$id/notes/not-an-id/decision", "POST"))
        assertFalse(LabRoutes.allowed("${CoreLabProtocol.NOTEBOOKS}/$id/notes/$note", "POST"))
        // The audio companion still reaches none of them.
        assertFalse(CompanionRoutes.allowed(LabRoutes.ask(id), "POST"))
        assertFalse(CompanionRoutes.allowed(LabRoutes.notes(id), "GET"))
    }

    @Test
    fun aBoxSelectsOnlyOwnerStrokesWhollyInsideIt() {
        val inside = stroke("in", 10f to 10f, 20f to 20f)
        val partly = stroke("part", 10f to 10f, 200f to 200f)
        val outside = stroke("out", 300f to 300f)
        val d = doc(inside, partly, outside)
        assertEquals(listOf("in"), LabNotesPolicy.selected(d, InkBox.spanning(50f, 50f, 0f, 0f)).map { it.id })   // dragged either way
        assertTrue(LabNotesPolicy.selected(d, InkBox(0f, 0f, 0f, 50f)).isEmpty())                                  // an empty box
        assertEquals(InkBox(8.5f, 8.5f, 21.5f, 21.5f), LabNotesPolicy.bounds(listOf(inside)))   // the 3 dp pen around the points
        assertNull(LabNotesPolicy.bounds(emptyList()))
        // At most 500, in drawing order.
        val many = doc(*Array(600) { stroke("s$it", 1f to 1f) })
        assertEquals(500, LabNotesPolicy.selected(many, InkBox(0f, 0f, 10f, 10f)).size)
    }

    @Test
    fun theImageFitsWithin1024AndIsNeverEnlarged() {
        val (small, w, h) = LabNotesPolicy.imageSize(InkBox(0f, 0f, 100f, 50f))
        assertEquals(Triple(1f, 116, 66), Triple(small, w, h))
        val (scale, bw, bh) = LabNotesPolicy.imageSize(InkBox(0f, 0f, 4000f, 1000f))
        assertTrue(scale < 1f); assertEquals(1024, bw); assertTrue(bh in 1..1024)
        val (_, tw, th) = LabNotesPolicy.imageSize(InkBox(0f, 0f, 0f, 0f), padding = 0f)
        assertEquals(1 to 1, tw to th)
    }

    @Test
    fun aQuestionNeedsTextAndASelection() {
        val s = listOf(stroke("a", 1f to 1f))
        assertTrue(LabNotesPolicy.askable("Is this right?", s))
        assertFalse(LabNotesPolicy.askable("   ", s))
        assertFalse(LabNotesPolicy.askable("Is this right?", emptyList()))
        assertFalse(LabNotesPolicy.askable("q".repeat(501), s))
    }

    @Test
    fun theDecisionsOfferedMirrorCoresRules() {
        val proposed = LabNoteDto(id = note, proposedAgainstRevision = 3, status = "Proposed")
        assertEquals(listOf(LabNoteDecision.Accept, LabNoteDecision.Reject), LabNotesPolicy.decisionsFor(proposed, 3))
        assertEquals(listOf(LabNoteDecision.Reject), LabNotesPolicy.decisionsFor(proposed, 4))                     // the drawing moved on
        val accepted = proposed.copy(status = "Accepted")
        assertEquals(listOf(LabNoteDecision.Reject, LabNoteDecision.Undo), LabNotesPolicy.decisionsFor(accepted, 3))
        assertEquals(listOf(LabNoteDecision.Reject), LabNotesPolicy.decisionsFor(accepted.copy(undoUsed = true), 3))
        assertEquals(listOf(LabNoteDecision.Reject), LabNotesPolicy.decisionsFor(proposed.copy(status = "Stale"), 4))
        assertEquals("AI note, not verified", LabNotesPolicy.caption(proposed))
        assertEquals("AI note, not verified · Your drawing changed since this was written.", LabNotesPolicy.caption(proposed.copy(status = "Stale")))
    }

    @Test
    fun failuresAreReadAsForOtherLabRequests() {
        assertEquals(LabNoteFailure.Revoke, LabNotesPolicy.failure(CoreHttpException(401, "x"), revoked = true))
        assertEquals(LabNoteFailure.GrantLost, LabNotesPolicy.failure(CoreHttpException(403, "x", CoreLabProtocol.REFUSAL_NOT_GRANTED), false))
        assertEquals(LabNoteFailure.Locked, LabNotesPolicy.failure(CoreHttpException(403, "x", CoreLabProtocol.REFUSAL_LOCKED), false))
        assertEquals(LabNoteFailure.Gone, LabNotesPolicy.failure(CoreHttpException(410, "x"), false))
        assertEquals(LabNoteFailure.Gone, LabNotesPolicy.failure(CoreHttpException(404, "x"), false))
        assertEquals(LabNoteFailure.DrawingChanged, LabNotesPolicy.failure(CoreHttpException(409, "x"), false))
        assertEquals(LabNoteFailure.Refused, LabNotesPolicy.failure(CoreHttpException(503, "switched off"), false))
        assertEquals(LabNoteFailure.Refused, LabNotesPolicy.failure(CoreHttpException(403, "no reason"), false))
        assertEquals(LabNoteFailure.Retry, LabNotesPolicy.failure(java.io.IOException("offline"), false))
        assertEquals("Answered: the note is on your drawing.", LabNotesPolicy.outcome(LabAskResultDto(state = "Stored")))
        assertEquals("Your drawing changed during the question.", LabNotesPolicy.outcome(LabAskResultDto(state = "Discarded", reason = "Your drawing changed during the question.")))
    }

    /** An ask names an exact revision of Core's copy, so it is offered only when the notebook is fully synced. */
    @Test
    fun aQuestionIsAskedOnlyAboutCoresExactCopy() {
        val synced = InkSyncState(incarnation = "inc", revision = 4, syncedOps = 7)
        assertTrue(LabNotesPolicy.askReady(synced, ops = 7))
        assertFalse(LabNotesPolicy.askReady(synced, ops = 8))                                          // a stroke not yet synced
        assertFalse(LabNotesPolicy.askReady(synced.copy(incarnation = null), ops = 7))                  // never created on Core
        assertFalse(LabNotesPolicy.askReady(synced.copy(deletedOnCore = true), ops = 7))
        assertFalse(LabNotesPolicy.askReady(synced.copy(pendingOperation = "op", pendingOps = 7), ops = 7))   // a save in flight
    }

    /** A retry of the same question keeps its request ID; anything that changes the question gets a new one. */
    @Test
    fun theSameQuestionIsRecognisedForItsRetry() {
        val key = LabNotesPolicy.askKey(id, 4, listOf("b", "a"), " Is this right? ")
        assertEquals(key, LabNotesPolicy.askKey(id, 4, listOf("a", "b"), "Is this right?"))
        assertTrue(key != LabNotesPolicy.askKey(id, 5, listOf("a", "b"), "Is this right?"))
        assertTrue(key != LabNotesPolicy.askKey(id, 4, listOf("a"), "Is this right?"))
        assertTrue(key != LabNotesPolicy.askKey(id, 4, listOf("a", "b"), "Is this wrong?"))
    }
}
