package uk.jarvis.mobile

import android.app.Application
import android.content.Intent
import android.net.Uri
import android.os.Build
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.google.gson.JsonObject
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import kotlinx.coroutines.sync.withLock
import uk.jarvis.mobile.contracts.*
import java.util.UUID
import java.net.URI

data class ScreenState(
    val connected: Boolean = false, val busy: Boolean = false, val notice: String = "",
    val url: String = "", val pairingOffered: Boolean = false, val offline: Boolean = false,
    val audioStarting: Boolean = false, val privacyRevoked: Boolean = false,
    val verified: Boolean = false, val voice: AiCapabilityStatus? = null, val legacyDrafts: Boolean = false,
    val certificateTrust: String? = null, val pairingHost: String? = null,
    val handoffs: CompanionHandoffView? = null,
    // Lab mode (ADR 0041): which experience is shown, and the latest Lab access check. Presentation only.
    val mode: AppMode = AppMode.AudioOnly, val lab: LabStatus? = null
)

enum class LabStatus { Checking, Granted, NotGranted, Locked, Unreachable }

/** Connection/device/audio transport only. Conversation and feature state live on Core. */
class JarvisViewModel(application: Application) : AndroidViewModel(application) {
    private val vault = CredentialVault(application)
    private val mutable = MutableStateFlow(ScreenState())
    val state = mutable.asStateFlow()
    private var api: CoreApi? = null
    private var connection: SavedConnection? = null
    private var offer: SavedConnection? = null
    private var preparationId: String? = null
    private var acceptedSession: String? = null
    private var handoffOperation: Pair<String, String>? = null
    private var connectionRefreshNeeded = false
    private fun locked() = getApplication<Application>().getSystemService(android.app.KeyguardManager::class.java).isDeviceLocked
    private val uiPrefs = application.getSharedPreferences("jarvis.ui", android.content.Context.MODE_PRIVATE)
    private fun savedMode() = LabModePolicy.modeFrom(uiPrefs.getString("mode", null))
    init { mutable.update { it.copy(mode = savedMode()) } }

    /** Switch the shown experience. Voice and audio ownership are untouched; Lab access is decided by Core, not by this switch. */
    fun setMode(mode: AppMode) {
        uiPrefs.edit().putString("mode", mode.name).apply()
        mutable.update { it.copy(mode = mode, lab = null) }
        if (mode == AppMode.Lab) checkLab()
    }

    // Lab ink (slice 4a): the local encrypted notebook. One writer at a time; the lock is shared with wipe, so a save that
    // was in flight can't recreate data after revocation or disconnect (the generation changes under the lock).
    private val inkLock = Any()
    private var inkGeneration = 0
    private var inkLog: InkLog? = null
    private var inkDocument = InkDocument()
    private val inkWriter = Dispatchers.IO.limitedParallelism(1)
    private val inkState = MutableStateFlow(InkView())
    val ink = inkState.asStateFlow()

    /** Opens the local notebook once Lab access is granted. A torn last stroke from a crash is dropped and reported. */
    fun openInk() {
        if (inkState.value.loaded) return
        val generation = synchronized(inkLock) { inkGeneration }
        viewModelScope.launch(inkWriter) {
            synchronized(inkLock) {
                if (generation != inkGeneration || inkLog != null) return@launch
                try {
                    val log = InkStore.open(getApplication())
                    val loaded = log.load()
                    val document = InkDocument()
                    loaded.ops.forEach { op -> runCatching { document.apply(op) } }
                    inkLog = log; inkDocument = document; inkOps = loaded.ops.size
                    inkState.value = InkView(document.visible, InkViewPolicy.notice(loaded.recovery), loaded = true)
                    scheduleInkSync()
                } catch (error: Exception) {
                    inkState.value = InkView(notice = "The Lab notebook couldn't be opened on this phone.", loaded = false)
                }
            }
        }
    }

