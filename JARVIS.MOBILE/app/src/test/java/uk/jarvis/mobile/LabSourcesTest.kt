package uk.jarvis.mobile

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import uk.jarvis.mobile.contracts.CoreLabProtocol

/** ADR 0045 and 0046 on the phone: which source routes Lab mode may reach, what it offers, and how it reads Core's refusals. */
class LabSourcesTest {
    private val list = CoreLabProtocol.PHONE_SOURCES

    @Test
    fun labModeReachesOnlyThePhoneSourceRoutes() {
        assertEquals("/api/lab/v1/phone-sources", list)
        assertTrue(LabRoutes.allowed(list, "GET"))
        assertTrue(LabRoutes.allowed(LabRoutes.sourceChallenge("google-sre-book"), "POST"))
        assertTrue(LabRoutes.allowed(LabRoutes.sourceActions("google-sre-book"), "POST"))
        assertEquals("$list/google-sre-book/challenge", LabRoutes.sourceChallenge("google-sre-book"))
        // Wrong method, wrong step, or a key that could escape the path.
        assertFalse(LabRoutes.allowed(list, "POST"))
        assertFalse(LabRoutes.allowed(LabRoutes.sourceActions("google-sre-book"), "GET"))
        assertFalse(LabRoutes.allowed("$list/google-sre-book/fetch", "POST"))
        assertFalse(LabRoutes.allowed("$list/google-sre-book", "GET"))
        for (key in listOf("", "Book", "a/b", "../source-pin", "a%2Fb", "a?b", "a".repeat(65)))
            assertFalse("key '$key' must not be reachable", LabRoutes.allowed("$list/$key/actions", "POST"))
        // The owner's routes and the PIN's own management are never reachable from the phone.
        for (path in listOf("/api/lab/v1/sources", "/api/lab/v1/sources/google-sre-book/actions", "/api/lab/v1/sources/google-sre-book/fetch",
            "/api/lab/v1/source-pin", "/api/lab/v1/source-pin/disable", "/api/lab/v1/source-pin/reenable"))
            for (method in listOf("GET", "POST", "PUT", "DELETE")) assertFalse("$method $path", LabRoutes.allowed(path, method))
        // The audio companion never reaches them either.
        assertFalse(CompanionRoutes.allowed(list, "GET"))
        assertFalse(CompanionRoutes.allowed(LabRoutes.sourceActions("google-sre-book"), "POST"))
    }

    @Test
    fun aPinIsSixToTwelveDigits() {
        assertTrue(LabSourcesPolicy.pinShaped("271828"))
        assertTrue(LabSourcesPolicy.pinShaped("123456789012"))
        for (bad in listOf("", "12345", "1234567890123", "27182a", " 271828", "２７１８２８")) assertFalse(bad, LabSourcesPolicy.pinShaped(bad))
    }

    @Test
    fun theOfferedActionsFollowTheSourceState() {
        val terms = LabSourceTermsDto("CC BY-NC-ND 4.0", "2026-11-30", "owner", true)
        fun source(state: String, checked: Boolean = true, neverFetch: Boolean = false) =
            LabSourceDto("k", "n", "https://example.org/", state, "Link", false, neverFetch, 1, if (checked) terms else null)
        assertEquals(listOf(LabSourceAction.Approve, LabSourceAction.Pause, LabSourceAction.Exclude), LabSourcesPolicy.actionsFor(source("Proposed")))
        // No terms check, or link-only for good: approval isn't offered.
        assertEquals(listOf(LabSourceAction.Pause, LabSourceAction.Exclude), LabSourcesPolicy.actionsFor(source("Proposed", checked = false)))
        assertEquals(listOf(LabSourceAction.Pause, LabSourceAction.Exclude), LabSourcesPolicy.actionsFor(source("Proposed", neverFetch = true)))
        assertEquals(listOf(LabSourceAction.Pause, LabSourceAction.Exclude, LabSourceAction.RestoreToProposed), LabSourcesPolicy.actionsFor(source("Approved")))
        assertEquals(listOf(LabSourceAction.Approve, LabSourceAction.Exclude, LabSourceAction.RestoreToProposed), LabSourcesPolicy.actionsFor(source("Paused")))
        assertEquals(listOf(LabSourceAction.RestoreToProposed), LabSourcesPolicy.actionsFor(source("Excluded")))
        assertEquals(listOf("Approve", "Pause", "Exclude", "RestoreToProposed"), LabSourceAction.entries.map { it.wire })
    }

