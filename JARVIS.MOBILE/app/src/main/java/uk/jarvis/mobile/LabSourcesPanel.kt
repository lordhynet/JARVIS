package uk.jarvis.mobile

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.DialogProperties
import androidx.compose.ui.window.SecureFlagPolicy

/**
 * The source registry in Lab mode (ADR 0045 and 0046). Core decides everything: this panel shows what Core returned and sends
 * the owner's chosen action with the PIN. Shown only while Lab access is confirmed and the phone is online.
 */
@OptIn(ExperimentalLayoutApi::class)
@Composable
fun LabSourcesSection(view: LabSourcesView, load: () -> Unit, ask: (LabSourceDto, LabSourceAction) -> Unit, cancel: () -> Unit, confirm: (String) -> Unit,
                      showVersions: (LabSourceDto) -> Unit = {}, showNotes: (LabSourceDto) -> Unit = {},
                      addVideoNote: (LabSourceDto, String, String, String) -> Unit = { _, _, _, _ -> }) {
    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
        Text("Lab sources", color = JarvisColors.Text, fontSize = 18.sp)
        OutlinedButton(onClick = load, Modifier.heightIn(min = 48.dp), enabled = !view.loading && !view.busy) {
            Text(if (view.shown) "Refresh sources" else "Show sources", color = JarvisColors.Text)
        }
        if (view.loading) LinearProgressIndicator(Modifier.fillMaxWidth(), color = JarvisColors.Mint, trackColor = JarvisColors.Line)
        view.notice?.let { Text(it, color = JarvisColors.Amber, fontSize = 13.sp) }
        if (view.shown && !view.loading && view.sources.isEmpty() && view.notice == null)
            Text("No sources yet. Open the Lab sources tab in the JARVIS browser app once to set them up.", color = JarvisColors.Muted, fontSize = 13.sp)
        for (source in view.sources) {
            Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                Text("${source.name} · ${source.state}", color = JarvisColors.Text, fontSize = 15.sp)
                Text(source.root, color = JarvisColors.Muted, fontSize = 12.sp)
                Text(LabSourcesPolicy.summary(source), color = JarvisColors.Muted, fontSize = 13.sp)
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    for (action in LabSourcesPolicy.actionsFor(source))
                        OutlinedButton(onClick = { ask(source, action) }, Modifier.heightIn(min = 48.dp), enabled = !view.busy) {
                            Text(action.label, color = JarvisColors.Text)
                        }
                    OutlinedButton(onClick = { showVersions(source) }, Modifier.heightIn(min = 48.dp), enabled = !view.busy && !view.loading) {
                        Text("Stored pages", color = JarvisColors.Text)
                    }
                    OutlinedButton(onClick = { showNotes(source) }, Modifier.heightIn(min = 48.dp), enabled = !view.busy && !view.loading) {
                        Text("Notes", color = JarvisColors.Text)
                    }
                }
                view.notes[source.key]?.let { page -> LabSourceNotesList(source, page, view.busy || view.loading, view.notesSaved, addVideoNote) }
                view.versions[source.key]?.let { stored ->
                    Text(LabSourcesPolicy.versionsHeading(stored), color = JarvisColors.Text, fontSize = 13.sp)
                    for (page in stored.newest) {
                        Text(LabSourcesPolicy.versionLine(page), color = JarvisColors.Muted, fontSize = 12.sp)
                        Text(page.url, color = JarvisColors.Muted, fontSize = 11.sp)
                    }
                }
            }
        }
    }
    view.pending?.let { pending -> LabSourcePinPrompt(pending, view.busy, view.promptNotice, cancel, confirm) }
}

/**
 * The PIN prompt for one action. The PIN lives only in this dialog's memory: it isn't saved across a configuration change, it
 * is cleared when the dialog sends or closes, and the dialog's window is excluded from screenshots and the recents preview.
 */
