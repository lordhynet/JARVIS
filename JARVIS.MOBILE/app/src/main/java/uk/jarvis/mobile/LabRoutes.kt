package uk.jarvis.mobile

import uk.jarvis.mobile.contracts.CoreLabProtocol

/**
 * Lab mode's own Core surface (ADR 0041/0042). Separate from the audio companion allowlist: Lab mode reaches only Lab
 * routes, and audio-only mode never reaches them. Allowed: the access check, creating a notebook, reading one notebook and
 * saving its canvas, the source registry for a granted phone (the list, a PIN challenge and an action; ADR 0046), and a notebook's
 * AI notes: listing them, asking about part of the notebook and deciding on a note (ADR 0050).
 * Listing and deleting notebooks, the owner's source routes and the PIN's own management aren't reachable from the phone.
 */
internal object LabRoutes {
    private const val ID = "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}"
    private val notebook = Regex("^" + Regex.escape(CoreLabProtocol.NOTEBOOKS) + "/$ID$")
    private val canvas = Regex("^" + Regex.escape(CoreLabProtocol.NOTEBOOKS) + "/$ID/canvas$")
    private val notes = Regex("^" + Regex.escape(CoreLabProtocol.NOTEBOOKS) + "/$ID/notes$")
    private val ask = Regex("^" + Regex.escape(CoreLabProtocol.NOTEBOOKS) + "/$ID/ask$")
    private val decision = Regex("^" + Regex.escape(CoreLabProtocol.NOTEBOOKS) + "/$ID/notes/$ID/decision$")
    private const val KEY = "[a-z0-9-]{1,64}"
    private val sourceStep = Regex("^" + Regex.escape(CoreLabProtocol.PHONE_SOURCES) + "/$KEY/(challenge|actions)$")
    private val sourceVersions = Regex("^" + Regex.escape(CoreLabProtocol.PHONE_SOURCES) + "/$KEY/versions$")
    // ADR 0054: a source's notes, read and create only (never edit or delete).
    private val sourceNotes = Regex("^" + Regex.escape(CoreLabProtocol.PHONE_SOURCES) + "/$KEY/notes$")
    fun allowed(path: String, method: String): Boolean = when (method) {
        // ADR 0058: the public, authored explanation catalogue (read only). Added to the routes above, never instead of them.
        "GET" -> path == CoreLabProtocol.ACCESS || path == CoreLabProtocol.EXPLANATIONS || notebook.matches(path) || path == CoreLabProtocol.PHONE_SOURCES || sourceVersions.matches(path) ||
            notes.matches(path) || sourceNotes.matches(path)
        "POST" -> path == CoreLabProtocol.NOTEBOOKS || sourceStep.matches(path) || ask.matches(path) || decision.matches(path) || sourceNotes.matches(path)
        "PUT" -> canvas.matches(path)
        else -> false
    }
    fun notebook(id: String) = "${CoreLabProtocol.NOTEBOOKS}/$id"
    fun canvas(id: String) = "${CoreLabProtocol.NOTEBOOKS}/$id/canvas"
    fun notes(id: String) = "${CoreLabProtocol.NOTEBOOKS}/$id/notes"
    fun ask(id: String) = "${CoreLabProtocol.NOTEBOOKS}/$id/ask"
    fun decision(id: String, noteId: String) = "${CoreLabProtocol.NOTEBOOKS}/$id/notes/$noteId/decision"
    fun sourceChallenge(key: String) = "${CoreLabProtocol.PHONE_SOURCES}/$key/challenge"
    fun sourceActions(key: String) = "${CoreLabProtocol.PHONE_SOURCES}/$key/actions"
    fun sourceVersions(key: String) = "${CoreLabProtocol.PHONE_SOURCES}/$key/versions"
    fun sourceNotes(key: String) = "${CoreLabProtocol.PHONE_SOURCES}/$key/notes"

    /** The device's current lock state, reported on every Lab request. Core refuses anything but an explicit "unlocked". */
    fun lockReport(keyguardLocked: Boolean): String = if (keyguardLocked) CoreLabProtocol.LOCKED else CoreLabProtocol.UNLOCKED
}

/** Core's answer to the Lab access check. */
data class LabAccessView(val granted: Boolean = false, val actor: String = "")

/** Which experience the app shows. Presentation only: it grants no access and never touches voice ownership. */
enum class AppMode { AudioOnly, Lab }

