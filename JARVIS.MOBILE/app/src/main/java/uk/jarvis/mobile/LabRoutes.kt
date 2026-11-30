package uk.jarvis.mobile

import uk.jarvis.mobile.contracts.CoreLabProtocol

/**
 * Lab mode's own Core surface (ADR 0041/0042). Separate from the audio companion allowlist: Lab mode reaches only Lab
 * routes, and audio-only mode never reaches them. This slice allows only the access check; notebook routes come later.
 */
internal object LabRoutes {
    fun allowed(path: String, method: String): Boolean = method == "GET" && path == CoreLabProtocol.ACCESS

    /** The device's current lock state, reported on every Lab request. Core refuses anything but an explicit "unlocked". */
    fun lockReport(keyguardLocked: Boolean): String = if (keyguardLocked) CoreLabProtocol.LOCKED else CoreLabProtocol.UNLOCKED
}

/** Core's answer to the Lab access check. */
data class LabAccessView(val granted: Boolean = false, val actor: String = "")

/** Which experience the app shows. Presentation only: it grants no access and never touches voice ownership. */
enum class AppMode { AudioOnly, Lab }