    @Test
    fun aRefusalIsReadWithoutGuessing() {
        fun kind(error: Exception, revoked: Boolean = false) = LabSourcesPolicy.failure(error, revoked)
        assertEquals(LabSourceFailure.Revoke, kind(CoreHttpException(401, "revoked"), revoked = true))
        assertEquals(LabSourceFailure.GrantLost, kind(CoreHttpException(403, "not granted", CoreLabProtocol.REFUSAL_NOT_GRANTED)))
        assertEquals(LabSourceFailure.Locked, kind(CoreHttpException(403, "locked", CoreLabProtocol.REFUSAL_LOCKED)))
        // A 403 without Core's Lab reason is a wrong PIN or a spent challenge: never treated as a lost grant.
        assertEquals(LabSourceFailure.WrongPinOrChallenge, kind(CoreHttpException(403, "Wrong PIN.")))
        assertEquals(LabSourceFailure.PinLocked, kind(CoreHttpException(429, "Too many wrong PINs.")))
        assertEquals(LabSourceFailure.Conflict, kind(CoreHttpException(409, "changed")))
        assertEquals(LabSourceFailure.Retry, kind(CoreHttpException(500, "error")))
        assertEquals(LabSourceFailure.Retry, kind(java.io.IOException("offline")))
    }

    @Test
    fun aRowSaysWhatCoreSaid() {
        val checked = LabSourceDto("k", "n", "https://example.org/", "Approved", "Link, Excerpt", terms = LabSourceTermsDto("CC BY 4.0", "2026-12-01", "owner"))
        assertEquals("Terms: CC BY 4.0, checked 2026-12-01\nAllowed now: Link, Excerpt", LabSourcesPolicy.summary(checked))
        assertEquals("No terms check recorded: link only.\nAllowed now: nothing", LabSourcesPolicy.summary(LabSourceDto("k", "n", "r", "Proposed")))
    }

    private val book = LabSourceDto("google-sre-book", "SRE book", "https://sre.google/sre-book/", "Proposed", "Link", revision = 1,
        terms = LabSourceTermsDto("CC BY-NC-ND 4.0", "2026-11-30", "owner", true))
    private val asking = LabSourcesView(shown = true, sources = listOf(book, book.copy(key = "other")), busy = true,
        pending = LabPendingAction(book.key, book.name, LabSourceAction.Approve, 1))

    // One guess per challenge: after a wrong PIN the prompt stays open with Core's words, and nothing about the list changes.
    @Test
    fun aWrongPinKeepsThePromptOpen() {
        val after = LabSourcesReducer.refused(asking, LabSourceFailure.WrongPinOrChallenge, "Wrong PIN.")
        assertEquals(asking.pending, after.pending)
        assertEquals("Wrong PIN.", after.promptNotice)
        assertFalse(after.busy)
        assertEquals(asking.sources, after.sources)
        assertEquals("That PIN wasn't accepted.", LabSourcesReducer.refused(asking, LabSourceFailure.WrongPinOrChallenge, null).promptNotice)
    }

    @Test
    fun aLockoutOrConflictClosesThePromptWithCoresReason() {
        for (kind in listOf(LabSourceFailure.PinLocked, LabSourceFailure.Conflict)) {
            val after = LabSourcesReducer.refused(asking, kind, "Too many wrong PINs.")
            assertEquals(null, after.pending); assertEquals(null, after.promptNotice)
            assertEquals("Too many wrong PINs.", after.notice)
            assertFalse(after.busy)
        }
    }

    @Test
    fun anUnreachableCoreSaysNothingChangedAndALossOfAuthorityClearsThePanel() {
        val offline = LabSourcesReducer.refused(asking, LabSourceFailure.Retry, null)
        assertEquals(asking.pending, offline.pending)
        assertEquals(LabSourcesReducer.UNREACHABLE, offline.promptNotice)
        // While only listing, the same failure is shown on the list.
        val listing = LabSourcesReducer.refused(LabSourcesView(shown = true, loading = true), LabSourceFailure.Retry, null)
        assertEquals(LabSourcesReducer.UNREACHABLE, listing.notice); assertFalse(listing.loading)
        for (kind in listOf(LabSourceFailure.Revoke, LabSourceFailure.GrantLost, LabSourceFailure.Locked))
            assertEquals(LabSourcesView(), LabSourcesReducer.refused(asking, kind, "x"))
    }

