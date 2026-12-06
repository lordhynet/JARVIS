package uk.jarvis.mobile

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import uk.jarvis.mobile.contracts.CoreCompanionRoutes
import uk.jarvis.mobile.contracts.CoreLabProtocol

/**
 * ADR 0058 on the phone: the explanation catalogue is added to the Lab's routes, never in place of them. It is read only, every
 * existing Lab route stays reachable, and the audio-only companion routes still never reach it.
 */
class LabExplanationRoutesTest {
    private val id = "0f4a3c52-6f0e-4c55-9b8e-1a7d2c0b5501"

    @Test
    fun explanationsAreReadOnlyAndAdded() {
        assertEquals("/api/lab/v1/explanations", CoreLabProtocol.EXPLANATIONS)
        assertTrue(LabRoutes.allowed(CoreLabProtocol.EXPLANATIONS, "GET"))
        for (method in listOf("POST", "PUT", "DELETE")) assertFalse(method, LabRoutes.allowed(CoreLabProtocol.EXPLANATIONS, method))
    }

    @Test
    fun everyExistingLabRouteIsStillReachable() {
        assertTrue(LabRoutes.allowed(CoreLabProtocol.ACCESS, "GET"))
        assertTrue(LabRoutes.allowed(CoreLabProtocol.NOTEBOOKS, "POST"))
        assertTrue(LabRoutes.allowed(LabRoutes.notebook(id), "GET"))
        assertTrue(LabRoutes.allowed(LabRoutes.canvas(id), "PUT"))
        assertTrue(LabRoutes.allowed(LabRoutes.notes(id), "GET"))
        assertTrue(LabRoutes.allowed(LabRoutes.ask(id), "POST"))
        assertTrue(LabRoutes.allowed(LabRoutes.decision(id, id), "POST"))
        assertTrue(LabRoutes.allowed(CoreLabProtocol.PHONE_SOURCES, "GET"))
        assertTrue(LabRoutes.allowed(LabRoutes.sourceVersions("sre-book"), "GET"))
        assertTrue(LabRoutes.allowed(LabRoutes.sourceChallenge("sre-book"), "POST"))
        assertTrue(LabRoutes.allowed(LabRoutes.sourceActions("sre-book"), "POST"))
        assertTrue(LabRoutes.allowed(LabRoutes.sourceNotes("sre-book"), "GET"))
        assertTrue(LabRoutes.allowed(LabRoutes.sourceNotes("sre-book"), "POST"))
    }

    @Test
    fun audioOnlyRoutesNeverIncludeExplanations() {
        assertFalse(CoreCompanionRoutes.getPaths.contains(CoreLabProtocol.EXPLANATIONS))
    }

    @Test
    fun theViewNamesWhyExamplesAreNotFresh() {
        assertEquals("", LabExplanationsView().notice)
        assertTrue(LabExplanationsView.OFFLINE.contains("saved public"))
        assertTrue(LabExplanationsView.NOT_REFRESHED.contains("previously saved public"))
    }
}
