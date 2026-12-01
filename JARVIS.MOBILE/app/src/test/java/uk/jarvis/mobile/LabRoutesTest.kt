package uk.jarvis.mobile

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import uk.jarvis.mobile.contracts.CoreCompanionRoutes
import uk.jarvis.mobile.contracts.CoreLabProtocol

/** ADR 0041: Lab mode and audio-only mode reach separate, non-overlapping Core surfaces. */
class LabRoutesTest {
    @Test
    fun labModeReachesOnlyTheLabAccessCheck() {
        assertTrue(LabRoutes.allowed(CoreLabProtocol.ACCESS, "GET"))
        assertFalse(LabRoutes.allowed(CoreLabProtocol.ACCESS, "POST"))
        assertFalse(LabRoutes.allowed("/api/lab/v1/notebooks", "GET"))   // notebook routes come in a later slice
        assertFalse(LabRoutes.allowed("/api/learning", "GET"))
        for (path in CoreCompanionRoutes.getPaths) assertFalse("$path must not be a Lab route", LabRoutes.allowed(path, "GET"))
    }

    @Test
    fun theAudioCompanionNeverReachesLabRoutes() {
        assertFalse(CompanionRoutes.allowed(CoreLabProtocol.ACCESS, "GET"))
        assertFalse(CompanionRoutes.allowed("/api/lab/v1/notebooks", "POST"))
    }

    @Test
    fun theLockReportIsExplicit() {
        assertEquals("locked", LabRoutes.lockReport(keyguardLocked = true))
        assertEquals("unlocked", LabRoutes.lockReport(keyguardLocked = false))
    }

    // LS2: the saved presentation mode; anything but an exact "Lab" is Audio-only.
    @Test
    fun theSavedModeIsReadConservatively() {
        assertEquals(AppMode.Lab, LabModePolicy.modeFrom("Lab"))
        assertEquals(AppMode.AudioOnly, LabModePolicy.modeFrom(null))
        assertEquals(AppMode.AudioOnly, LabModePolicy.modeFrom("AudioOnly"))
        assertEquals(AppMode.AudioOnly, LabModePolicy.modeFrom("lab"))
    }

    // LS3: a pairing offer or an active recording always takes priority over the Lab screen.
    @Test
    fun pairingAndRecordingTakePriorityOverLab() {
        assertTrue(LabModePolicy.showLab(connected = true, mode = AppMode.Lab, pairingOffered = false, recordingActive = false))
        assertFalse(LabModePolicy.showLab(connected = true, mode = AppMode.Lab, pairingOffered = true, recordingActive = false))
        assertFalse(LabModePolicy.showLab(connected = true, mode = AppMode.Lab, pairingOffered = false, recordingActive = true))
        assertFalse(LabModePolicy.showLab(connected = false, mode = AppMode.Lab, pairingOffered = false, recordingActive = false))
        assertFalse(LabModePolicy.showLab(connected = true, mode = AppMode.AudioOnly, pairingOffered = false, recordingActive = false))
    }

    // LS1: a loss of authority is never shown as a Lab status; it goes to the existing revocation. An ordinary 403 is
    // "not granted"; a transport failure stays recoverable.
    @Test
    fun aLossOfAuthorityIsHandedToRevocationNotShownAsAStatus() {
        assertEquals(null, LabModePolicy.statusFor(CorePrivacyException(eraseLegacy = true), revoked = true))
        assertEquals(null, LabModePolicy.statusFor(CoreHttpException(401, "revoked"), revoked = true))
        assertEquals(LabStatus.NotGranted, LabModePolicy.statusFor(CoreHttpException(403, "not granted", CoreLabProtocol.REFUSAL_NOT_GRANTED), revoked = false))
        assertEquals(LabStatus.Locked, LabModePolicy.statusFor(CoreHttpException(403, "locked", CoreLabProtocol.REFUSAL_LOCKED), revoked = false))
        // INK1: a 403 without Core's reason is uncertain: never treated as a lost grant.
        assertEquals(LabStatus.Unreachable, LabModePolicy.statusFor(CoreHttpException(403, "forbidden"), revoked = false))
        assertTrue(LabModePolicy.knownGrantLoss(CoreHttpException(403, "x", CoreLabProtocol.REFUSAL_NOT_GRANTED)))
        assertFalse(LabModePolicy.knownGrantLoss(CoreHttpException(403, "x", CoreLabProtocol.REFUSAL_LOCKED)))
        assertFalse(LabModePolicy.knownGrantLoss(CoreHttpException(403, "x")))
        assertFalse(LabModePolicy.knownGrantLoss(CoreHttpException(503, "x", CoreLabProtocol.REFUSAL_NOT_GRANTED)))
        assertFalse(LabModePolicy.knownGrantLoss(java.io.IOException("offline")))
        assertEquals(LabStatus.Unreachable, LabModePolicy.statusFor(java.io.IOException("offline"), revoked = false))
        assertEquals(LabStatus.Unreachable, LabModePolicy.statusFor(CoreHttpException(503, "unavailable"), revoked = false))
    }

    // Offline drawing: only a network-only failure, on the connection that confirmed access within the window, keeps the notebook usable.
    @Test
    fun offlineDrawingOnlyFollowsARecentConfirmationOnTheSameConnection() {
        val now = 10L * 24 * 60 * 60 * 1000
        val window = LabModePolicy.OFFLINE_WINDOW_MS
        assertEquals(LabStatus.Offline, LabModePolicy.offline(LabStatus.Unreachable, confirmedAt = now - 1_000, now = now))
        assertEquals(LabStatus.Offline, LabModePolicy.offline(LabStatus.Unreachable, confirmedAt = now - window, now = now))
        assertEquals(LabStatus.Unreachable, LabModePolicy.offline(LabStatus.Unreachable, confirmedAt = now - window - 1, now = now))   // too old
        assertEquals(LabStatus.Unreachable, LabModePolicy.offline(LabStatus.Unreachable, confirmedAt = null, now = now))   // cold start
        assertEquals(LabStatus.Unreachable, LabModePolicy.offline(LabStatus.Unreachable, confirmedAt = now + 5, now = now))  // clock went back
        for (other in listOf(LabStatus.Locked, LabStatus.NotGranted, LabStatus.Checking, LabStatus.Granted))
            assertEquals(other, LabModePolicy.offline(other, confirmedAt = now - 1_000, now = now))   // never turns a refusal into Offline
        assertTrue(LabModePolicy.usable(LabStatus.Offline))
        assertTrue(LabModePolicy.usable(LabStatus.Granted))
        for (other in listOf(null, LabStatus.Checking, LabStatus.NotGranted, LabStatus.Locked, LabStatus.Unreachable))
            assertFalse(LabModePolicy.usable(other))
        assertEquals(LabStatus.Locked, LabModePolicy.published(LabStatus.Offline, lockedNow = true))   // a locked phone never draws offline
        assertEquals(LabStatus.Offline, LabModePolicy.published(LabStatus.Offline, lockedNow = false))
    }
}