    fun addStroke(stroke: InkStroke) = writeInk(listOf(InkOp.Add(stroke)))
    fun undoInk() { inkDocument.undo()?.let { writeInk(listOf(it)) } }
    fun clearInk() = writeInk(inkDocument.clear())

    /** Validates against the document, then appends and syncs each operation; the screen shows only what was saved. */
    private fun writeInk(ops: List<InkOp>) {
        if (ops.isEmpty()) return
        val generation = synchronized(inkLock) { inkGeneration }
        viewModelScope.launch(inkWriter) {
            synchronized(inkLock) {
                val log = inkLog ?: return@launch
                if (generation != inkGeneration) return@launch
                var notice: String? = null
                notice = appendInk(log, ops)
                inkState.value = inkState.value.copy(strokes = inkDocument.visible, notice = notice, loaded = true)
            }
            scheduleInkSync()
        }
    }

    /** Under inkLock: validate each operation, append and sync it to storage. Returns a notice if one was refused or not saved. */
    private fun appendInk(log: InkLog, ops: List<InkOp>): String? {
        for (op in ops) {
            try { inkDocument.apply(op) } catch (error: IllegalArgumentException) { return error.message }
            try { log.append(op); inkOps++ } catch (error: Exception) {
                // The document changed but the save failed: reload from what is actually on storage.
                val stored = log.load().ops
                inkDocument = InkDocument().also { d -> stored.forEach { runCatching { d.apply(it) } } }; inkOps = stored.size
                return "That stroke couldn't be saved on this phone."
            }
        }
        return null
    }

    // Lab ink sync (slice 4b): one sync at a time, started shortly after drawing stops, only while Lab access is granted and the
    // phone is unlocked. Every local write re-checks the wipe generation, so revocation can't be undone by a late response.
    private var inkOps = 0
    private val inkSyncLock = kotlinx.coroutines.sync.Mutex()
    private var inkSyncJob: Job? = null

    private fun scheduleInkSync() {
        if (inkSyncJob?.isActive == true) return
        inkSyncJob = viewModelScope.launch(Dispatchers.IO) {
            delay(1_500)
            inkSyncLock.withLock { repeat(3) { if (!syncInkOnce()) return@withLock } }
        }
    }

    private fun persistInkSync(generation: Int, state: InkSyncState): Boolean = synchronized(inkLock) {
        generation == inkGeneration && InkStore.writeSync(getApplication(), state)
    }

    private fun inkSyncNotice(generation: Int, message: String?) = synchronized(inkLock) {
        if (generation == inkGeneration) inkState.value = inkState.value.copy(sync = message)
    }

    /** One sync pass. Returns true when another pass may be needed (new strokes arrived or Core's copy was merged). */
    private suspend fun syncInkOnce(): Boolean {
        val client = api ?: return false
        if (state.value.lab != LabStatus.Granted || locked()) return false
        val app = getApplication<Application>()
        val (generation, canvas, ops, id) = synchronized(inkLock) {
            if (inkLog == null) return false
            InkSyncSnapshot(inkGeneration, InkSync.encode(InkSync.snapshot(inkDocument)), inkOps, InkStore.notebookId(app))
        }
        id ?: return false
        val sync = InkStore.readSync(app)
        if (sync.deletedOnCore) { inkSyncNotice(generation, "This notebook was deleted on Core. New strokes stay on this phone only."); return false }
        if (!InkSyncPolicy.needsSync(sync, ops)) { inkSyncNotice(generation, if (sync.incarnation != null) "Synced with Core." else null); return false }
        if (canvas == null) { inkSyncNotice(generation, "This notebook is too large to sync. It's saved on this phone."); return false }
        val (operation, pending) = InkSyncPolicy.operationFor(sync, ops) { UUID.randomUUID().toString() }
        if (!persistInkSync(generation, pending)) return false   // the operation ID is stored before it is sent
        try {
            val result = if (sync.incarnation == null) client.labCreateNotebook(locked(), LabCreateBody(operation, id, "Lab notebook", canvas))
                else client.labSaveCanvas(locked(), id, LabSaveBody(operation, sync.incarnation, sync.revision, canvas))
            persistInkSync(generation, pending.copy(incarnation = result.incarnation, revision = result.revision, syncedOps = ops,
                pendingOperation = null, pendingOps = -1))
            inkSyncNotice(generation, "Synced with Core.")
            return synchronized(inkLock) { inkOps != ops }
        } catch (error: Exception) {
            if (error is CancellationException) throw error
            if (revoked(error)) { revoke(client, CompanionAccessPolicy.eraseLegacyFor(error)); return false }
            val status = (error as? CoreHttpException)?.status
            if (status == 410) {
                persistInkSync(generation, pending.copy(deletedOnCore = true))
                inkSyncNotice(generation, "This notebook was deleted on Core. New strokes stay on this phone only.")
                return false
            }
            if (status == 409) return mergeFromCore(client, generation, id, sync)
            inkSyncNotice(generation, "Not synced yet. Strokes are saved on this phone and will sync when Core can be reached.")
            return false
        }
    }

