package uk.jarvis.mobile

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import uk.jarvis.mobile.contracts.CoreLabProtocol

/**
 * ADR 0054 slice 3 on the phone: a source's notes are read and video notes created through the Lab routes only (never edited or
 * deleted); a video note is checked for shape before sending; the same note keeps its request id until Core answers; and the list
 * shows Core's excerpt or its withheld reason, never anything the phone works out itself.
 */
class LabSourceNotesTest {
    private val notes = "${CoreLabProtocol.PHONE_SOURCES}/sre-book/notes"

    @Test
    fun theNotesRouteIsReadAndCreateOnly() {
        assertEquals(notes, LabRoutes.sourceNotes("sre-book"))
        assertTrue(LabRoutes.allowed(notes, "GET"))
        assertTrue(LabRoutes.allowed(notes, "POST"))
        assertFalse(LabRoutes.allowed(notes, "PUT"))
        assertFalse(LabRoutes.allowed(notes, "DELETE"))
        assertFalse(LabRoutes.allowed("/api/lab/v1/notes/0f4a3c52-6f0e-4c55-9b8e-1a7d2c0b5501", "PUT"))           // the owner's edit route
        assertFalse(LabRoutes.allowed("/api/lab/v1/notes/0f4a3c52-6f0e-4c55-9b8e-1a7d2c0b5501/delete", "POST"))   // and delete route
        assertFalse(LabRoutes.allowed("${CoreLabProtocol.PHONE_SOURCES}/Not A Key/notes", "GET"))
    }

    @Test
    fun timesAreSecondsOrMinutesAndSeconds() {
        assertEquals(95, LabSourceNotesPolicy.seconds("95"))
        assertEquals(95, LabSourceNotesPolicy.seconds("1:35"))
        assertEquals(3695, LabSourceNotesPolicy.seconds("1:01:35"))
        assertEquals(0, LabSourceNotesPolicy.seconds("0"))
        for (bad in listOf("", "1:60", "-5", "1.5", "a:10", "1::2", "1:2:3:4", "90000")) assertNull(bad, LabSourceNotesPolicy.seconds(bad))
        assertEquals("1:35", LabSourceNotesPolicy.clock(95)); assertEquals("1:01:35", LabSourceNotesPolicy.clock(3695))
    }

    @Test
    fun aVideoNoteIsCheckedForShapeOnly() {
        assertEquals("Write the note first.", LabSourceNotesPolicy.problem(" ", "https://example.com/v", "10"))
        assertEquals("Use the video's https address.", LabSourceNotesPolicy.problem("Note", "http://example.com/v", "10"))
        assertEquals("Give the time as seconds or minutes:seconds.", LabSourceNotesPolicy.problem("Note", "https://example.com/v", "1:75"))
        assertNull(LabSourceNotesPolicy.problem("Note", "https://example.com/v", "1:15"))
    }

    @Test
    fun theSameNoteKeepsItsRequestIdUntilCoreAnswers() {
        var issued = 0; val newId = { "id-${++issued}" }
        val first = LabSourceNotesReducer.pendingFor(LabSourcesView(), "sre-book", "Watch the SLO part", "https://example.com/v", 75, newId)
        val held = LabSourcesView(pendingNote = first)
        assertEquals(first, LabSourceNotesReducer.pendingFor(held, "sre-book", " Watch the SLO part ", "https://example.com/v ", 75, newId))   // a retry
        assertNotEquals(first.requestId, LabSourceNotesReducer.pendingFor(held, "sre-book", "Watch the SLO part", "https://example.com/v", 76, newId).requestId)
        assertNotEquals(first.requestId, LabSourceNotesReducer.pendingFor(held, "other", "Watch the SLO part", "https://example.com/v", 75, newId).requestId)

        // Core stored it: the list is Core's and the held id is released.
        val source = LabSourceDto(key = "sre-book", name = "SRE book")
        val page = LabSourceNotesDto("sre-book", listOf(LabSourceNoteDto(id = "n1", text = "Watch the SLO part", videoUrl = "https://example.com/v", timestampSeconds = 75)))
        val after = LabSourceNotesReducer.added(held.copy(busy = true), source, page, first)
        assertEquals((false to null), after.busy to after.pendingNote)
        assertEquals(page, after.notes["sre-book"])
        assertEquals("SRE book: video note added.", after.notice)
    }

