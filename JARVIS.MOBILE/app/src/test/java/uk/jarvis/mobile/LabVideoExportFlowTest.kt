package uk.jarvis.mobile

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.async
import kotlinx.coroutines.runBlocking
import uk.jarvis.mobile.contracts.CoreLabProtocol

/**
 * LEP-H1: the video export's lifecycle rules. A request survives the "save as" screen and the access check that follows it; a
 * document returned while locked, outside Lab mode, refused or without a request is discarded; leaving the app stops only an export
 * that is already rendering. LEP-M1: only a real loss of authority closes the Lab on an explanations read.
 */
class LabVideoExportFlowTest {
    @Test
    fun aPendingExportWaitsForTheAccessCheckThenStarts() {
        // The picker stops the activity: onBackground sets the Lab status to null, then onForeground checks again.
        assertEquals(LabExportGate.Wait, LabVideoExportPolicy.gate(pending = true, locked = false, mode = AppMode.Lab, lab = null))
        assertEquals(LabExportGate.Wait, LabVideoExportPolicy.gate(true, false, AppMode.Lab, LabStatus.Checking))
        assertEquals(LabExportGate.Start, LabVideoExportPolicy.gate(true, false, AppMode.Lab, LabStatus.Granted))
        assertEquals(LabExportGate.Start, LabVideoExportPolicy.gate(true, false, AppMode.Lab, LabStatus.Offline))
    }

    @Test
    fun aDocumentIsDiscardedWhenTheExportMayNotRun() {
        assertEquals(LabExportGate.Discard, LabVideoExportPolicy.gate(pending = false, locked = false, mode = AppMode.Lab, lab = LabStatus.Granted))   // no request (process restarted)
        assertEquals(LabExportGate.Discard, LabVideoExportPolicy.gate(true, locked = true, mode = AppMode.Lab, lab = LabStatus.Granted))
        assertEquals(LabExportGate.Discard, LabVideoExportPolicy.gate(true, false, AppMode.AudioOnly, LabStatus.Granted))
        for (status in listOf(LabStatus.NotGranted, LabStatus.Locked, LabStatus.Unreachable))
            assertEquals(status.name, LabExportGate.Discard, LabVideoExportPolicy.gate(true, false, AppMode.Lab, status))
    }

    @Test
    fun leavingTheAppStopsOnlyARenderingExport() {
        assertTrue(LabVideoExportPolicy.cancelOnBackground(exporting = true))
        assertFalse(LabVideoExportPolicy.cancelOnBackground(exporting = false))   // waiting on the "save as" screen: kept
    }

    @Test
    fun theFileNameNamesTheLessonAndVersion() {
        val lesson = LabExplanation(id = "queue-retries", version = 3, title = "Retries", concept = "Queues", analogyLimit = "None", scenes = emptyList())
        assertEquals("jarvis-queue-retries-v3.mp4", LabPendingVideoExport(lesson, narrated = true, reducedMotion = false).fileName)
    }

    @Test
    fun onlyARealLossOfAuthorityClosesTheLab() {
        assertTrue(LabExplanationsView.authorityLoss(CoreHttpException(401, "x"), revoked = true))
        assertTrue(LabExplanationsView.authorityLoss(CoreHttpException(403, "x", CoreLabProtocol.REFUSAL_NOT_GRANTED), revoked = false))
        assertTrue(LabExplanationsView.authorityLoss(CoreHttpException(403, "x", CoreLabProtocol.REFUSAL_LOCKED), revoked = false))
        assertFalse(LabExplanationsView.authorityLoss(CoreHttpException(403, "x"), revoked = false))          // a 403 without Core's Lab reason
        assertFalse(LabExplanationsView.authorityLoss(CoreHttpException(500, "x"), revoked = false))
        assertFalse(LabExplanationsView.authorityLoss(java.io.IOException("offline"), revoked = false))
    }
    // LEP-M3: a cancelled wait still discards the document and clears the pending state.
    @Test
    fun aCancelledWaitStillDiscardsTheDocument() = runBlocking {
        for (removed in listOf(true, false)) {
            var discarded = 0; var ran = false; val published = mutableListOf<LabVideoExportView>()
            val gate = CompletableDeferred<LabExportGate>()
            val job = async(start = CoroutineStart.UNDISPATCHED) {
                LabVideoExportPolicy.settle({ gate.await() }, { discarded++; removed }, { ran = true }, { published += it })
            }
            job.cancel(); runCatching { job.await() }
            assertEquals(1, discarded); assertFalse(ran)
            assertEquals(listOf(LabVideoExportView(message = if (removed) LabVideoExportPolicy.NOT_ALLOWED else LabVideoExportPolicy.REMOVE_INCOMPLETE)), published)
            assertFalse(published.single().pending)
        }
    }

    @Test
    fun settleRunsOnlyOnStartAndDiscardsOtherwise() = runBlocking {
        var discarded = 0; var ran = 0; val published = mutableListOf<LabVideoExportView>()
        LabVideoExportPolicy.settle({ LabExportGate.Start }, { discarded++; true }, { ran++ }, { published += it })
        assertEquals(1, ran); assertEquals(0, discarded); assertTrue(published.isEmpty())
        LabVideoExportPolicy.settle({ LabExportGate.Discard }, { discarded++; true }, { ran++ }, { published += it })
        LabVideoExportPolicy.settle({ LabExportGate.Wait }, { discarded++; true }, { ran++ }, { published += it })   // the wait timed out
        assertEquals(1, ran); assertEquals(2, discarded); assertEquals(2, published.size)
    }
}
