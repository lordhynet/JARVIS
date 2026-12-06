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
    val versions: Map<String, LabSourceVersionsDto> = emptyMap(),
    /** Notes the owner asked to see, by source key (ADR 0054). */
    val notes: Map<String, LabSourceNotesDto> = emptyMap(),
    /** The video note waiting for Core's answer, so a retry keeps its request id. */
    val pendingNote: LabPendingVideoNote? = null,
    /** How many video notes Core has stored this session; the form clears when it advances (LSNP-L1). */
    val notesSaved: Int = 0)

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
        // LSNP-1: so do its notes (their excerpts and links were allowed under the old permission) and any note waiting to be sent.
        notes = view.notes - updated.key, pendingNote = view.pendingNote?.takeIf { it.key != updated.key },
        notice = view.pending?.let { "${it.name}: ${it.action.label.lowercase()} done." })

    /**
     * LSNP-1: a refreshed source list. Stored pages and notes stay on screen only for a source that is unchanged (same revision, state
     * and permission); anything else was read under rights that may no longer hold, so it is dropped until asked for again. A note
     * waiting to be sent is dropped if its source is gone or excluded.
     */
    fun refreshed(view: LabSourcesView, list: List<LabSourceDto>): LabSourcesView {
        val before = view.sources.associateBy { it.key }
        val unchanged = list.filter { now -> before[now.key]?.let { it.revision == now.revision && it.state == now.state && it.permitted == now.permitted } == true }
            .map { it.key }.toSet()
        val live = list.filter { it.state != "Excluded" }.map { it.key }.toSet()
        return view.copy(loading = false, sources = list, versions = view.versions.filterKeys { it in unchanged }, notes = view.notes.filterKeys { it in unchanged },
            pendingNote = view.pendingNote?.takeIf { it.key in live })
    }
}

// ADR 0054 slice 3: a source's notes on the phone. The phone reads them and adds video notes (address and time); it never edits or
// deletes a note, and selecting page text stays in the browser. Core decides what is shown: the excerpt and link are present only
// while the source's current permission allows them, and each withheld one comes with Core's own reason.

/** Why Core withheld an excerpt or link, in Core's words. */
data class LabSourceNoteWithheldDto(val reason: String = "", val message: String = "")

/** One note as Core returns it to the phone. */
data class LabSourceNoteDto(val id: String = "", val sourceKey: String = "", val text: String = "", val versionSequence: Int? = null, val start: Int? = null,
    val length: Int? = null, val videoUrl: String? = null, val timestampSeconds: Int? = null, val questionForLater: Boolean = false, val revision: Int = 0,
    val createdAt: String = "", val excerpt: String? = null, val truncated: Boolean = false, val link: String? = null,
    val withheld: List<LabSourceNoteWithheldDto> = emptyList(), val videoNotice: String? = null)

/** A page of one source's notes, in Core's order (document place, then time). */
data class LabSourceNotesDto(val key: String = "", val notes: List<LabSourceNoteDto> = emptyList(), val next: String? = null)

/** A new video note. The request id is kept until Core answers, so a retry after a lost answer finds the same note. */
data class LabSourceVideoNoteBody(val requestId: String, val text: String, val videoUrl: String, val timestampSeconds: Int, val questionForLater: Boolean = false)

/** The request id held for one exact video note until Core answers. */
data class LabPendingVideoNote(val key: String, val signature: String, val requestId: String)

internal object LabSourceNotesPolicy {
    const val MAX_TEXT = 4_000
    /** Longest video the time field accepts: 24 hours. Core still checks the bounds. */
    const val MAX_SECONDS = 24 * 60 * 60

    /** A time as seconds ("95"), minutes:seconds ("1:35") or hours:minutes:seconds ("1:01:35"); null when it isn't one. */
    fun seconds(input: String): Int? {
        val parts = input.trim().split(':')
        if (parts.isEmpty() || parts.size > 3 || parts.any { it.isEmpty() || it.length > 6 || !it.all { c -> c in '0'..'9' } }) return null
        val values = parts.map { it.toInt() }
        if (values.drop(1).any { it >= 60 }) return null
        val total = values.fold(0L) { sum, value -> sum * 60 + value }
        return if (total in 0..MAX_SECONDS.toLong()) total.toInt() else null
    }

    /** What's wrong with a video note before anything is sent, or null when it can go to Core (which decides the rest). */
    fun problem(text: String, url: String, time: String): String? = when {
        text.isBlank() -> "Write the note first."
        text.length > MAX_TEXT -> "Keep the note under $MAX_TEXT characters."
        !url.trim().startsWith("https://", ignoreCase = true) -> "Use the video's https address."
        seconds(time) == null -> "Give the time as seconds or minutes:seconds."
        else -> null
    }

    /** The same note text, address and time keep the same request id; anything else is a new note. */
    fun signature(key: String, text: String, url: String, seconds: Int): String = listOf(key, text.trim(), url.trim(), seconds.toString()).joinToString("\u0000")

    /** "m:ss" or "h:mm:ss". */
    fun clock(seconds: Int): String {
        val h = seconds / 3600; val m = seconds % 3600 / 60; val s = seconds % 60
        return if (h > 0) "%d:%02d:%02d".format(h, m, s) else "%d:%02d".format(m, s)
    }

    /** Where the note points: a video time or a place in a stored page. */
    fun anchor(note: LabSourceNoteDto): String = when {
        note.timestampSeconds != null -> "Video at ${clock(note.timestampSeconds)}"
        note.versionSequence != null -> "Stored page ${note.versionSequence}" + (note.start?.let { ", place $it" } ?: "")
        else -> "Note"
    }

    /** The lines shown under a note, after its own text: the excerpt (if Core allowed it), the withheld reasons and the video notice. */
    fun details(note: LabSourceNoteDto): List<String> = buildList {
        note.excerpt?.let { add("“$it${if (note.truncated) "…" else ""}”") }
        for (withheld in note.withheld) add(withheld.message)
        note.videoNotice?.let { add(it) }
        if (note.questionForLater) add("Question for later")
    }
}

/** How the sources panel changes around a video note. Pure, so request-id reuse is unit-tested. */
internal object LabSourceNotesReducer {
    /** The same note (source, text, address and time) keeps its held request id; any other note gets a fresh one. */
    fun pendingFor(view: LabSourcesView, key: String, text: String, url: String, seconds: Int, newId: () -> String): LabPendingVideoNote {
        val signature = LabSourceNotesPolicy.signature(key, text, url, seconds)
        return view.pendingNote?.takeIf { it.signature == signature } ?: LabPendingVideoNote(key, signature, newId())
    }

    /** Core stored the note: the source's notes are replaced with Core's list, the held request id is released and the form is cleared. */
    fun added(view: LabSourcesView, source: LabSourceDto, page: LabSourceNotesDto, sent: LabPendingVideoNote): LabSourcesView =
        view.copy(busy = false, notes = view.notes + (source.key to page), pendingNote = view.pendingNote?.takeIf { it != sent },
            notesSaved = view.notesSaved + 1, notice = source.name + ": video note added.")

    /** LSNP-2: Core refused this exact note and said why (bad input 400, gone 404, conflict or cap 409); a retry can't help. */
    fun explainedByCore(status: Int): Boolean = status == 400 || status == 404 || status == 409

    /** Core's explained refusal: its words are shown and the held request id is dropped, so a changed note gets a fresh one. */
    fun refusedByCore(view: LabSourcesView, message: String?): LabSourcesView =
        view.copy(busy = false, pendingNote = null, notice = message ?: "Core refused that note.")
}