    @Test
    fun aNoteShowsCoresExcerptOrItsReasonNeverMore() {
        val allowed = LabSourceNoteDto(text = "Key point", versionSequence = 2, start = 140, length = 30, excerpt = "Error budgets", truncated = true)
        assertEquals("Stored page 2, place 140", LabSourceNotesPolicy.anchor(allowed))
        assertEquals(listOf("“Error budgets…”"), LabSourceNotesPolicy.details(allowed))
        val withheld = allowed.copy(excerpt = null, withheld = listOf(LabSourceNoteWithheldDto("excerpt-not-permitted", "The source no longer allows excerpts.")))
        assertEquals(listOf("The source no longer allows excerpts."), LabSourceNotesPolicy.details(withheld))
        val video = LabSourceNoteDto(text = "SLOs", videoUrl = "https://example.com/v", timestampSeconds = 3695, videoNotice = "Transcript unavailable.", questionForLater = true)
        assertEquals("Video at 1:01:35", LabSourceNotesPolicy.anchor(video))
        assertEquals(listOf("Transcript unavailable.", "Question for later"), LabSourceNotesPolicy.details(video))
    }
}

/** LSNP-1, LSNP-2, LSNP-L1: notes never outlive the rights they were read under, Core's explained refusals end a retry, the form clears. */
class LabSourceNotesStalenessTest {
    private val sre = LabSourceDto(key = "sre-book", name = "SRE book", state = "Approved", permitted = "Link, Excerpt", revision = 3)
    private val other = LabSourceDto(key = "other", name = "Other", state = "Approved", permitted = "Link", revision = 1)
    private val page = LabSourceNotesDto("sre-book", listOf(LabSourceNoteDto(id = "n1", text = "SLOs", excerpt = "Error budgets", link = "https://example.com/p")))
    private val otherPage = LabSourceNotesDto("other", listOf(LabSourceNoteDto(id = "n2", text = "Other note")))
    private val held = LabPendingVideoNote("sre-book", "sig", "req-1")
    private val shown = LabSourcesView(shown = true, sources = listOf(sre, other), notes = mapOf("sre-book" to page, "other" to otherPage),
        versions = mapOf("sre-book" to LabSourceVersionsDto("sre-book"), "other" to LabSourceVersionsDto("other")), pendingNote = held)

    @Test
    fun anAppliedActionDropsThatSourcesNotesAndHeldNote() {
        val after = LabSourcesReducer.applied(shown.copy(pending = LabPendingAction("sre-book", "SRE book", LabSourceAction.Exclude, 3)),
            sre.copy(state = "Excluded", permitted = "", revision = 4))
        assertEquals(setOf("other"), after.notes.keys); assertEquals(setOf("other"), after.versions.keys)
        assertNull(after.pendingNote)
    }

    @Test
    fun aRefreshKeepsNotesOnlyForUnchangedSources() {
        val narrowed = LabSourcesReducer.refreshed(shown, listOf(sre.copy(permitted = "Link", revision = 4), other))
        assertEquals(setOf("other"), narrowed.notes.keys); assertEquals(setOf("other"), narrowed.versions.keys)
        assertEquals(held, narrowed.pendingNote)                                                   // still approved: the held note may still be sent
        val same = LabSourcesReducer.refreshed(shown, listOf(sre, other))
        assertEquals(setOf("sre-book", "other"), same.notes.keys)
        val excluded = LabSourcesReducer.refreshed(shown, listOf(sre.copy(state = "Excluded", revision = 4), other))
        assertNull(excluded.pendingNote); assertFalse(excluded.notes.containsKey("sre-book"))
        val gone = LabSourcesReducer.refreshed(shown, listOf(other))
        assertNull(gone.pendingNote); assertEquals(setOf("other"), gone.notes.keys)
    }

    @Test
    fun coresExplainedRefusalsEndTheRetryButOutagesKeepIt() {
        for (status in listOf(400, 404, 409)) assertTrue("$status", LabSourceNotesReducer.explainedByCore(status))
        for (status in listOf(401, 403, 429, 500, 502, 503)) assertFalse("$status", LabSourceNotesReducer.explainedByCore(status))
        val refused = LabSourceNotesReducer.refusedByCore(shown.copy(busy = true), "That note was deleted.")
        assertEquals(Triple(false, null, "That note was deleted."), Triple(refused.busy, refused.pendingNote, refused.notice))
        val outage = LabSourcesReducer.refused(shown.copy(busy = true), LabSourceFailure.Retry, null)    // a transient failure
        assertEquals(held, outage.pendingNote); assertEquals(LabSourcesReducer.UNREACHABLE, outage.notice)
    }

    @Test
    fun aStoredNoteAdvancesTheFormCounter() {
        val after = LabSourceNotesReducer.added(shown, sre, page, held)
        assertEquals(1, after.notesSaved)
        assertEquals(2, LabSourceNotesReducer.added(after, sre, page, held).notesSaved)
    }
}
