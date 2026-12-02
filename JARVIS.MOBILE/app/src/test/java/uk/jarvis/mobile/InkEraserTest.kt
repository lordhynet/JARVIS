package uk.jarvis.mobile

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/** The pen's eraser end: hit test, session tracking and tombstones (the same delta operations Undo and Clear use). */
class InkEraserTest {
    private fun stroke(id: String, vararg xy: Float) =
        InkStroke(id, InkLayer.Owner, 3f, 0, xy.toList().chunked(2).map { (x, y) -> InkPoint(x, y, 0.5f, 0) })

    @Test
    fun theEraserHitsStrokesItPassesNearAndNothingElse() {
        val line = stroke("line", 0f, 0f, 100f, 0f)
        val dot = stroke("dot", 200f, 200f)
        val far = stroke("far", 0f, 500f, 100f, 500f)
        val all = listOf(line, dot, far)
        assertEquals(setOf("line"), InkEraser.hits(all, listOf(50f to 10f)))                  // over the middle of a segment
        assertEquals(setOf("line"), InkEraser.hits(all, listOf(-12f to 0f)))                  // just past an end: within the radius
        assertEquals(emptySet<String>(), InkEraser.hits(all, listOf(50f to 20f)))           // 20 dp away: beyond 12 + 1.5
        assertEquals(setOf("dot"), InkEraser.hits(all, listOf(205f to 205f)))                 // a single-point stroke
        assertEquals(setOf("line", "far"), InkEraser.hits(all, listOf(50f to 0f, 50f to 500f)))
        assertEquals(emptySet<String>(), InkEraser.hits(all, emptyList()))
    }

    @Test
    fun theEraserEndIsTrackedLikeAPenButNeverDraws() {
        val s = InkGestureSession(3f, 0)
        fun e(pressed: Boolean, was: Boolean, x: Float, t: Long) = InkGestureSession.Pointer(7L, InkInput.Eraser, pressed, was, x, 0f, 0.5f, t)
        assertEquals(null, s.onEvent(listOf(e(true, false, 10f, 100))))
        assertEquals(listOf(10f to 0f), s.erasing)
        assertEquals(null, s.onEvent(listOf(e(true, true, 20f, 110))))
        assertEquals(listOf(20f to 0f), s.erasing)
        assertTrue(s.live.isEmpty())                                                           // never draws
        assertEquals(110L, s.lastPenAt)                                                        // counts as pen use: palms stay rejected
        assertEquals(null, s.onEvent(listOf(e(false, true, 30f, 120))))
        assertTrue(s.erasing.isEmpty())
        // After lifting, a pen draws normally.
        s.onEvent(listOf(InkGestureSession.Pointer(8L, InkInput.Pen, true, false, 1f, 0f, 0.5f, 130)))
        val stroke = s.onEvent(listOf(InkGestureSession.Pointer(8L, InkInput.Pen, false, true, 2f, 0f, 0.5f, 140)))
        assertEquals(listOf(1f, 2f), stroke!!.points.map { it.x })
        // A palm touching while erasing neither draws nor stops the eraser.
        s.onEvent(listOf(e(true, false, 40f, 150)))
        s.onEvent(listOf(e(true, true, 41f, 160), InkGestureSession.Pointer(1L, InkInput.Finger, true, false, 0f, 0f, 0.5f, 160)))
        assertEquals(listOf(41f to 0f), s.erasing)
        assertTrue(s.live.isEmpty())
    }

    @Test
    fun erasingTombstonesOnlyVisibleOwnerStrokesItWasGiven() {
        val document = InkDocument()
        document.apply(InkOp.Add(stroke("a", 0f, 0f)))
        document.apply(InkOp.Add(stroke("b", 1f, 1f)))
        document.apply(InkOp.Add(stroke("c", 2f, 2f)))
        document.apply(InkOp.Tombstone("c", InkLayer.Owner))
        val ops = document.erase(setOf("a", "c", "missing"))
        assertEquals(listOf<InkOp>(InkOp.Tombstone("a", InkLayer.Owner)), ops)              // c is already gone; unknown ids ignored
        ops.forEach(document::apply)
        assertEquals(listOf("b"), document.visible.map { it.id })
        assertTrue(document.erase(emptySet()).isEmpty())
    }

    // ERASER1: a palm that started a finger stroke before any pen use is dropped when the eraser end lands; nothing stray is saved.
    @Test
    fun theEraserEndTakesOverFromARestingPalm() {
        val s = InkGestureSession(3f, 0)
        fun palm(pressed: Boolean, was: Boolean, t: Long) = InkGestureSession.Pointer(1L, InkInput.Finger, pressed, was, 5f, 5f, 0.5f, t)
        fun eraser(pressed: Boolean, was: Boolean, x: Float, t: Long) = InkGestureSession.Pointer(7L, InkInput.Eraser, pressed, was, x, 0f, 0.5f, t)
        assertEquals(null, s.onEvent(listOf(palm(true, false, 100))))
        assertEquals(1, s.live.size)                                                           // no pen yet: the palm started a stroke
        assertEquals(null, s.onEvent(listOf(palm(true, true, 110), eraser(true, false, 20f, 110))))
        assertTrue(s.live.isEmpty())                                                           // the palm's stroke is dropped
        assertEquals(listOf(20f to 0f), s.erasing)
        assertEquals(110L, s.lastPenAt)
        assertEquals(null, s.onEvent(listOf(palm(true, true, 120), eraser(true, true, 30f, 120))))
        assertEquals(listOf(30f to 0f), s.erasing)
        assertEquals(null, s.onEvent(listOf(palm(false, true, 130), eraser(false, true, 30f, 130))))   // both lift: nothing saved
        assertTrue(s.live.isEmpty())
        assertTrue(s.erasing.isEmpty())
    }
}
