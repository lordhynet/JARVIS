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

    // TABLET1: a resting palm never blocks the next pen stroke.
    private val palm = 1L
    private val pen = 2L
    private fun p(id: Long, input: InkInput, pressed: Boolean, was: Boolean, x: Float, t: Long) =
        InkGestureSession.Pointer(id, input, pressed, was, x, 10f, 0.5f, t)

    @Test
    fun aRestingPalmDoesNotBlockConsecutivePenStrokes() {
        val s = InkGestureSession(3f, 0)
        assertEquals(null, s.onEvent(listOf(p(palm, InkInput.Finger, true, false, 0f, 0))))   // palm first: no pen yet, so it starts a finger stroke
        // The pen lands while the palm rests: the palm's stroke is dropped and the pen draws.
        assertEquals(null, s.onEvent(listOf(p(palm, InkInput.Finger, true, true, 1f, 10), p(pen, InkInput.Pen, true, false, 50f, 10))))
        assertEquals(null, s.onEvent(listOf(p(palm, InkInput.Finger, true, true, 1f, 20), p(pen, InkInput.Pen, true, true, 60f, 20))))
        val first = s.onEvent(listOf(p(palm, InkInput.Finger, true, true, 1f, 30), p(pen, InkInput.Pen, false, true, 70f, 30)))
        assertEquals(listOf(50f, 60f, 70f), first!!.points.map { it.x })                     // only the pen's points
        // Palm still down: the next pen stroke draws straight away.
        assertEquals(null, s.onEvent(listOf(p(palm, InkInput.Finger, true, true, 1f, 40), p(pen, InkInput.Pen, true, false, 80f, 40))))
        val second = s.onEvent(listOf(p(palm, InkInput.Finger, true, true, 1f, 50), p(pen, InkInput.Pen, false, true, 90f, 50)))
        assertEquals(listOf(80f, 90f), second!!.points.map { it.x })
        assertEquals(null, s.onEvent(listOf(p(palm, InkInput.Finger, false, true, 1f, 60))))  // palm lifts: no stroke from it
    }

    @Test
    fun aPalmLandingMidStrokeNeitherDrawsNorBlocksTheNextStroke() {
        val s = InkGestureSession(3f, 0)
        s.onEvent(listOf(p(pen, InkInput.Pen, true, false, 10f, 0)))
        s.onEvent(listOf(p(pen, InkInput.Pen, true, true, 20f, 10), p(palm, InkInput.Finger, true, false, 0f, 10)))   // palm lands
        val first = s.onEvent(listOf(p(pen, InkInput.Pen, false, true, 30f, 20), p(palm, InkInput.Finger, true, true, 0f, 20)))
        assertEquals(listOf(10f, 20f, 30f), first!!.points.map { it.x })
        assertTrue(s.live.isEmpty())
        // A new palm touch shortly after pen use is rejected (no stroke starts), and the pen still draws next.
        assertEquals(null, s.onEvent(listOf(p(palm, InkInput.Finger, true, true, 0f, 30), p(3L, InkInput.Finger, true, false, 5f, 30))))
        assertTrue(s.live.isEmpty())
        s.onEvent(listOf(p(palm, InkInput.Finger, true, true, 0f, 40), p(pen, InkInput.Pen, true, false, 40f, 40)))
        val second = s.onEvent(listOf(p(palm, InkInput.Finger, true, true, 0f, 50), p(pen, InkInput.Pen, false, true, 50f, 50)))
        assertEquals(listOf(40f, 50f), second!!.points.map { it.x })
    }

    @Test
    fun aFingerStillDrawsAloneAndAStrokeEndsIfItsPointerDisappears() {
        val s = InkGestureSession(3f, 0)
        s.onEvent(listOf(p(palm, InkInput.Finger, true, false, 1f, 0)))
        val stroke = s.onEvent(listOf(p(palm, InkInput.Finger, false, true, 2f, 10)))
        assertEquals(listOf(1f, 2f), stroke!!.points.map { it.x })
        s.onEvent(listOf(p(pen, InkInput.Pen, true, false, 3f, 20)))
        assertEquals(listOf(3f), s.onEvent(emptyList())!!.points.map { it.x })          // pointer gone (cancelled): stroke ends
        assertEquals(null, s.onEvent(listOf(p(9L, InkInput.Eraser, true, false, 4f, 30))))   // the eraser end never starts a stroke
        assertTrue(s.live.isEmpty())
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
