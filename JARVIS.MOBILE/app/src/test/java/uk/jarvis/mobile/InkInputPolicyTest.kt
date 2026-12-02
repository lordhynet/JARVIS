package uk.jarvis.mobile

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** Tablet readiness: finger or the device's own pen, palm rejection while a pen is in use, and a screen-sized canvas on tablets. */
class InkInputPolicyTest {
    @Test
    fun aPenAlwaysDrawsAndAFingerDrawsUntilAPenIsInUse() {
        val now = 1_000_000L
        assertTrue(InkInputPolicy.accepts(InkInput.Finger, lastPenAt = -1, now = now))                    // no pen yet: finger drawing
        assertTrue(InkInputPolicy.accepts(InkInput.Pen, lastPenAt = -1, now = now))
        assertFalse(InkInputPolicy.accepts(InkInput.Finger, lastPenAt = now - 1_000, now = now))          // palm while writing: ignored
        assertFalse(InkInputPolicy.accepts(InkInput.Finger, lastPenAt = now - InkInputPolicy.PALM_WINDOW_MS, now = now))
        assertTrue(InkInputPolicy.accepts(InkInput.Finger, lastPenAt = now - InkInputPolicy.PALM_WINDOW_MS - 1, now = now))   // pen put down
        assertTrue(InkInputPolicy.accepts(InkInput.Pen, lastPenAt = now - 1_000, now = now))
        assertFalse(InkInputPolicy.accepts(InkInput.Eraser, lastPenAt = -1, now = now))                   // an eraser tip never draws
        assertTrue(InkInputPolicy.accepts(InkInput.Other, lastPenAt = now - 1_000, now = now))            // a mouse or trackpad still works
    }

    @Test
    fun tabletsGetAScreenSizedCanvasAndPhonesKeepTheirHeight() {
        assertEquals(InkInputPolicy.PHONE_CANVAS_DP, InkInputPolicy.canvasHeightDp(screenWidthDp = 412, screenHeightDp = 915))   // S24 Ultra portrait
        assertEquals(InkInputPolicy.PHONE_CANVAS_DP, InkInputPolicy.canvasHeightDp(screenWidthDp = 915, screenHeightDp = 412))   // phone landscape
        assertEquals((1_280 * 0.72).toInt(), InkInputPolicy.canvasHeightDp(screenWidthDp = 800, screenHeightDp = 1_280))        // tablet portrait
        assertEquals(InkInputPolicy.PHONE_CANVAS_DP, InkInputPolicy.canvasHeightDp(screenWidthDp = 1_280, screenHeightDp = 560))   // never smaller than a phone
        assertEquals((800 * 0.72).toInt(), InkInputPolicy.canvasHeightDp(screenWidthDp = 1_280, screenHeightDp = 800))          // tablet landscape
    }
}
