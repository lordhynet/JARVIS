package uk.jarvis.mobile

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlinx.coroutines.async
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

    // LNS2: notes are judged against the drawing as it is now. With unsynced edits only Reject is offered; once Core holds a newer
    // revision, a proposed note shows as moved on before Core's own Stale arrives, and an accepted one stays accepted without Undo.
    @Test
    fun notesAreJudgedAgainstTheCurrentDrawing() {
        val proposed = LabNoteDto(id = note, proposedAgainstRevision = 3, status = "Proposed")
        val accepted = proposed.copy(status = "Accepted")
        for (n in listOf(proposed, accepted)) assertEquals(listOf(LabNoteDecision.Reject), LabNotesPolicy.decisionsFor(n, LabNotesPolicy.NO_REVISION))
        assertTrue(LabNotesPolicy.moved(proposed, 4)); assertTrue(LabNotesPolicy.moved(proposed, LabNotesPolicy.NO_REVISION))
        assertFalse(LabNotesPolicy.moved(proposed, 3))
        assertFalse(LabNotesPolicy.moved(accepted, 4))                                                   // ADR 0050 keeps accepted notes
        assertEquals("AI note, not verified · Your drawing changed since this was written.", LabNotesPolicy.caption(proposed, 4))
        assertEquals("AI note, not verified", LabNotesPolicy.caption(accepted, 4))
    }

    // LNS2 R3, trigger A: another device saved revision 2; this phone, still at 1, had an action refused. Revision 1 is contradicted:
    // only Reject is offered, and a notes-only refresh (same local revision) doesn't bring Accept or Undo back. Reconciliation to
    // revision 2 does. Another notebook is unaffected.
    @Test
    fun aRefusedRevisionStaysUnusableUntilReconciliation() {
        var local: Pair<String, Long>? = "nb" to 1L
        val fence = LabNotesFence { local }
        val proposed = LabNoteDto(id = note, proposedAgainstRevision = 1, status = "Proposed")
        val accepted = proposed.copy(status = "Accepted")
        assertEquals(1L, fence.current())
        fence.contradict("nb", 1)
        repeat(2) {                                                                      // a refresh publishes again: still unusable
            val now = fence.publish { it }
            assertEquals(LabNotesPolicy.NO_REVISION, now)
            assertEquals(listOf(LabNoteDecision.Reject), LabNotesPolicy.decisionsFor(proposed, now))
            assertEquals(listOf(LabNoteDecision.Reject), LabNotesPolicy.decisionsFor(accepted, now))
            assertTrue(LabNotesPolicy.moved(proposed, now)); assertFalse(LabNotesPolicy.moved(accepted, now))   // accepted stays accepted
        }
        local = "other" to 1L; assertEquals(1L, fence.current())                       // another notebook
        local = "nb" to 2L                                                               // reload or merge, then sync
        assertEquals(2L, fence.current())
        val current = proposed.copy(proposedAgainstRevision = 2)
        assertEquals(listOf(LabNoteDecision.Accept, LabNoteDecision.Reject), LabNotesPolicy.decisionsFor(current, fence.current()))
        assertEquals(listOf(LabNoteDecision.Reject, LabNoteDecision.Undo), LabNotesPolicy.decisionsFor(current.copy(status = "Accepted"), fence.current()))
        fence.contradict("nb", 1); assertEquals(2L, fence.current())                    // an older refusal doesn't undo the reconciliation
    }

    // LNS2 R3, trigger B: a list or ask completion is publishing (it holds the fence) when an edit makes the drawing unsynced. The edit's
    // own publication waits for it and comes last, and the completion never carries an earlier-read revision: the final state is
    // NO_REVISION. Real threads, bounded waits.
    @Test
    fun anEditsInvalidationIsNeverOverwrittenByAnOlderCompletion() {
        var local: Pair<String, Long>? = "nb" to 1L
        val fence = LabNotesFence { local }
        val published = java.util.concurrent.atomic.AtomicLong(42)
        val inside = java.util.concurrent.CountDownLatch(1); val release = java.util.concurrent.CountDownLatch(1)
        val completion = Thread { fence.publish { r -> inside.countDown(); release.await(5, java.util.concurrent.TimeUnit.SECONDS); published.set(r) } }
        completion.start()
        assertTrue(inside.await(5, java.util.concurrent.TimeUnit.SECONDS))
        local = null                                                                     // the edit has run: unsynced
        val edit = Thread { fence.publish { r -> published.set(r) } }
        edit.start()
        edit.join(300); assertTrue(edit.isAlive)                                         // the edit's publication waits its turn
        release.countDown()
        completion.join(5000); edit.join(5000)
        assertFalse(completion.isAlive || edit.isAlive)
        assertEquals(LabNotesPolicy.NO_REVISION, published.get())
        // And a completion that starts after the edit reads the edit's state, not anything earlier.
        assertEquals(LabNotesPolicy.NO_REVISION, fence.publish { it })
    }

    // LNS4/LNS5: the post-409 recovery, driven through its real transitions with recorded effects.
    private data class View(val revision: Long = 0, val busy: Boolean = false, val loading: Boolean = false, val notice: String? = null)
    private class Recorded(var local: Pair<String, Long>? = "nb" to 1L, var current: Boolean = true) {
        val fence = LabNotesFence { local }
        val lifecycle = Any()                                          // stands for the ViewModel's inkLock, under which the Lab closes
        var view = View(busy = true)                                   // the notes view the action's answer would update
        var checked: (() -> Unit)? = null                              // runs just after a successful currentness check
        val authority = mutableListOf<Exception>()
        val presented = mutableListOf<Pair<LabNoteRecovery.Outcome, Long>>()
        var conflicts = 0
        // The phone's own rule for "revoked": a privacy change or a 401.
        private fun revoked(e: Exception) = e is CorePrivacyException || e is CoreHttpException && e.status == 401
        fun recovery(read: suspend (String) -> Long) = LabNoteRecovery(fence, read, { LabNotesPolicy.failure(it, revoked(it)) },
            { authority += it }, { current.also { if (it) checked?.invoke() } },
            { o, r -> presented += o to r; view = view.copy(revision = r, busy = false, loading = false, notice = o.name) }, { conflicts++ }, lifecycle)
        /** What closeInkLocked does: under the lifecycle lock, retire the action and open a new view that is busy with its own work. */
        fun retireAndReopen(next: View) = synchronized(lifecycle) { current = false; local = "nb" to 3L; view = next }
    }

    // LNS4: a recovery read refused for a known loss of authority goes to the Lab's handler and nothing else happens; other failures
    // leave Core's revision unknown (Accept and Undo withheld, no conflict prompt); cancellation propagates untouched.
    @Test
    fun aRecoveryReadRefusedForAuthorityGoesToTheLabsHandlerOnly() = kotlinx.coroutines.runBlocking {
        val losses = listOf(CoreHttpException(401, "x"), CorePrivacyException(), CoreHttpException(403, "x", CoreLabProtocol.REFUSAL_NOT_GRANTED),
            CoreHttpException(403, "x", CoreLabProtocol.REFUSAL_LOCKED))
        for (loss in losses) {
            val r = Recorded()
            assertEquals(LabNoteRecovery.Outcome.Authority, r.recovery { throw loss }.afterRefusal("nb", 1))
            assertEquals(listOf<Exception>(loss), r.authority)
            assertTrue(r.presented.isEmpty()); assertEquals(0, r.conflicts)
            assertEquals(1L, r.fence.current())                                          // no recovery mutation
        }
        for (other in listOf<Exception>(CoreHttpException(403, "x"), java.io.IOException("offline"), CoreHttpException(503, "x"))) {
            val r = Recorded()
            assertEquals(LabNoteRecovery.Outcome.Unknown, r.recovery { throw other }.afterRefusal("nb", 1))
            assertTrue(r.authority.isEmpty()); assertEquals(0, r.conflicts)
            assertEquals(listOf(LabNoteRecovery.Outcome.Unknown to LabNotesPolicy.NO_REVISION), r.presented)
        }
        val gone = Recorded()
        assertEquals(LabNoteRecovery.Outcome.Gone, gone.recovery { throw CoreHttpException(410, "x") }.afterRefusal("nb", 1))
        assertEquals(1L, gone.fence.current()); assertEquals(0, gone.conflicts)
        val cancelled = Recorded()
        val thrown = runCatching { cancelled.recovery { throw kotlinx.coroutines.CancellationException("closed") }.afterRefusal("nb", 1) }.exceptionOrNull()
        assertTrue(thrown is kotlinx.coroutines.CancellationException)
        assertTrue(cancelled.authority.isEmpty() && cancelled.presented.isEmpty()); assertEquals(1L, cancelled.fence.current())
    }

    // LNS5: a recovery read held across a close and reopen (or a reload, or a switch of notebook or client) changes nothing when it
    // finally answers, even that Core is ahead. A still-current answer presents the normal choices; one about something else contradicts
    // nothing.
    @Test
    fun anOldRecoveryAnswerChangesNothingAndACurrentOneOffersReconciliation() = kotlinx.coroutines.runBlocking {
        val old = Recorded()
        val answer = kotlinx.coroutines.CompletableDeferred<Long>()
        val pending = async { old.recovery { answer.await() }.afterRefusal("nb", 1) }
        kotlinx.coroutines.yield()
        old.current = false; old.local = "nb" to 3L                                      // closed, reopened and reloaded meanwhile
        answer.complete(2)                                                                // A's answer: Core was ahead of A's revision 1
        assertEquals(LabNoteRecovery.Outcome.Stale, pending.await())
        assertTrue(old.presented.isEmpty()); assertEquals(0, old.conflicts)
        assertEquals(3L, old.fence.current())                                            // the newer drawing's revision is untouched
        old.local = "nb" to 1L; assertEquals(1L, old.fence.current())                    // and nothing was contradicted

        val now = Recorded()
        assertEquals(LabNoteRecovery.Outcome.Ahead, now.recovery { 2L }.afterRefusal("nb", 1))
        assertEquals(listOf(LabNoteRecovery.Outcome.Ahead to LabNotesPolicy.NO_REVISION), now.presented)
        assertEquals(1, now.conflicts)                                                    // reload, merge or save a copy is offered

        val other = Recorded()
        assertEquals(LabNoteRecovery.Outcome.NotMoved, other.recovery { 1L }.afterRefusal("nb", 1))
        assertEquals(listOf(LabNoteRecovery.Outcome.NotMoved to 1L), other.presented); assertEquals(0, other.conflicts)
    }

    // LNS5 R5: the answer passes its currentness check and pauses before its effects; a close and reopen is attempted then. The close
    // waits for the lifecycle lock, so the old effects land on the old view and the reopened view, busy with new work, is left exactly
    // as it was opened. Real threads, bounded waits.
    @Test
    fun aCloseCantSlipBetweenTheCheckAndTheEffects() {
        val r = Recorded()
        val passed = java.util.concurrent.CountDownLatch(1); val go = java.util.concurrent.CountDownLatch(1)
        r.checked = { passed.countDown(); go.await(5, java.util.concurrent.TimeUnit.SECONDS) }
        var outcome: LabNoteRecovery.Outcome? = null
        val answer = Thread { outcome = kotlinx.coroutines.runBlocking { r.recovery { 2L }.afterRefusal("nb", 1) } }
        answer.start()
        assertTrue(passed.await(5, java.util.concurrent.TimeUnit.SECONDS))
        val reopened = View(revision = 3, busy = true, loading = true, notice = "new")
        val close = Thread { r.retireAndReopen(reopened) }
        close.start()
        close.join(300); assertTrue(close.isAlive)                      // the close waits for the answer's effects to finish
        go.countDown()
        answer.join(5000); close.join(5000)
        assertFalse(answer.isAlive || close.isAlive)
        assertEquals(LabNoteRecovery.Outcome.Ahead, outcome)             // it was current when checked, so it applied then
        assertEquals(reopened, r.view)                                    // and the reopened view is untouched afterwards
        // A later answer from the retired action changes nothing in the reopened view.
        assertEquals(LabNoteRecovery.Outcome.Stale, kotlinx.coroutines.runBlocking { r.recovery { 2L }.afterRefusal("nb", 1) })
        assertEquals(reopened, r.view)
    }

    // LNS6: notes belong to one notebook. Following the same notebook keeps them; a switch (a copy committed as a new notebook, a fresh
    // start) retires them: the generation moves on so delayed list, ask and decision results for the old notebook are dropped, and its
    // pending IDs go. A failed switch leaves the same notebook open and retires nothing. Closing the Lab retires everything.
    @Test
    fun switchingNotebookRetiresTheOldNotebooksNotes() {
        val s = LabNotesSession()
        assertFalse(s.follow("A"))                                       // the first notebook: nothing to retire
        val a = s.generation
        val ask = s.asks.claim("q"); s.decisions.claim("d")
        assertFalse(s.follow("A")); assertEquals(a, s.generation)       // same notebook (also a failed copy): A's context stays
        assertEquals(ask, s.asks.held("q"))
        assertTrue(s.follow("B"))                                        // the copy committed: B is open
        assertTrue(s.generation != a)                                    // A's delayed results no longer match
        assertNull(s.asks.held("q")); assertNull(s.decisions.held("d"))
        assertEquals("B", s.notebook)
        val b = s.generation
        assertFalse(s.follow("B")); assertEquals(b, s.generation)       // B's own later requests are current
        s.retire(); assertTrue(s.generation != b); assertNull(s.notebook) // the Lab closed
        assertFalse(s.follow("B"))                                       // reopening starts afresh without a second retirement
    }

    // LNS6 R7: a list, ask or decision captured notebook A, then a copy committed B before the request was admitted. The admission of
    // the stale A capture is refused and leaves B's session exactly as it was (notebook, generation, pending IDs); A's already dispatched
    // result carries A's generation and is dropped. The normal cases still work: admitting the open notebook, a first notebook, a failed copy.
    @Test
    fun aCaptureFromBeforeASwitchCantRewindTheNotebook() {
        val s = LabNotesSession()
        val a = s.admit("A", open = "A")!!                               // A open: admitted
        assertFalse(a.cleared)
        s.follow("B")                                                    // the copy committed: B is open
        val b = s.generation
        val pending = s.asks.claim("b-question")
        assertNull(s.admit("A", open = "B"))                             // the stale A list, ask or decision is refused
        assertEquals("B", s.notebook); assertEquals(b, s.generation)    // B untouched
        assertEquals(pending, s.asks.held("b-question"))
        assertTrue(a.generation != s.generation)                        // A's dispatched result can't match
        assertNull(s.admit("A", open = null))                            // nothing open: refused too
        assertEquals(LabNotesSession.Admission(b, false), s.admit("B", open = "B"))   // B's own requests are admitted
        val failed = LabNotesSession(); failed.admit("A", "A"); val g = failed.generation
        assertEquals(LabNotesSession.Admission(g, false), failed.admit("A", "A"))      // a failed copy left A open: A still admitted
    }

    // LNS6 R8: admission and its initial effects (pending ID, loading or busy flag) are one commit under the lifecycle lock, the lock a
    // switch of notebook takes. A switch attempted right after admission waits; when it runs it clears the view, so the newer notebook
    // is never left loading or holding the old request's ID. Real threads, bounded waits; the same shape as the ViewModel's admission.
    @Test
    fun aSwitchCantLandBetweenAdmissionAndItsInitialEffects() {
        val s = LabNotesSession(); val lifecycle = Any()
        var view = View()
        s.follow("A")
        val admitted = java.util.concurrent.CountDownLatch(1); val go = java.util.concurrent.CountDownLatch(1)
        val load = Thread {
            synchronized(lifecycle) {
                val a = s.admit("A", "A") ?: return@synchronized
                admitted.countDown(); go.await(5, java.util.concurrent.TimeUnit.SECONDS)
                s.asks.claim("q"); view = view.copy(loading = true, revision = a.generation.toLong())
            }
        }
        load.start()
        assertTrue(admitted.await(5, java.util.concurrent.TimeUnit.SECONDS))
        val copy = Thread { synchronized(lifecycle) { if (s.follow("B")) view = View() } }   // what a committed copy does
        copy.start()
        copy.join(300); assertTrue(copy.isAlive)                          // the switch waits for the admission's effects
        go.countDown()
        load.join(5000); copy.join(5000)
        assertFalse(load.isAlive || copy.isAlive)
        assertEquals(View(), view)                                         // B starts clean: not loading, nothing from A
        assertNull(s.asks.held("q")); assertEquals("B", s.notebook)
        assertNotNull(s.admit("B", "B"))                                   // and B's own refresh is admitted
    }

    // LNS1: an older request completing after the notes were closed and reopened releases only its own ID; the newer request under the
    // same key keeps its ID, so its retry replays. The same holds for decision operations.
    @Test
    fun anOlderCompletionNeverReleasesANewerRequestsId() {
        val ids = LabPendingIds()
        val a = ids.claim("k")
        assertEquals(a, ids.claim("k"))                    // a retry in the same session reuses the ID
        ids.clear()                                        // the notes close (background, access check)
        val b = ids.claim("k")                             // a new explicit ask, same notebook, revision, selection and question
        assertTrue(a != b)
        ids.release("k", a)                                // A's late answer or refusal arrives
        assertEquals(b, ids.held("k")); assertEquals(b, ids.claim("k"))   // B timed out: its retry still carries B
        ids.release("k", b)
        assertNull(ids.held("k"))
        val decisions = LabPendingIds()
        val first = decisions.claim("n:Accept:1"); decisions.clear(); val second = decisions.claim("n:Accept:1")
        decisions.release("n:Accept:1", first)
        assertEquals(second, decisions.held("n:Accept:1"))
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