    @Test
    fun anAppliedActionReplacesOnlyThatRowAndClosesThePrompt() {
        val approved = book.copy(state = "Approved", revision = 2)
        val after = LabSourcesReducer.applied(asking, approved)
        assertEquals(listOf(approved, book.copy(key = "other")), after.sources)
        assertEquals(null, after.pending); assertFalse(after.busy)
        assertEquals("SRE book: approve done.", after.notice)
        // A stored-pages list shown for that source is dropped (an exclusion purges it); another source's list stays.
        val page = LabSourceVersionsDto(book.key, 1, listOf(LabSourceVersionDto(1, status = "Stored")))
        val withLists = LabSourcesReducer.applied(asking.copy(versions = mapOf(book.key to page, "other" to page)), book.copy(state = "Excluded", revision = 2))
        assertEquals(setOf("other"), withLists.versions.keys)
    }

    // The view the app keeps has no field that could hold the PIN.
    @Test
    fun thePanelStateHasNowhereToKeepAPin() {
        val fields = (LabSourcesView::class.java.declaredFields + LabPendingAction::class.java.declaredFields).map { it.name.lowercase() }
        assertTrue(fields.none { "pin" in it || "challenge" in it || "token" in it })
    }

    // ADR 0047 on the phone: the stored pages of a source are readable, and shown in Core's own words.
    @Test
    fun theStoredPagesRouteIsReachableAndItsLinesSayWhatCoreSaid() {
        assertTrue(LabRoutes.allowed(LabRoutes.sourceVersions("google-sre-book"), "GET"))
        assertEquals("$list/google-sre-book/versions", LabRoutes.sourceVersions("google-sre-book"))
        assertFalse(LabRoutes.allowed(LabRoutes.sourceVersions("google-sre-book"), "POST"))
        assertFalse(LabRoutes.allowed("$list/../sources/versions", "GET"))
        assertFalse(LabRoutes.allowed("/api/lab/v1/sources/google-sre-book/versions", "GET"))   // the owner's route stays unreachable
        assertFalse(CompanionRoutes.allowed(LabRoutes.sourceVersions("google-sre-book"), "GET"))

        val stored = LabSourceVersionDto(2, "https://sre.google/sre-book/postmortem-culture/", "Postmortem Culture", "Full", 1234, "2026-12-03T02:15:09.1234567+00:00", "CC BY-NC-ND 4.0", "Stored")
        assertEquals("2026-12-03 02:15 UTC · Postmortem Culture · Stored · full text, 1234 bytes · CC BY-NC-ND 4.0", LabSourcesPolicy.versionLine(stored))
        assertEquals("2026-12-03 02:15 UTC · Postmortem Culture · Stored · excerpt, 80 bytes · CC BY-NC-ND 4.0", LabSourcesPolicy.versionLine(stored.copy(storedMode = "Excerpt", textBytes = 80)))
        assertEquals("2026-12-03 02:15 UTC · Untitled · Quarantined · Truncated by the extractor. · CC BY 4.0",
            LabSourcesPolicy.versionLine(stored.copy(title = "", status = "Quarantined", quarantineReason = "Truncated by the extractor.", licence = "CC BY 4.0")))
        assertEquals("2026-12-03 02:15 UTC · Postmortem Culture · Purged · CC BY-NC-ND 4.0", LabSourcesPolicy.versionLine(stored.copy(status = "Purged", textBytes = 0)))

        assertEquals("Nothing has been fetched for this site yet.", LabSourcesPolicy.versionsHeading(LabSourceVersionsDto("k", 0)))
        assertEquals("Stored pages (1)", LabSourcesPolicy.versionsHeading(LabSourceVersionsDto("k", 1, listOf(stored))))
        assertEquals("Stored pages: the newest 1 of 73", LabSourcesPolicy.versionsHeading(LabSourceVersionsDto("k", 73, listOf(stored))))
        // The phone's copy of a stored page has no field for the page text.
        assertTrue(LabSourceVersionDto::class.java.declaredFields.none { it.name.lowercase() == "text" })
    }
}
