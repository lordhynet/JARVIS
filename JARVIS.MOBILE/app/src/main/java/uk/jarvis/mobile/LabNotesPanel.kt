package uk.jarvis.mobile

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.gestures.detectDragGestures
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp

/** What the AI notes section shows. [selected] are the stroke IDs inside [box]; [revision] is the notebook revision they belong to. */
data class LabNotesView(val shown: Boolean = false, val loading: Boolean = false, val busy: Boolean = false, val notes: List<LabNoteDto> = emptyList(),
    val notice: String? = null, val selecting: Boolean = false, val box: InkBox? = null, val selected: List<String> = emptyList(), val revision: Long = 0)

/**
 * ADR 0050 §7: AI notes under the canvas. "Ask about part of the drawing" opens a selection view of the same strokes: drag a box,
 * type a question, Ask. Notes are listed with their label and the decisions Core allows; the canvas draws their boxes over the ink.
 * Nothing is sent while drawing or selecting: only Ask and a decision reach Core.
 */
@Composable
fun LabNotesSection(view: LabNotesView, strokes: List<InkStroke>, load: () -> Unit, startSelecting: () -> Unit, cancelSelecting: () -> Unit,
                    select: (InkBox) -> Unit, ask: (String) -> Unit, decide: (LabNoteDto, LabNoteDecision) -> Unit) {
    var question by remember { mutableStateOf("") }
    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
        Text("AI notes", color = JarvisColors.Text, fontSize = 18.sp)
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            OutlinedButton(onClick = load, Modifier.heightIn(min = 48.dp), enabled = !view.loading && !view.busy) {
                Text(if (view.shown) "Refresh notes" else "Show notes", color = JarvisColors.Text)
            }
            if (!view.selecting) OutlinedButton(onClick = startSelecting, Modifier.heightIn(min = 48.dp), enabled = !view.busy && strokes.isNotEmpty()) {
                Text("Ask about part of the drawing", color = JarvisColors.Text)
            }
        }
        if (view.selecting) {
            Text("Drag a box around the strokes you're asking about.", color = JarvisColors.Muted, fontSize = 13.sp)
            SelectionCanvas(strokes, view.box, view.selected.toSet(), select)
            Text("${view.selected.size} strokes selected", color = JarvisColors.Muted, fontSize = 13.sp)
            OutlinedTextField(value = question, onValueChange = { if (it.length <= LabNotesPolicy.MAX_QUESTION) question = it },
                label = { Text("Your question") }, modifier = Modifier.fillMaxWidth(), enabled = !view.busy)
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                OutlinedButton(onClick = { ask(question) }, Modifier.heightIn(min = 48.dp),
                    enabled = !view.busy && question.trim().length in 1..LabNotesPolicy.MAX_QUESTION && view.selected.isNotEmpty()) {
                    Text(if (view.busy) "Asking…" else "Ask", color = JarvisColors.Text)
                }
                OutlinedButton(onClick = { question = ""; cancelSelecting() }, Modifier.heightIn(min = 48.dp), enabled = !view.busy) {
                    Text("Cancel", color = JarvisColors.Text)
                }
            }
        }
        view.notice?.let { Text(it, color = JarvisColors.Amber, fontSize = 13.sp) }
        if (view.shown && !view.loading && view.notes.isEmpty()) Text("No AI notes on this notebook.", color = JarvisColors.Muted, fontSize = 13.sp)
        for (note in view.notes) {
            Column(Modifier.fillMaxWidth().clip(RoundedCornerShape(8.dp)).background(JarvisColors.MintDeep).semantics { contentDescription = "AI note" }) {
                Text(LabNotesPolicy.caption(note), color = if (note.status == "Stale") JarvisColors.Muted else JarvisColors.Amber, fontSize = 12.sp)
                Text(note.text, color = if (note.status == "Stale") JarvisColors.Muted else JarvisColors.Text, fontSize = 14.sp)
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    for (decision in LabNotesPolicy.decisionsFor(note, view.revision))
                        OutlinedButton(onClick = { decide(note, decision) }, Modifier.heightIn(min = 48.dp), enabled = !view.busy) {
                            Text(decision.label, color = JarvisColors.Text)
                        }
                }
            }
        }
    }
}

/** The same strokes, read-only, where a drag draws the selection box. Selected strokes are highlighted. */
@Composable
private fun SelectionCanvas(strokes: List<InkStroke>, box: InkBox?, selected: Set<String>, select: (InkBox) -> Unit) {
    val density = LocalDensity.current.density
    var start by remember { mutableStateOf<Offset?>(null) }
    var end by remember { mutableStateOf<Offset?>(null) }
    val screen = androidx.compose.ui.platform.LocalConfiguration.current
    val height = InkInputPolicy.canvasHeightDp(screen.screenWidthDp, screen.screenHeightDp).dp
    Canvas(
        Modifier.fillMaxWidth().height(height).clip(RoundedCornerShape(12.dp)).background(JarvisColors.MintDeep)
            .semantics { contentDescription = "Selection canvas" }
            .pointerInput(density) {
                detectDragGestures(
                    onDragStart = { start = it / density; end = it / density },
                    onDrag = { change, _ -> change.consume(); end = change.position / density },
                    onDragEnd = { val s = start; val e = end; if (s != null && e != null) select(InkBox.spanning(s.x, s.y, e.x, e.y)) },
                )
            }
    ) {
        for (stroke in strokes) {
            val color = if (stroke.id in selected) JarvisColors.Amber else JarvisColors.Mint.copy(alpha = 0.5f)
            for (i in 1 until stroke.points.size) {
                val a = stroke.points[i - 1]; val b = stroke.points[i]
                drawLine(color, Offset(a.x * density, a.y * density), Offset(b.x * density, b.y * density), stroke.widthDp * density)
            }
        }
        (box ?: start?.let { s -> end?.let { e -> InkBox.spanning(s.x, s.y, e.x, e.y) } })?.let { b ->
            drawRect(Color.White, Offset(b.left * density, b.top * density), Size(b.width * density, b.height * density), style = Stroke(2f))
        }
    }
}
