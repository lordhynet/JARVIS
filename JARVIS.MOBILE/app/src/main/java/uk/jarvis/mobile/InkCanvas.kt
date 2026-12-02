package uk.jarvis.mobile

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.DrawScope
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.toArgb
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp

/** Builds one stroke from pointer samples in dp. Pure, so the sampling rules are unit-tested without a device. */
class StrokeBuilder(private val widthDp: Float, private val argb: Int) {
    private val points = ArrayList<InkPoint>()
    private var startMillis = -1L
    val current: List<InkPoint> get() = points

    /** Adds a sample, skipping exact repeats; stops accepting samples at the per-stroke cap. */
    fun add(xDp: Float, yDp: Float, pressure: Float, uptimeMillis: Long) {
        if (points.size >= InkLimits.MAX_POINTS || !xDp.isFinite() || !yDp.isFinite()) return
        if (startMillis < 0) startMillis = uptimeMillis
        val last = points.lastOrNull()
        if (last != null && last.x == xDp && last.y == yDp) return
        points += InkPoint(xDp, yDp, pressure.coerceIn(0f, 1f), (uptimeMillis - startMillis).coerceIn(0, Int.MAX_VALUE.toLong()).toInt())
    }

    fun finish(): InkStroke? = if (points.isEmpty()) null else InkStroke(InkDocument.newStrokeId(), InkLayer.Owner, widthDp, argb, points.toList())
}

/** The owner's pen canvas (slice 4a): touch or S Pen, saved on this phone only. Undo and Clear are tombstone operations. */
@Composable
fun InkCanvas(strokes: List<InkStroke>, onStroke: (InkStroke) -> Unit, onUndo: () -> Unit, onClear: () -> Unit, notice: String?,
             readOnly: Boolean = false, onNewNotebook: () -> Unit = {}, sync: String? = null, conflict: Boolean = false,
             onResolve: (InkConflictChoice) -> Unit = {}) {
    val density = LocalDensity.current.density
    val live = remember { mutableStateListOf<InkPoint>() }
    val screen = androidx.compose.ui.platform.LocalConfiguration.current
    val canvasHeight = InkInputPolicy.canvasHeightDp(screen.screenWidthDp, screen.screenHeightDp).dp
    val session = remember { InkGestureSession(widthDp = 3f, argb = JarvisColors.Mint.toArgb()) }
    val ink = JarvisColors.Mint
    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            OutlinedButton(onClick = onUndo, Modifier.heightIn(min = 48.dp), enabled = !readOnly && strokes.isNotEmpty()) { Text("Undo", color = JarvisColors.Text) }
            OutlinedButton(onClick = onClear, Modifier.heightIn(min = 48.dp), enabled = !readOnly && strokes.isNotEmpty()) { Text("Clear", color = JarvisColors.Text) }
            if (readOnly) OutlinedButton(onClick = onNewNotebook, Modifier.heightIn(min = 48.dp)) { Text("Start a new notebook", color = JarvisColors.Text) }
        }
        Canvas(
            Modifier.fillMaxWidth().height(canvasHeight).clip(RoundedCornerShape(12.dp)).background(JarvisColors.MintDeep)
                .semantics { contentDescription = "Drawing canvas with ${strokes.size} strokes" }
                .pointerInput(density, readOnly) {
                    if (readOnly) return@pointerInput   // INK3: a damaged notebook accepts no new strokes
                    session.reset(); live.clear()
                    // TABLET1: one continuous loop, never waiting for every pointer to lift, so a resting palm doesn't block
                    // the next pen stroke. Every pointer on the canvas is consumed, so a drifting palm can't scroll the page.
                    awaitPointerEventScope {
                        while (true) {
                            val event = awaitPointerEvent()
                            val finished = session.onEvent(event.changes.map {
                                InkGestureSession.Pointer(it.id.value, inputOf(it.type), it.pressed, it.previousPressed,
                                    it.position.x / density, it.position.y / density, it.pressure, it.uptimeMillis)
                            })
                            event.changes.forEach { it.consume() }
                            live.clear(); live.addAll(session.live)
                            finished?.let(onStroke)
                        }
                    }
                }
        ) {
            for (stroke in strokes) drawInk(stroke.points, Color(stroke.argb), stroke.widthDp, density)
            if (live.isNotEmpty()) drawInk(live, ink, 3f, density)
        }
        if (notice != null) Text(notice, color = JarvisColors.Amber, fontSize = 13.sp)
        Text(sync ?: "Saved on this phone. It syncs with Core while Lab access is on.", color = if (conflict) JarvisColors.Amber else JarvisColors.Muted, fontSize = 13.sp)
        // SYNC3: the approved recoveries when Core has a newer version. Nothing is overwritten until the owner chooses.
        if (conflict) Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            OutlinedButton(onClick = { onResolve(InkConflictChoice.ReloadCore) }, Modifier.heightIn(min = 48.dp)) { Text("Reload Core's version", color = JarvisColors.Text) }
            OutlinedButton(onClick = { onResolve(InkConflictChoice.SaveMineAsCopy) }, Modifier.heightIn(min = 48.dp)) { Text("Save mine as a copy", color = JarvisColors.Text) }
            OutlinedButton(onClick = { onResolve(InkConflictChoice.Merge) }, Modifier.heightIn(min = 48.dp)) { Text("Merge", color = JarvisColors.Text) }
        }
    }
}