    /** Core's copy moved on (or already exists): read it, merge by stroke ID into the local log, then sync again. */
    private suspend fun mergeFromCore(client: CoreApi, generation: Int, id: String, sync: InkSyncState): Boolean {
        val server = try { client.labNotebook(locked(), id) } catch (error: Exception) {
            if (error is CancellationException) throw error
            if (revoked(error)) revoke(client, CompanionAccessPolicy.eraseLegacyFor(error))
            else inkSyncNotice(generation, "Not synced yet. Strokes are saved on this phone.")
            return false
        }
        if (sync.incarnation != null && server.incarnation != sync.incarnation) {
            // A different notebook now has this ID on Core (the old one was deleted): never write into it.
            persistInkSync(generation, sync.copy(deletedOnCore = true))
            inkSyncNotice(generation, "This notebook was deleted on Core. New strokes stay on this phone only.")
            return false
        }
        if (sync.incarnation != null && server.revision == sync.revision) {
            inkSyncNotice(generation, "Core refused this sync. Strokes are saved on this phone."); return false
        }
        val merged = try { InkSync.decode(server.canvas) } catch (error: IllegalArgumentException) {
            inkSyncNotice(generation, error.message); return false
        }
        synchronized(inkLock) {
            val log = inkLog ?: return false
            if (generation != inkGeneration) return false
            val ops = try { InkSync.merge(inkDocument, merged) } catch (error: IllegalArgumentException) {
                inkState.value = inkState.value.copy(sync = "Core's copy of this notebook couldn't be merged."); return false
            }
            val notice = appendInk(log, ops)
            if (!InkStore.writeSync(getApplication(), sync.copy(incarnation = server.incarnation, revision = server.revision))) return false
            inkState.value = inkState.value.copy(strokes = inkDocument.visible, notice = notice)
        }
        return true
    }

    /** Deletes the local notebook, its identity and key (revocation, Core erasure, disconnect). */
    private fun wipeInk(): Boolean = synchronized(inkLock) {
        inkGeneration++; inkLog = null; inkDocument = InkDocument(); inkState.value = InkView()
        InkStore.wipe(getApplication())
    }

