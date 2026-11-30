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
}
