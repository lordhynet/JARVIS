package uk.jarvis.mobile

/**
 * The Engineering Lab source registry as the phone sees it (ADR 0045 and 0046). Core decides everything: this file only
 * names what the phone may send and how it reads Core's answers. Kept pure so it is unit-tested without an Android runtime.
 */
data class LabSourceTermsDto(val licence: String = "", val checkedOn: String = "", val reviewer: String = "", val privateUseOnly: Boolean = false)

/** One source. [state] and [permitted] are Core's own words ("Proposed", "Link, Excerpt"); they are shown, never interpreted as rights. */
data class LabSourceDto(val key: String = "", val name: String = "", val root: String = "", val state: String = "", val permitted: String = "",
    val mayFetch: Boolean = false, val neverFetch: Boolean = false, val revision: Long = 0, val terms: LabSourceTermsDto? = null)

/** Core's one-time challenge for one exact action. Held in memory only until the action is sent. */
data class LabSourceChallengeDto(val token: String = "", val expiresAt: String = "")

/** The action the phone asks a challenge for. */
data class LabSourceChallengeBody(val action: String, val baseRevision: Long)

/** The same action with its challenge and the PIN. The PIN is never stored, logged or kept after the request returns. */
data class LabSourceActionBody(val action: String, val baseRevision: Long, val challenge: String, val pin: String)

/** The owner actions the phone offers. Recording a terms check, changing requested operations and adding a source stay in the browser. */
enum class LabSourceAction(val wire: String, val label: String) {
    Approve("Approve", "Approve"), Pause("Pause", "Pause"), Exclude("Exclude", "Exclude"), RestoreToProposed("RestoreToProposed", "Restore to proposed")
}

/** What a refused source request means for the screen. */
enum class LabSourceFailure { Revoke, GrantLost, Locked, WrongPinOrChallenge, PinLocked, Conflict, Retry }

internal object LabSourcesPolicy {
    const val MIN_PIN = 6
    const val MAX_PIN = 12

    /** Whether the text could be a PIN at all. Core alone decides whether it is the right one. */
    fun pinShaped(pin: String): Boolean = pin.length in MIN_PIN..MAX_PIN && pin.all { it in '0'..'9' }

    /**
     * The actions offered for a source in its current state, mirroring the browser panel. Offering one grants nothing: Core
     * re-decides when the action arrives.
     */
    fun actionsFor(source: LabSourceDto): List<LabSourceAction> = buildList {
        if ((source.state == "Proposed" || source.state == "Paused") && source.terms != null && !source.neverFetch) add(LabSourceAction.Approve)
        if (source.state == "Proposed" || source.state == "Approved") add(LabSourceAction.Pause)
        if (source.state != "Excluded") add(LabSourceAction.Exclude)
        if (source.state != "Proposed") add(LabSourceAction.RestoreToProposed)
    }

    /**
     * What a failed source request means. A loss of authority goes to the app's existing revocation; a known loss of the Lab
     * grant or a lock is handled as for every other Lab request. A 403 without Core's Lab reason is a wrong PIN or a spent
     * challenge; 429 is the PIN lockout (or too many challenges); 409 is a conflict Core explains.
     */
    fun failure(error: Exception, revoked: Boolean): LabSourceFailure = when {
        revoked -> LabSourceFailure.Revoke
        LabModePolicy.knownGrantLoss(error) -> LabSourceFailure.GrantLost
        error is CoreHttpException && error.status == 403 && error.labRefusal == uk.jarvis.mobile.contracts.CoreLabProtocol.REFUSAL_LOCKED -> LabSourceFailure.Locked
        error is CoreHttpException && error.status == 403 -> LabSourceFailure.WrongPinOrChallenge
        error is CoreHttpException && error.status == 429 -> LabSourceFailure.PinLocked
        error is CoreHttpException && error.status == 409 -> LabSourceFailure.Conflict
        else -> LabSourceFailure.Retry
    }