@Composable
private fun LabSourcePinPrompt(pending: LabPendingAction, busy: Boolean, notice: String?, cancel: () -> Unit, confirm: (String) -> Unit) {
    var pin by remember(pending) { mutableStateOf("") }
    AlertDialog(
        onDismissRequest = { if (!busy) { pin = ""; cancel() } },
        properties = DialogProperties(securePolicy = SecureFlagPolicy.SecureOn),
        title = { Text("${pending.action.label}: ${pending.name}") },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text("Enter your Lab sources PIN. It's the PIN you set in the JARVIS browser app, not your owner key.", fontSize = 14.sp)
                OutlinedTextField(pin, { value -> pin = value.filter { it in '0'..'9' }.take(LabSourcesPolicy.MAX_PIN) },
                    label = { Text("Lab sources PIN") }, singleLine = true, enabled = !busy, modifier = Modifier.fillMaxWidth(),
                    visualTransformation = PasswordVisualTransformation(), keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.NumberPassword, autoCorrectEnabled = false))
                notice?.let { Text(it, color = JarvisColors.Amber, fontSize = 13.sp) }
                if (busy) LinearProgressIndicator(Modifier.fillMaxWidth(), color = JarvisColors.Mint, trackColor = JarvisColors.Line)
            }
        },
        confirmButton = {
            Button(onClick = { val entered = pin; pin = ""; confirm(entered) }, enabled = !busy && LabSourcesPolicy.pinShaped(pin),
                colors = ButtonDefaults.buttonColors(containerColor = JarvisColors.Mint, contentColor = JarvisColors.Ink)) { Text(pending.action.label) }
        },
        dismissButton = { TextButton(onClick = { pin = ""; cancel() }, enabled = !busy) { Text("Cancel") } })
}

/**
 * One source's notes on the phone (ADR 0054 slice 3): read-only, in Core's order, each with the owner's text, where it points, and
 * what Core allowed (an excerpt only while the source's permission allows it, otherwise Core's reason). Below, "Add a video note"
 * takes the note, the video's address and a time. Selecting page text to note stays in the browser.
 */
@Composable
private fun LabSourceNotesList(source: LabSourceDto, page: LabSourceNotesDto, busy: Boolean, saved: Int, addVideoNote: (LabSourceDto, String, String, String) -> Unit) {
    // LSNP-L1: once Core stores a note the text and time clear, so a second tap can't add it twice; the video address stays for the next note.
    var text by remember(source.key, saved) { mutableStateOf("") }
    var url by remember(source.key) { mutableStateOf("") }
    var time by remember(source.key, saved) { mutableStateOf("") }
    Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
        Text(if (page.notes.isEmpty()) "No notes on this source yet." else "Notes (${page.notes.size}${if (page.next != null) "+" else ""})",
            color = JarvisColors.Text, fontSize = 13.sp)
        for (note in page.notes) {
            Text(note.text, color = JarvisColors.Text, fontSize = 13.sp)
            Text(LabSourceNotesPolicy.anchor(note), color = JarvisColors.Muted, fontSize = 12.sp)
            for (line in LabSourceNotesPolicy.details(note)) Text(line, color = JarvisColors.Muted, fontSize = 12.sp)
            note.link?.let { Text(it, color = JarvisColors.Muted, fontSize = 11.sp) }
        }
        Text("Add a video note", color = JarvisColors.Text, fontSize = 13.sp)
        OutlinedTextField(text, { text = it.take(LabSourceNotesPolicy.MAX_TEXT) }, label = { Text("Note") }, enabled = !busy, modifier = Modifier.fillMaxWidth())
        OutlinedTextField(url, { url = it.trim() }, label = { Text("Video address (https)") }, singleLine = true, enabled = !busy, modifier = Modifier.fillMaxWidth(),
            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri, autoCorrectEnabled = false))
        OutlinedTextField(time, { time = it.filter { c -> c in '0'..'9' || c == ':' }.take(9) }, label = { Text("Time (seconds or m:ss)") }, singleLine = true,
            enabled = !busy, modifier = Modifier.fillMaxWidth(), keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Ascii, autoCorrectEnabled = false))
        Button(onClick = { addVideoNote(source, text, url, time) }, Modifier.heightIn(min = 48.dp), enabled = !busy && LabSourceNotesPolicy.problem(text, url, time) == null,
            colors = ButtonDefaults.buttonColors(containerColor = JarvisColors.Mint, contentColor = JarvisColors.Ink)) { Text("Add video note") }
    }
}
