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
import androidx.compose.runtime.getValue
import androidx.compose.runtime.setValue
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
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown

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
    var lastPenAt by remember { androidx.compose.runtime.mutableLongStateOf(-1L) }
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
                    awaitEachGesture {
                        var down = awaitFirstDown()
                        if (!InkInputPolicy.accepts(inputOf(down.type), lastPenAt, down.uptimeMillis)) {
                            // Palm rejection: ignore this touch, but if a pen starts while it rests, draw with the pen.
                            var pen: androidx.compose.ui.input.pointer.PointerInputChange? = null
                            while (pen == null) {
                                val event = awaitPointerEvent()
                                pen = event.changes.firstOrNull { it.pressed && !it.previousPressed && inputOf(it.type) == InkInput.Pen }
                                event.changes.forEach { it.consume() }
                                if (pen == null && event.changes.none { it.pressed }) return@awaitEachGesture
                            }
                            down = pen
                        }
                        if (inputOf(down.type) == InkInput.Pen) lastPenAt = down.uptimeMillis
                        val builder = StrokeBuilder(widthDp = 3f, argb = ink.toArgb())
                        live.clear()
                        builder.add(down.position.x / density, down.position.y / density, down.pressure, down.uptimeMillis)
                        live.addAll(builder.current)
                        while (true) {
                            val event = awaitPointerEvent()
                            val change = event.changes.firstOrNull { it.id == down.id } ?: break
                            builder.add(change.position.x / density, change.position.y / density, change.pressure, change.uptimeMillis)
                            change.consume()
                            if (inputOf(change.type) == InkInput.Pen) lastPenAt = change.uptimeMillis
                            live.clear(); live.addAll(builder.current)
                            if (!change.pressed) break
                        }
                        builder.finish()?.let(onStroke)
                        live.clear()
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