    /** One line for a stored page. The time is Core's own text up to the minute, in UTC and labelled so; nothing is recalculated on the phone. */
    fun versionLine(page: LabSourceVersionDto): String {
        val whenFetched = page.retrievedAt.take(16).replace('T', ' ') + " UTC"
        val kept = if (page.status == "Stored") " · ${if (page.storedMode == "Excerpt") "excerpt" else "full text"}, ${page.textBytes} bytes" else ""
        val reason = page.quarantineReason?.takeIf { it.isNotBlank() }?.let { " · $it" } ?: ""
        return "$whenFetched · ${page.title.ifBlank { "Untitled" }} · ${page.status}$kept$reason · ${page.licence}"
    }

    /** The heading over a source's stored pages. */
    fun versionsHeading(view: LabSourceVersionsDto): String = when {
        view.total == 0 -> "Nothing has been fetched for this site yet."
        view.total > view.newest.size -> "Stored pages: the newest ${view.newest.size} of ${view.total}"
        else -> "Stored pages (${view.total})"
    }

    /** One line for a source row. */
    fun summary(source: LabSourceDto): String {
        val terms = source.terms?.let { "Terms: ${it.licence}, checked ${it.checkedOn}" } ?: "No terms check recorded: link only."
        val allowed = "Allowed now: ${source.permitted.ifBlank { "nothing" }}"
        return "$terms\n$allowed"
    }
}

/** One stored page of a source, as Core lists it: where and when it was fetched and what became of it. Never the page text. */
data class LabSourceVersionDto(val sequence: Int = 0, val url: String = "", val title: String = "", val storedMode: String = "", val textBytes: Long = 0,
    val retrievedAt: String = "", val licence: String = "", val status: String = "", val quarantineReason: String? = null)

/** The newest stored pages of one source and how many there are in all. */
data class LabSourceVersionsDto(val key: String = "", val total: Int = 0, val newest: List<LabSourceVersionDto> = emptyList())

/** The action waiting for the PIN. Nothing here is a secret: the PIN itself is only ever in the prompt and one request body. */
data class LabPendingAction(val key: String, val name: String, val action: LabSourceAction, val revision: Long)

/** What the Lab sources panel shows. [notice] is for the list; [promptNotice] is shown inside the PIN prompt. */
data class LabSourcesView(val shown: Boolean = false, val loading: Boolean = false, val sources: List<LabSourceDto> = emptyList(), val notice: String? = null,
    val pending: LabPendingAction? = null, val busy: Boolean = false, val promptNotice: String? = null,
    /** Stored pages the owner asked to see, by source key. */
    val versions: Map<String, LabSourceVersionsDto> = emptyMap())

/** How the panel changes after a refused request. Pure, so the PIN prompt's behaviour is unit-tested. */
internal object LabSourcesReducer {
    const val UNREACHABLE = "Core can't be reached right now. Nothing was changed."

    /** A request failed for a reason the panel itself shows (authority losses are handled by the Lab's own revocation paths). */
    fun refused(view: LabSourcesView, kind: LabSourceFailure, message: String?): LabSourcesView = when (kind) {
        // One guess per challenge: the prompt stays open for another try, with Core's own words.
        LabSourceFailure.WrongPinOrChallenge -> view.copy(loading = false, busy = false,
            promptNotice = if (view.pending != null) message ?: "That PIN wasn't accepted." else null, notice = if (view.pending == null) message else view.notice)
        // Locked out or switched off: no point asking again, so the prompt closes.
        LabSourceFailure.PinLocked, LabSourceFailure.Conflict -> view.copy(loading = false, busy = false, pending = null, promptNotice = null, notice = message)
        LabSourceFailure.Retry -> view.copy(loading = false, busy = false, promptNotice = if (view.pending != null) UNREACHABLE else null,
            notice = if (view.pending == null) UNREACHABLE else view.notice)
        LabSourceFailure.Revoke, LabSourceFailure.GrantLost, LabSourceFailure.Locked -> LabSourcesView()
    }

    /** Core applied the action: the row is replaced with Core's answer and the prompt closes. */
    fun applied(view: LabSourcesView, updated: LabSourceDto): LabSourcesView = view.copy(busy = false, pending = null, promptNotice = null,
        sources = view.sources.map { if (it.key == updated.key) updated else it },
        // The stored-pages list shown for this source predates the action (an exclusion purges it): drop it until asked for again.
        versions = view.versions - updated.key,
        notice = view.pending?.let { "${it.name}: ${it.action.label.lowercase()} done." })
}
