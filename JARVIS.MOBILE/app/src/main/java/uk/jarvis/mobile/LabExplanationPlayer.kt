package uk.jarvis.mobile

import android.app.KeyguardManager
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.nativeCanvas
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import kotlinx.coroutines.*

@Composable
internal fun LabExplanations(lessons: List<LabExplanation>, audioBusy: Boolean, video: LabVideoExportView = LabVideoExportView(),
                             startExport: (LabExplanation, Boolean, Boolean) -> Unit = { _, _, _ -> }, cancelExport: () -> Unit = {}) {
    var selected by remember(lessons) { mutableStateOf(lessons.first().id) }
    val lesson = lessons.first { it.id == selected }
    Text("Break it down and show me", color = JarvisColors.Text)
    Text("Original worked examples. Choose a topic, see the everyday analogy, then follow the technical flow.", color = JarvisColors.Muted)
    lessons.forEach { item ->
        OutlinedButton(onClick = { selected = item.id }, Modifier.fillMaxWidth().heightIn(min = 48.dp)) {
            Text(if (selected == item.id) "✓ ${item.title}" else item.title)
        }
    }
    key(lesson.id, lesson.version) { LabExplanationPlayer(lesson, audioBusy, video, startExport, cancelExport) }
}

@Composable
// LEP-H1: the export itself lives in the view model; this player only shows its state and asks to start or cancel it.
private fun LabExplanationPlayer(lesson: LabExplanation, audioBusy: Boolean, video: LabVideoExportView,
                                 startExport: (LabExplanation, Boolean, Boolean) -> Unit, cancelExport: () -> Unit) {
    val context = LocalContext.current
    val lifecycle = LocalLifecycleOwner.current.lifecycle
    var index by remember { mutableIntStateOf(0) }
    var progress by remember { mutableFloatStateOf(0f) }
    var playing by remember { mutableStateOf(false) }
    var narrate by remember { mutableStateOf(false) }
    var speaking by remember { mutableStateOf(false) }
    var reducedMotion by remember { mutableStateOf(false) }
    var speed by remember { mutableFloatStateOf(1f) }
    var showTranscript by remember { mutableStateOf(false) }
    var message by remember { mutableStateOf("") }
    val exporting = video.exporting
    var narrationJob by remember { mutableStateOf<Job?>(null) }
    val pendingExport = video.pending
    var exportNarrated by remember { mutableStateOf(true) }
    fun unlocked() = !context.getSystemService(KeyguardManager::class.java).isDeviceLocked
    val scene = lesson.scenes[index]

    DisposableEffect(lifecycle) {
        val observer = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_STOP) { playing = false; narrationJob?.cancel() }
        }
        lifecycle.addObserver(observer)
        onDispose { lifecycle.removeObserver(observer); narrationJob?.cancel() }
    }
    LaunchedEffect(playing, index, speed) {
        if (!playing) return@LaunchedEffect
        while (progress < 1f && unlocked()) {
            delay(100); progress = (progress + 0.1f * speed / scene.seconds).coerceAtMost(1f)
        }
        if (!unlocked()) { playing = false; return@LaunchedEffect }
        while (speaking) delay(100)
        if (scene.predict != null || index == lesson.scenes.lastIndex) playing = false
        else { index++; progress = 0f }
    }
    LaunchedEffect(playing, index, narrate, audioBusy) {
        if (playing && narrate && !audioBusy && unlocked()) {
            narrationJob = currentCoroutineContext()[Job]
            speaking = true
            try {
                if (!playFallbackPrompt(context, scene.narration, timeoutMillis = 30_000)) {
                    narrate = false; message = "Local narration is unavailable or interrupted. Captions remain usable; no paid fallback was used."
                }
            } finally { speaking = false }
        }
    }

    Canvas(Modifier.fillMaxWidth().aspectRatio(640f / 360f).semantics {
        contentDescription = "${scene.heading}. ${scene.nodes[scene.from]} to ${scene.nodes[scene.to]}. ${scene.caption}"
    }) { LabExplanationDrawing.draw(drawContext.canvas.nativeCanvas, size.width.toInt(), size.height.toInt(), lesson, index, progress, reducedMotion) }
    Text("Step ${index + 1} of ${lesson.scenes.size}: ${scene.heading}", color = JarvisColors.Mint)
    Text(scene.caption, color = JarvisColors.Text)
    if (progress >= 1f && scene.predict != null) Text("Your prediction: ${scene.predict}", color = JarvisColors.Amber)
    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        OutlinedButton(onClick = { playing = false; index--; progress = 0f }, enabled = index > 0 && !exporting) { Text("Back") }
        Button(onClick = {
            if (progress >= 1f) progress = 0f
            playing = !playing
        }, enabled = !exporting && unlocked()) { Text(if (playing) "Pause" else "Play") }
        OutlinedButton(onClick = { playing = false; index++; progress = 0f }, enabled = index < lesson.scenes.lastIndex && !exporting) { Text("Next") }
    }
    OutlinedButton(onClick = { playing = false; index = 0; progress = 0f }, enabled = !exporting) { Text("Restart explanation") }
    Text("Playback speed: ${speed}×", color = JarvisColors.Muted)
    Slider(value = speed, onValueChange = { speed = it }, valueRange = 0.5f..1.5f, steps = 3, enabled = !exporting)
    Row { Checkbox(checked = reducedMotion, onCheckedChange = { reducedMotion = it }); Text("Reduce motion", color = JarvisColors.Text) }
    Row { Checkbox(checked = narrate, onCheckedChange = { narrate = it }, enabled = !audioBusy); Text("Read aloud using an offline voice", color = JarvisColors.Text) }
    if (audioBusy) Text("Read aloud waits while voice, wake listening or recording is active.", color = JarvisColors.Muted)
    Text("Where the analogy stops: ${lesson.analogyLimit}", color = JarvisColors.Muted)
    OutlinedButton(onClick = { showTranscript = !showTranscript }) { Text(if (showTranscript) "Hide transcript" else "Show transcript") }
    if (showTranscript) lesson.scenes.forEach { Text("${it.heading}\n${it.narration}", color = JarvisColors.Text) }
    Row { Checkbox(checked = exportNarrated, onCheckedChange = { exportNarrated = it }, enabled = !exporting && !pendingExport); Text("Include offline narration in video", color = JarvisColors.Text) }
    Text("Save an MP4 with captions${if (exportNarrated) " and local narration" else ""}. The exported copy remains in the location you choose until you delete it. No microphone recording is needed.", color = JarvisColors.Muted)
    Button(onClick = {
        playing = false; startExport(lesson, exportNarrated, reducedMotion)
    }, enabled = !exporting && !pendingExport && unlocked()) { Text("Save video for offline playback") }
    if (exporting) {
        Text(video.progress, color = JarvisColors.Muted)
        OutlinedButton(onClick = cancelExport) { Text("Cancel export") }
    }
    if (message.isNotEmpty()) Text(message, color = JarvisColors.Amber)
    if (video.message.isNotEmpty()) Text(video.message, color = JarvisColors.Amber)
    // ADR 0060: after the last scene, the hand-chosen practice links and how to start one. Plain text: nothing here calls Core.
    val practiseNext = LabPracticeNext.items(lesson, finished = index == lesson.scenes.lastIndex && progress >= 1f)
    if (practiseNext.isNotEmpty()) {
        Text("Practise next", color = JarvisColors.Mint)
        practiseNext.forEach { Text(it, color = JarvisColors.Text) }
        Text(LabPracticeNext.HOW, color = JarvisColors.Muted)
    }
    Text("Worked example · assisted · illustration, not a measured simulation or mastery assessment · version ${lesson.version}", color = JarvisColors.Muted)
}
