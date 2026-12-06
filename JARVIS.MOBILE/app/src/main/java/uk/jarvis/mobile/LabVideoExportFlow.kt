package uk.jarvis.mobile

import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.withContext

/**
 * LEP-H1: the local MP4 export, held by the view model so it survives the system "save as" screen (which stops this activity) and a
 * rotation. The phone records what to export, Android's document picker creates the target, and only then is the export started, once
 * the Lab access check that follows the return to the app has settled. Kept pure here so the lifecycle rules are unit-tested.
 */
data class LabPendingVideoExport(val lesson: LabExplanation, val narrated: Boolean, val reducedMotion: Boolean) {
    /** The file name offered in the "save as" screen. */
    val fileName: String get() = "jarvis-${lesson.id}-v${lesson.version}.mp4"
}

/** What the export controls show. [pending] is true while the "save as" screen is open or the access check is settling. */
data class LabVideoExportView(val pending: Boolean = false, val exporting: Boolean = false, val progress: String = "", val message: String = "")

/** What to do with a document the "save as" screen returned. */
enum class LabExportGate { Start, Wait, Discard }

internal object LabVideoExportPolicy {
    const val CANCELLED = "Export cancelled. No completed video was saved."
    const val NOT_ALLOWED = "Export stopped: the Lab is no longer open and unlocked on this phone. No video was saved."
    const val REMOVE_INCOMPLETE = "Export failed or was cancelled. Remove the incomplete file from the chosen location."
    const val SETTLE_MILLIS = 20_000L

    /**
     * Start only with a recorded request, an unlocked phone, Lab mode and confirmed (or offline) Lab access. While the access check
     * that runs on returning to the app is still in progress, wait. Anything else discards the document the picker created.
     */
    fun gate(pending: Boolean, locked: Boolean, mode: AppMode, lab: LabStatus?): LabExportGate = when {
        !pending || locked || mode != AppMode.Lab -> LabExportGate.Discard
        lab == null || lab == LabStatus.Checking -> LabExportGate.Wait
        LabModePolicy.usable(lab) -> LabExportGate.Start
        else -> LabExportGate.Discard
    }

    /** Leaving the app stops an export that is rendering; a request waiting on the "save as" screen is kept (the picker caused the stop). */
    fun cancelOnBackground(exporting: Boolean): Boolean = exporting

    /**
     * LEP-M3: wait for the gate, then run the export, or else discard the document the picker created. The discard is in a finally,
     * so a cancelled wait (revocation, disconnect, a mode switch, a data wipe) still deletes the empty file and clears the pending state.
     */
    suspend fun settle(awaitGate: suspend () -> LabExportGate, discard: suspend () -> Boolean, run: suspend () -> Unit, publish: (LabVideoExportView) -> Unit) {
        var started = false
        try {
            if (awaitGate() != LabExportGate.Start) return
            started = true
            run()
        } finally {
            if (!started) {
                val removed = withContext(NonCancellable) { discard() }
                publish(LabVideoExportView(message = if (removed) NOT_ALLOWED else REMOVE_INCOMPLETE))
            }
        }
    }
}