private fun DrawScope.drawInk(points: List<InkPoint>, color: Color, widthDp: Float, density: Float) {
    if (points.isEmpty()) return
    if (points.size == 1) { drawCircle(color, widthDp * density / 2, Offset(points[0].x * density, points[0].y * density)); return }
    val path = Path().apply {
        moveTo(points[0].x * density, points[0].y * density)
        for (i in 1 until points.size) lineTo(points[i].x * density, points[i].y * density)
    }
    drawPath(path, color, style = Stroke(width = widthDp * density, cap = StrokeCap.Round, join = StrokeJoin.Round))
}

/** What touched the canvas. */
enum class InkInput { Pen, Finger, Eraser, Other }

/**
 * Tablet readiness (v1.2 §16): works with a finger or whatever pen the device ships with, nothing extra to buy. A pen always draws;
 * once a pen has been used, finger touches are ignored for two minutes so a resting palm leaves no marks (palm rejection); an eraser
 * tip never draws. Larger screens get a canvas sized to the screen instead of a fixed phone height.
 */
object InkInputPolicy {
    const val PALM_WINDOW_MS = 120_000L
    const val PHONE_CANVAS_DP = 420

    fun accepts(input: InkInput, lastPenAt: Long, now: Long): Boolean = when (input) {
        InkInput.Pen, InkInput.Other -> true
        InkInput.Eraser -> false
        InkInput.Finger -> lastPenAt < 0 || now - lastPenAt > PALM_WINDOW_MS
    }

    /** Canvas height in dp: a fixed phone height, or about three quarters of the screen on a tablet (smallest side 600 dp or more). */
    fun canvasHeightDp(screenWidthDp: Int, screenHeightDp: Int): Int =
        if (minOf(screenWidthDp, screenHeightDp) >= 600) maxOf(PHONE_CANVAS_DP, (screenHeightDp * 0.72).toInt()) else PHONE_CANVAS_DP
}

private fun inputOf(type: androidx.compose.ui.input.pointer.PointerType): InkInput = when (type) {
    androidx.compose.ui.input.pointer.PointerType.Stylus -> InkInput.Pen
    androidx.compose.ui.input.pointer.PointerType.Eraser -> InkInput.Eraser
    androidx.compose.ui.input.pointer.PointerType.Touch -> InkInput.Finger
    else -> InkInput.Other
}

/**
 * TABLET1: the canvas's multi-pointer stroke tracking, pure so it's unit-tested without a device. It never waits for every pointer
 * to lift, so a palm resting on the glass doesn't block the next pen stroke. At most one stroke is drawn at a time; a pen that
 * lands while a finger (likely a palm) is drawing replaces that finger stroke, which is discarded.
 */
class InkGestureSession(private val widthDp: Float, private val argb: Int) {
    /** One pointer in an event: its id, kind, pressed now and before, and its position in dp. */
    data class Pointer(val id: Long, val input: InkInput, val pressed: Boolean, val wasPressed: Boolean,
                       val xDp: Float, val yDp: Float, val pressure: Float, val uptimeMillis: Long)

    var lastPenAt = -1L
        private set
    private var activeId: Long? = null
    private var activeInput: InkInput? = null
    private var builder: StrokeBuilder? = null
    val live: List<InkPoint> get() = builder?.current.orEmpty()

    /** Forgets any stroke in progress (the canvas restarted its input handling); the palm window is kept. */
    fun reset() { activeId = null; activeInput = null; builder = null }

    /** Feeds one pointer event and returns a finished stroke, if this event ended one. */
    fun onEvent(pointers: List<Pointer>): InkStroke? {
        var finished: InkStroke? = null
        // A new pen-down while a finger is drawing: that finger stroke was a palm, so it's dropped and the pen takes over.
        val newPen = pointers.firstOrNull { it.pressed && !it.wasPressed && it.input == InkInput.Pen }
        if (activeId != null && activeInput == InkInput.Finger && newPen != null) reset()
        activeId?.let { id ->
            val pointer = pointers.firstOrNull { it.id == id }
            if (pointer == null) finished = end()
            else {
                builder?.add(pointer.xDp, pointer.yDp, pointer.pressure, pointer.uptimeMillis)
                if (pointer.input == InkInput.Pen) lastPenAt = pointer.uptimeMillis
                if (!pointer.pressed) finished = end()
            }
        }
        if (activeId == null) {
            val start = pointers.firstOrNull { it.pressed && !it.wasPressed && InkInputPolicy.accepts(it.input, lastPenAt, it.uptimeMillis) }
            if (start != null) {
                activeId = start.id; activeInput = start.input
                if (start.input == InkInput.Pen) lastPenAt = start.uptimeMillis
                builder = StrokeBuilder(widthDp, argb).also { it.add(start.xDp, start.yDp, start.pressure, start.uptimeMillis) }
            }
        }
        return finished
    }

    private fun end(): InkStroke? { val stroke = builder?.finish(); reset(); return stroke }
}
