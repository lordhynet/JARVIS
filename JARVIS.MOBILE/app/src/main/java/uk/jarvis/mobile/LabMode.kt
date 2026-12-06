package uk.jarvis.mobile

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.ui.Modifier
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.role
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp

/** Audio-only / Lab switch (ADR 0041). 48dp targets; selection is announced to accessibility services. */
@Composable
fun ModeSwitch(mode: AppMode, onChange: (AppMode) -> Unit) {
    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        for (option in AppMode.entries) {
            val selected = option == mode
            val label = if (option == AppMode.AudioOnly) "Audio-only" else "Lab"
            val modifier = Modifier.weight(1f).heightIn(min = 48.dp).semantics { this.selected = selected; role = Role.Tab }
            if (selected) Button(onClick = { onChange(option) }, modifier, colors = ButtonDefaults.buttonColors(
                containerColor = JarvisColors.Mint, contentColor = JarvisColors.Ink)) { Text(label) }
            else OutlinedButton(onClick = { onChange(option) }, modifier) { Text(label, color = JarvisColors.Text) }
        }
    }
}

/** Lab mode's screen: Core decides whether this device may use the Lab; once granted, the owner's local pen canvas. */
@Composable
fun LabPanel(status: LabStatus?, voiceActive: Boolean, retry: () -> Unit, ink: InkView = InkView(), openInk: () -> Unit = {}, newNotebook: () -> Unit = {},
             onStroke: (InkStroke) -> Unit = {}, onUndo: () -> Unit = {}, onClear: () -> Unit = {}, resolve: (InkConflictChoice) -> Unit = {}, onErase: (Set<String>) -> Unit = {},
             sources: LabSourcesView = LabSourcesView(), loadSources: () -> Unit = {}, askSource: (LabSourceDto, LabSourceAction) -> Unit = { _, _ -> },
             cancelSource: () -> Unit = {}, confirmSource: (String) -> Unit = {}, showSourceVersions: (LabSourceDto) -> Unit = {},
             showSourceNotes: (LabSourceDto) -> Unit = {}, addVideoNote: (LabSourceDto, String, String, String) -> Unit = { _, _, _, _ -> },
             notes: LabNotesView = LabNotesView(), loadNotes: () -> Unit = {}, startSelecting: () -> Unit = {}, cancelSelecting: () -> Unit = {},
             selectBox: (InkBox) -> Unit = {}, askNotes: (String) -> Unit = {}, decideNote: (LabNoteDto, LabNoteDecision) -> Unit = { _, _ -> },
             explanations: LabExplanationsView = LabExplanationsView(), loadExplanations: () -> Unit = {}, audioBusy: Boolean = voiceActive,
             video: LabVideoExportView = LabVideoExportView(), startExport: (LabExplanation, Boolean, Boolean) -> Unit = { _, _, _ -> }, cancelExport: () -> Unit = {}) {
    Column(verticalArrangement = Arrangement.spacedBy(12.dp)) {
        Text("Engineering Lab", color = JarvisColors.Text, fontSize = 22.sp)
        if (LabModePolicy.usable(status)) {
            LaunchedEffect(Unit) { openInk() }
            if (status == LabStatus.Offline)
                Text("Offline: Core can't be reached. Your strokes are saved on this phone and will sync when Core is back.",
                    color = JarvisColors.Amber, fontSize = 13.sp)
            InkCanvas(ink.strokes, onStroke, onUndo, onClear, ink.notice, ink.readOnly, newNotebook,
                if (status == LabStatus.Offline) "Not synced: offline." else ink.sync, ink.conflict, resolve, onErase, notes.notes, notes.revision)
            // AI notes need Core: they aren't offered offline.
            if (status == LabStatus.Granted && !ink.readOnly)
                LabNotesSection(notes, ink.strokes, loadNotes, startSelecting, cancelSelecting, selectBox, askNotes, decideNote)
            // The source registry needs Core: it isn't offered offline.
            if (status == LabStatus.Granted) LabSourcesSection(sources, loadSources, askSource, cancelSource, confirmSource, showSourceVersions, showSourceNotes, addVideoNote)
            // ADR 0058: worked examples, below everything else. Granted: Core's catalogue; offline: the saved public examples only.
            LaunchedEffect(status) { loadExplanations() }
            if (explanations.notice.isNotBlank()) Text(explanations.notice, color = JarvisColors.Amber, fontSize = 13.sp)
            if (explanations.lessons.isNotEmpty()) LabExplanations(explanations.lessons, audioBusy, video, startExport, cancelExport)
            // LEP-L1: if the section was cleared while the Lab stayed open (a notebook reopened from disk), it can be reloaded.
            else OutlinedButton(onClick = loadExplanations, Modifier.heightIn(min = 48.dp)) { Text("Show worked examples", color = JarvisColors.Text) }
        } else {
            val (message, color) = when (status) {
                null, LabStatus.Checking -> "Checking Lab access with Core…" to JarvisColors.Muted
                LabStatus.Granted, LabStatus.Offline -> "" to JarvisColors.Mint
                LabStatus.NotGranted -> "Lab access isn't on for this phone yet. Turn it on for this device in JARVIS device permissions." to JarvisColors.Amber
                LabStatus.Locked -> "Unlock this phone to use the Lab." to JarvisColors.Amber
                LabStatus.Unreachable -> "Core can't be reached right now. Check again when you're back online." to JarvisColors.Amber
            }
            Text(message, color = color, fontSize = 15.sp)
            // INK1: a cleanup that hasn't finished is reported even while the canvas is hidden.
            ink.notice?.let { Text(it, color = JarvisColors.Amber, fontSize = 13.sp) }
        }
        if (voiceActive) Text("Voice keeps running. Switch back to Audio-only to control it.", color = JarvisColors.Muted, fontSize = 13.sp)
        if (status != null && status != LabStatus.Checking && status != LabStatus.Granted)
            OutlinedButton(onClick = retry, Modifier.heightIn(min = 48.dp)) { Text("Check again", color = JarvisColors.Text) }
    }
}