    /** Ask Core whether this device may use the Lab, reporting the current lock state. A locked phone is not asked at all. */
    fun checkLab() {
        val client = api ?: run { mutable.update { it.copy(lab = LabStatus.Unreachable) }; return }
        if (locked()) { mutable.update { it.copy(lab = LabStatus.Locked) }; return }
        mutable.update { it.copy(lab = LabStatus.Checking) }
        viewModelScope.launch {
            val status = try { if (client.labAccess(keyguardLocked = locked()).granted) LabStatus.Granted else LabStatus.NotGranted }
                catch (error: Exception) {
                    if (error is CancellationException) throw error
                    // A loss of authority (revoked credential, erased or changed Core data) goes through the existing
                    // revocation: stop voice, clear the connection, mark privacy revoked. An ordinary 403 is just "not granted".
                    LabModePolicy.statusFor(error, revoked(error)) ?: run { revoke(client, CompanionAccessPolicy.eraseLegacyFor(error)); return@launch }
                }
            if (api === client) mutable.update { it.copy(lab = status) }
            if (api === client && status == LabStatus.Granted && inkState.value.loaded) scheduleInkSync()
        }
    }
    fun sendHandoff(target: CompanionHandoffTarget) = work { client ->
        check(!locked()) { "Unlock before moving a conversation." }
        val session = mutable.value.handoffs?.activeSessionId ?: error("Start a conversation on this phone first.")
        val key = "$session:${target.deviceId}"
        val operation = handoffOperation?.takeIf { it.first == key }?.second ?: UUID.randomUUID().toString().also { handoffOperation = key to it }
        val view = client.send(CoreCompanionRoutes.VOICE_HANDOFF, CompanionHandoffRequest(deviceId, "start", session,
            targetDeviceId = target.deviceId, requestId = operation, locked = false), CompanionHandoffView::class.java)
        handoffOperation = null; if (api === client) mutable.update { it.copy(handoffs = view, notice = "Waiting for the other device to accept. Keep this voice connection open.") }
    }
    fun acceptHandoff(offer: CompanionHandoffItem, start: () -> Unit) = work { client ->
        HandoffTransfer(deviceId) { request -> client.send(CoreCompanionRoutes.VOICE_HANDOFF, request, CompanionHandoffView::class.java) }.accept(offer, ::locked)
        check(api === client && !locked()) { "Connection or lock state changed. Accept again when ready." }
        acceptedSession = offer.sessionId
        mutable.update { it.copy(busy = false) }; start()
    }
    fun declineHandoff(offer: CompanionHandoffItem) = work { client ->
        val view = HandoffTransfer(deviceId) { request -> client.send(CoreCompanionRoutes.VOICE_HANDOFF, request, CompanionHandoffView::class.java) }.decline(offer, locked())
        if (acceptedSession == offer.sessionId) acceptedSession = null
        if (api === client) mutable.update { it.copy(handoffs = view, notice = "Conversation transfer cancelled.") }
    }
    private val prefs = application.getSharedPreferences("installation", 0)
    private var deviceId = prefs.getString("id", null) ?: ("android-" + UUID.randomUUID()).also { prefs.edit().putString("id", it).apply() }
    init {
        application.cacheDir.listFiles()?.filter { it.name.startsWith("answer-") }?.forEach { it.delete() }
        vault.read()?.let { connect(it.url, it.token, it.certificateSha256) }
    }

