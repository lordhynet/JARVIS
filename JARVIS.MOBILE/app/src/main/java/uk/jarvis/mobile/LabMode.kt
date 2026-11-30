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

/** Lab mode's first screen: whether Core lets this device use the Lab. No notebook content exists in the app yet. */
@Composable
fun LabPanel(status: LabStatus?, voiceActive: Boolean, retry: () -> Unit,
    explanations: List<LabExplanation> = emptyList(), explanationNotice: String = "", audioBusy: Boolean = voiceActive) {
    Column(verticalArrangement = Arrangement.spacedBy(12.dp)) {
        Text("Engineering Lab", color = JarvisColors.Text, fontSize = 22.sp)
        val (message, color) = when (status) {
            null, LabStatus.Checking -> "Checking Lab access with Core…" to JarvisColors.Muted
            LabStatus.Granted -> "Lab access is on. Explore the worked examples below. The drawing canvas is not available in this build." to JarvisColors.Mint
            LabStatus.NotGranted -> "Lab access isn't on for this phone yet. Turn it on for this device in JARVIS device permissions." to JarvisColors.Amber
            LabStatus.Locked -> "Unlock this phone to use the Lab." to JarvisColors.Amber
            LabStatus.Unreachable -> "Core can't be reached. Private Lab content needs current Core access. Previously saved public examples can be used offline." to JarvisColors.Amber
        }
        Text(message, color = color, fontSize = 15.sp)
        if (voiceActive) Text("Voice keeps running. Switch back to Audio-only to control it.", color = JarvisColors.Muted, fontSize = 13.sp)
        if (status != null && status != LabStatus.Checking && status != LabStatus.Granted)
            OutlinedButton(onClick = retry, Modifier.heightIn(min = 48.dp)) { Text("Check again", color = JarvisColors.Text) }
        if (explanationNotice.isNotBlank()) Text(explanationNotice, color = JarvisColors.Amber)
        if (explanations.isNotEmpty() && status in setOf(LabStatus.Granted, LabStatus.Unreachable))
            LabExplanations(explanations, audioBusy)
    }
}