/** Lab mode decisions, kept pure so they are unit-tested without an Android runtime. */
internal object LabModePolicy {
    /** The saved presentation mode. Anything but an exact "Lab" is Audio-only. It is never a permission. */
    fun modeFrom(saved: String?): AppMode = if (saved == AppMode.Lab.name) AppMode.Lab else AppMode.AudioOnly

    /**
     * Lab replaces the main screen only when nothing more important needs it: a pairing offer to review, or an active
     * recording with its safety controls, always takes priority.
     */
    fun showLab(connected: Boolean, mode: AppMode, pairingOffered: Boolean, recordingActive: Boolean): Boolean =
        connected && mode == AppMode.Lab && !pairingOffered && !recordingActive

    /**
     * The status for a failed Lab access check, or null when the failure is a loss of authority (revoked credential, erased
     * or changed Core data) that must go through the app's existing revocation instead of being shown as a Lab status.
     */
    fun statusFor(error: Exception, revoked: Boolean): LabStatus? = when {
        revoked -> null
        error is CoreHttpException && error.status == 403 && error.labRefusal == CoreLabProtocol.REFUSAL_NOT_GRANTED -> LabStatus.NotGranted
        error is CoreHttpException && error.status == 403 && error.labRefusal == CoreLabProtocol.REFUSAL_LOCKED -> LabStatus.Locked
        else -> LabStatus.Unreachable   // includes a 403 without a known reason: uncertain, so nothing is erased
    }

    /** INK5: what to show for an access answer: "granted" is never published for a phone that is locked now. */
    fun published(status: LabStatus, lockedNow: Boolean): LabStatus = if (usable(status) && lockedNow) LabStatus.Locked else status

    /** Whether the local notebook may be open: confirmed access, or offline after a recent confirmation. */
    fun usable(status: LabStatus?): Boolean = status == LabStatus.Granted || status == LabStatus.Offline

    /** How long after a confirmed grant this connection may keep drawing offline. */
    const val OFFLINE_WINDOW_MS = 24L * 60 * 60 * 1000

    /**
     * OFFLINE1: only a pure transport failure (no answer from Core at all) can allow offline drawing. Any HTTP answer, including a
     * 403 without a reason or a server error, and any TLS failure (a certificate or pin mismatch) never does.
     */
    fun networkFailure(error: Exception): Boolean =
        error is java.io.IOException && error !is CoreHttpException && error !is javax.net.ssl.SSLException

    /**
     * Offline drawing: only when the access check failed for a network reason (Unreachable after a pure transport failure), on the
     * same connection that confirmed access within the window. Never at a cold start (nothing confirmed yet), never for a lock, a
     * refusal, an HTTP answer or a lost grant.
     */
    fun offline(result: LabStatus, networkFailure: Boolean, confirmedAt: Long?, now: Long): LabStatus =
        if (result == LabStatus.Unreachable && networkFailure && confirmedAt != null && now - confirmedAt in 0..OFFLINE_WINDOW_MS)
            LabStatus.Offline else result

    /** INK1: only Core's explicit "not granted" is a known loss of the Lab grant, which clears local ink. */
    fun knownGrantLoss(error: Exception): Boolean =
        error is CoreHttpException && error.status == 403 && error.labRefusal == CoreLabProtocol.REFUSAL_NOT_GRANTED

    /** SYNC5 and SYNC7: what a failed Lab notebook request means for the open notebook. */
    fun syncFailure(error: Exception, revoked: Boolean, notebookKnownOnCore: Boolean): SyncFailure = when {
        revoked -> SyncFailure.Revoke                                     // credential or Core data: the existing revocation
        knownGrantLoss(error) -> SyncFailure.GrantLost                    // wipe Lab ink, show "not granted"
        error is CoreHttpException && error.status == 403 && error.labRefusal == CoreLabProtocol.REFUSAL_LOCKED -> SyncFailure.Locked
        error is CoreHttpException && error.status == 410 -> SyncFailure.Deleted
        error is CoreHttpException && error.status == 404 && notebookKnownOnCore -> SyncFailure.Deleted   // deleted notebooks read as 404
        error is CoreHttpException && error.status == 409 -> SyncFailure.Conflict
        else -> SyncFailure.Retry                                         // includes a reasonless 403: uncertain, nothing erased
    }
}

enum class SyncFailure { Revoke, GrantLost, Locked, Deleted, Conflict, Retry }