    fun offerPairing(encoded: String) {
        runCatching {
            val parsed = Provisioning.parse(encoded)
            offer = parsed
            mutable.update { it.copy(pairingOffered = true, pairingHost = URI(parsed.url).rawAuthority,
                certificateTrust = CertificatePin.trustLabel(parsed.certificateSha256, connected = false), notice = "") }
        }.onFailure {
            offer = null
            mutable.update { it.copy(pairingOffered = false, pairingHost = null, certificateTrust = connection?.let { saved -> CertificatePin.trustLabel(saved.certificateSha256) },
                notice = "Pairing details were invalid. Send them again from your trusted Core computer.") }
        }
    }
    private var qrOffer: QrPairingOffer? = null
    fun offerQrPairing(link: String) {
        runCatching { QrPairing.parse(link) }.onSuccess { parsed ->
            qrOffer = parsed; offer = null
            mutable.update { it.copy(pairingOffered = true, pairingHost = parsed.host, certificateTrust = CertificatePin.trustLabel(null, connected = false), notice = "") }
        }.onFailure { error ->
            qrOffer = null
            mutable.update { it.copy(pairingOffered = offer != null, notice = error.message ?: "This is not a JARVIS pairing code.") }
        }
    }
    fun acceptPairing() {
        val scanned = qrOffer
        if (scanned == null) { offer?.let { connect(it.url, it.token, it.certificateSha256) }; return }
        if (mutable.value.busy) return
        viewModelScope.launch {
            mutable.update { it.copy(busy = true, notice = "") }
            try {
                val (saved, assigned) = QrPairing.exchange(scanned, deviceId, "Android ${Build.MODEL}")
                qrOffer = null; deviceId = assigned; prefs.edit().putString("id", assigned).apply()
                connect(saved.url, saved.token, null)
            } catch (error: Exception) {
                if (error is CancellationException) throw error
                mutable.update { it.copy(busy = false, notice = error.message ?: "Pairing failed. Try a new code.") }
            }
        }
    }
    fun connect(url: String, token: String, pin: String? = null) {
        if (vault.read() != SavedConnection(url.trim().trimEnd('/'), token.trim(), pin)) stopAudio()
        api?.invalidate(); viewModelScope.coroutineContext.cancelChildren(); api = null; connection = null; preparationId = null; acceptedSession = null; handoffOperation = null
        viewModelScope.launch {
            val offeredTrust = offer?.let { CertificatePin.trustLabel(it.certificateSha256, connected = false) }
            val offeredHost = offer?.let { URI(it.url).rawAuthority }
            mutable.value = ScreenState(busy = true, pairingOffered = offer != null, certificateTrust = offeredTrust, pairingHost = offeredHost, mode = savedMode())
            var client: CoreApi? = null
            try {
                require(token.isNotBlank()) { "Enter the Core connection key." }
                val saved = SavedConnection(CoreAddress.validate(url), token.trim(), pin)
                client = CoreApi(saved.url, saved.token, saved.certificateSha256); api = client; connection = saved
                val privacy = client.get(CoreCompanionRoutes.PRIVACY_STATUS, PrivacyStatus::class.java); client.bindEpoch(privacy.epoch)
                val devices = client.list(CoreCompanionRoutes.DEVICES, DeviceView::class.java)
                if (saved.token.startsWith("jdv1_")) {
                    val enrolled = devices.singleOrNull() ?: error("Ask the owner to enrol this audio companion on Core.")
                    deviceId = enrolled.device.registration.deviceId
                    prefs.edit().putString("id", deviceId).apply()
                }
                val existing = devices.firstOrNull { it.device.registration.deviceId == deviceId }
                if (CompanionRegistrationPolicy.shouldRegister(saved.token.startsWith("jdv1_"), existing != null,
                    existing?.device?.registration?.capabilities?.extra?.contains("audio-only") == true)) {
                    client.send(CoreCompanionRoutes.DEVICES, mapOf("deviceId" to deviceId, "name" to "Android ${Build.MODEL}", "kind" to "AndroidCompanion",
                        "capabilities" to mapOf("canListen" to true, "canSpeak" to true, "hasDisplay" to false, "canControlHome" to false, "extra" to listOf("native-android", "audio-only"))), JsonObject::class.java)
                } else client.send(CoreCompanionRoutes.heartbeat(deviceId), emptyMap<String, String>(), JsonObject::class.java)
                val voice = client.get(CoreCompanionRoutes.VOICE_STATUS, AiCapabilityStatus::class.java)
                vault.save(saved.url, saved.token, saved.certificateSha256); offer = null
                mutable.value = ScreenState(connected = true, url = saved.url, voice = voice, mode = savedMode(),
                    certificateTrust = CertificatePin.trustLabel(saved.certificateSha256),
                    verified = existing?.let { it.device.capabilitiesVerified && "audio-only" in it.device.registration.capabilities.extra } == true,
                    legacyDrafts = LegacyDraftRecovery.available(getApplication(), saved))
                connectionRefreshNeeded = false
                if (savedMode() == AppMode.Lab) checkLab()   // one current access check after a saved-Lab connection
            } catch (error: Exception) {
                if (error is CancellationException) throw error
                if (client != null && revoked(error)) revoke(client, CompanionAccessPolicy.eraseLegacyFor(error))
                else mutable.value = ScreenState(pairingOffered = offer != null, certificateTrust = offeredTrust, pairingHost = offeredHost, mode = savedMode(),
                    notice = CertificatePin.failureMessage(error) ?: if (error is CompanionSetupException) error.message.orEmpty() else "Could not reach Core: ${error.message.orEmpty()}")
            } finally { mutable.update { it.copy(busy = false) } }
        }
    }
    private fun revoked(error: Exception) = error is CorePrivacyException || error is CoreHttpException && error.status == 401
    private fun work(action: suspend (CoreApi) -> Unit) {
        val client = api ?: return
        if (mutable.value.busy) return
        viewModelScope.launch {
            mutable.update { it.copy(busy = true, notice = "") }
            try { action(client) }
            catch (error: Exception) {
                if (error is CancellationException) throw error
                if (revoked(error)) revoke(client, CompanionAccessPolicy.eraseLegacyFor(error))
                else if (api === client) mutable.update { it.copy(
                    notice = CertificatePin.failureMessage(error) ?: error.message ?: "Core could not complete the request.",
                    offline = error is java.io.IOException) }
            } finally { if (api === client) mutable.update { it.copy(busy = false, audioStarting = false) } }
        }
    }
    fun prepareLive(onReady: (String) -> Unit) = work { client ->
        startWithConnectionCheck(start = {
            check(mutable.value.verified) { "Confirm your microphone and earbuds in connection settings first." }
            check(mutable.value.voice?.ready == true) { mutable.value.voice?.detail ?: "Voice is not ready on Core." }
            val id = preparationId ?: UUID.randomUUID().toString().also { preparationId = it }
            client.send(CoreCompanionRoutes.heartbeat(deviceId), emptyMap<String, String>(), JsonObject::class.java)
            try {
                val prepared = client.send(CoreCompanionRoutes.VOICE_PREPARE, CompanionVoiceRequest(id, deviceId, true, locked()), CompanionVoiceSession::class.java)
                preparationId = null; val expected = acceptedSession; acceptedSession = null
                HandoffTransfer.continuePrepared(expected, prepared.sessionId) { onReady(prepared.sessionId) }
            } catch (error: CoreHttpException) { if (error.status in listOf(400, 409)) preparationId = null; throw error }
        }, check = { refreshConnection(client) }, accessRevoked = ::revoked)
    }
    private suspend fun refreshConnection(client: CoreApi): String {
        client.get(CoreCompanionRoutes.PRIVACY_STATUS, PrivacyStatus::class.java)
        client.send(CoreCompanionRoutes.heartbeat(deviceId), emptyMap<String, String>(), JsonObject::class.java)
        val voice = client.get(CoreCompanionRoutes.VOICE_STATUS, AiCapabilityStatus::class.java)
        val device = client.list(CoreCompanionRoutes.DEVICES, DeviceView::class.java).firstOrNull { it.device.registration.deviceId == deviceId }
        check(api === client) { "Core connection changed. Try again on the current connection." }
        val summary = if (voice.ready) "Connected to Core. Voice is ready." else "Connected to Core. ${voice.detail}"
        mutable.update { it.copy(voice = voice, verified = device?.device?.let { enrolled -> enrolled.capabilitiesVerified && "audio-only" in enrolled.registration.capabilities.extra } == true, offline = false) }
        connectionRefreshNeeded = false
        return summary
    }
    fun refresh() = work { client ->
        val summary = refreshConnection(client)
        mutable.update { it.copy(notice = summary) }
    }
    fun verifyAudio() = work { client ->
        val device = client.list(CoreCompanionRoutes.DEVICES, DeviceView::class.java).firstOrNull { it.device.registration.deviceId == deviceId }
        mutable.update { it.copy(verified = device?.device?.capabilitiesVerified == true,
            notice = "Confirm this device's audio on the trusted Core computer, then refresh. The phone cannot verify itself.") }
    }
    suspend fun poll() {
        if (!mutable.value.connected || mutable.value.busy) return
        val client = api ?: return
        try {
            client.get(CoreCompanionRoutes.PRIVACY_STATUS, PrivacyStatus::class.java)
            client.send(CoreCompanionRoutes.heartbeat(deviceId), emptyMap<String, String>(), JsonObject::class.java)
            val handoffs = client.send(CoreCompanionRoutes.VOICE_HANDOFF, CompanionHandoffRequest(deviceId, "poll", locked = locked()), CompanionHandoffView::class.java)
            val refreshed = if (connectionRefreshNeeded && api === client) refreshConnection(client) else null
            if (api === client) { mutable.update { it.copy(offline = false, handoffs = handoffs, notice = refreshed ?: it.notice) }; HandoffNotifications.show(getApplication(), handoffs) }
        } catch (error: Exception) {
            if (error is CancellationException) throw error
            if (revoked(error)) revoke(client, CompanionAccessPolicy.eraseLegacyFor(error))
            else if (api === client) {
                connectionRefreshNeeded = true
                mutable.update { it.copy(offline = true,
                    notice = CertificatePin.failureMessage(error) ?: "Core is unreachable. Voice requires a live connection.") }
            }
        }
    }
    fun reportAudioIssue(message: String) { mutable.update { it.copy(notice = message, audioStarting = false) } }
    fun setAudioStarting(value: Boolean) { mutable.update { it.copy(audioStarting = value) } }
    fun exportLegacy(uri: Uri) {
        val saved = connection ?: return
        val client = api ?: return
        viewModelScope.launch {
            try { client.get(CoreCompanionRoutes.PRIVACY_STATUS, PrivacyStatus::class.java); withContext(Dispatchers.IO) {
                val plain = LegacyDraftRecovery.export(getApplication(), saved)
                getApplication<Application>().contentResolver.openOutputStream(uri, "w")?.use { it.write(plain) } ?: error("The chosen file could not be opened.")
            }; reportAudioIssue("Legacy local drafts exported. Nothing was uploaded or replayed.") }
            catch (error: Exception) { if (error is CancellationException) throw error; if (revoked(error)) revoke(client, CompanionAccessPolicy.eraseLegacyFor(error)) else reportAudioIssue("Export failed; the encrypted originals remain on this phone.") }
        }
    }
    private fun stopAudio() {
        if (LiveVoiceService.state.value.active) getApplication<Application>().startService(Intent(getApplication(), LiveVoiceService::class.java).setAction(LiveVoiceService.STOP))
    }
    private fun revoke(client: CoreApi, eraseLegacy: Boolean) {
        client.invalidate(); if (api !== client) return
        stopAudio(); val saved = connection; api = null; connection = null; preparationId = null; acceptedSession = null; handoffOperation = null
        viewModelScope.coroutineContext.cancelChildren()
        var cleaned = true
        if (eraseLegacy && saved != null) runCatching { LegacyDraftRecovery.eraseIdentity(getApplication(), saved) }.onFailure { cleaned = false }
        if (!wipeInk()) cleaned = false
        if (vault.read()?.let { client.uses(it) } == true) vault.clear()
        mutable.value = ScreenState(privacyRevoked = true, notice = if (cleaned) "Core access changed. Voice stopped; reconnect with the current Core." else "Core access changed. Voice stopped; local legacy-file cleanup needs retry in Settings.")
    }
    fun disconnect() {
        stopAudio(); api?.invalidate(); api = null; connection = null; offer = null; preparationId = null; acceptedSession = null; handoffOperation = null
        viewModelScope.coroutineContext.cancelChildren()
        vault.clear()
        val inkWiped = wipeInk()
        try { LegacyDraftRecovery.eraseAll(getApplication()); check(inkWiped); mutable.value = ScreenState() }
        catch (_: Exception) { mutable.value = ScreenState(notice = "Connection removed, but local legacy files could not be erased. Retry cleanup.") }
    }
}
