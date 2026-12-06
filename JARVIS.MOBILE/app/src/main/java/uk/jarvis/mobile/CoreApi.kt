package uk.jarvis.mobile

import com.google.gson.Gson
import com.google.gson.JsonParser
import com.google.gson.reflect.TypeToken
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import uk.jarvis.mobile.contracts.CoreCompanionHeaders
import uk.jarvis.mobile.contracts.CoreCompanionRoutes
import java.io.ByteArrayOutputStream
import java.net.HttpURLConnection
import java.net.URI
import javax.net.ssl.HttpsURLConnection

object CoreAddress {
    fun validate(raw: String): String {
        val uri = URI(raw.trim())
        require(uri.scheme == "https" && !uri.host.isNullOrBlank() && uri.userInfo == null && uri.rawQuery == null && uri.fragment == null) {
            "Use your trusted HTTPS Core address, for example https://jarvis.your-private-network.example"
        }
        require(uri.path.isNullOrEmpty() || uri.path == "/") { "Use the server root address without a path." }
        return raw.trim().trimEnd('/')
    }
}

// labRefusal: why a Lab request was refused (CoreLabProtocol.REFUSAL_*), when Core said; null otherwise.
class CoreHttpException(val status: Int, message: String, val labRefusal: String? = null) : java.io.IOException(message)

class CoreApi(rawUrl: String, private val token: String, certificateSha256: String? = null) {
    private val privacy = PrivacyBoundary()
    fun bindEpoch(epoch: Long) = privacy.bind(epoch)
    fun invalidate() = privacy.invalidate()
    // INK2: the verified Core scope that local Lab ink belongs to: this address and its bound privacy epoch, hashed. Null until
    // the epoch is verified, so ink never opens under an unknown scope.
    fun labScope(): String? = privacy.epoch?.let { epoch ->
        java.security.MessageDigest.getInstance("SHA-256").digest("lab-scope-v1|$base|$epoch".toByteArray(Charsets.UTF_8)).joinToString("") { "%02x".format(it) }
    }
    private val base = CoreAddress.validate(rawUrl)
    fun uses(connection: SavedConnection): Boolean = base == CoreAddress.validate(connection.url) && token == connection.token
    private val pinnedSockets = certificateSha256?.let { CertificatePin.sockets(it) }
    private val gson = Gson()
    // lockReport is set only for Lab requests, which use the separate Lab allowlist; companion requests are unchanged.
    private suspend fun exchange(path: String, body: Any?, method: String, lockReport: String? = null): String = withContext(Dispatchers.IO) {
        if (lockReport == null) require(CompanionRoutes.allowed(path, method)) { "This audio companion only connects voice and device controls to Core." }
        else require(LabRoutes.allowed(path, method)) { "Lab mode only connects to Engineering Lab routes." }
        val responseLimit = 1_048_576
        val privacyStatus = path == CoreCompanionRoutes.PRIVACY_STATUS
        if (!privacyStatus) {
            check(privacy.epoch != null) { "Reconnect to verify Core privacy before accessing data." }
            privacy.verify(privacy.epoch)
        }
        val connection = URI(base + path).toURL().openConnection() as HttpURLConnection
        try {
            // Exact trusted certificate pin; normal hostname verification remains enabled.
            if (connection is HttpsURLConnection && pinnedSockets != null) connection.sslSocketFactory = pinnedSockets
            connection.instanceFollowRedirects = false
            connection.connectTimeout = 10_000; connection.readTimeout = if (path == CoreCompanionRoutes.VOICE_HANDOFF) 10_000 else 60_000; connection.requestMethod = method
            connection.setRequestProperty(CoreCompanionHeaders.API_KEY, token)
            if (lockReport != null) connection.setRequestProperty(uk.jarvis.mobile.contracts.CoreLabProtocol.DEVICE_LOCK, lockReport)
            connection.setRequestProperty("Accept", "application/json")
            if (!privacyStatus) connection.setRequestProperty(CoreCompanionHeaders.DATA_EPOCH, privacy.epoch.toString())
            if (body != null) {
                connection.setRequestProperty("Content-Type", "application/json"); connection.doOutput = true
                connection.outputStream.use { it.write(gson.toJson(body).toByteArray(Charsets.UTF_8)) }
            }
            val code = connection.responseCode
            val stream = if (code in 200..299) connection.inputStream else connection.errorStream
            val bytes = stream?.use { input ->
                val result = ByteArrayOutputStream(); val buffer = ByteArray(8192)
                while (result.size() <= responseLimit) { val count = input.read(buffer); if (count < 0) break; result.write(buffer, 0, count) }
                result.toByteArray()
            } ?: byteArrayOf()
            check(bytes.size <= responseLimit) { "Core response exceeds this phone's safe download limit." }
            val text = bytes.toString(Charsets.UTF_8)
            val responseEpoch = connection.getHeaderField(CoreCompanionHeaders.DATA_EPOCH)?.toLongOrNull()
            val privacyError = if (code !in 200..299) runCatching {
                val json = JsonParser.parseString(text).asJsonObject
                json.get("coreErased")?.asBoolean == true || json.get("coreEpochChanged")?.asBoolean == true
            }.getOrDefault(false) else false
            if (code in 200..299 || privacyError) privacy.verify(responseEpoch, privacyError)
            if (privacyStatus && code in 200..299) {
                val status = gson.fromJson(text, uk.jarvis.mobile.contracts.PrivacyStatus::class.java)
                privacy.verify(status.epoch, status.erased)
            }
            if (code !in 200..299) {
                val detail = runCatching { JsonParser.parseString(text).asJsonObject.get("error")?.asString }.getOrNull()
                val refusal = if (lockReport != null) runCatching {
                    JsonParser.parseString(text).asJsonObject.get(uk.jarvis.mobile.contracts.CoreLabProtocol.REFUSAL_FIELD)?.asString }.getOrNull() else null
                throw CoreHttpException(code, detail ?: "Core returned HTTP $code. Check your connection and credentials.", refusal)
            }
            text
        } finally { connection.disconnect() }
    }
    suspend fun <T> get(path: String, type: Class<T>): T = gson.fromJson(exchange(path, null, "GET"), type)
    suspend fun <T> list(path: String, type: Class<T>): List<T> = gson.fromJson(exchange(path, null, "GET"), TypeToken.getParameterized(List::class.java, type).type)
    suspend fun <T> send(path: String, body: Any, type: Class<T>, method: String = "POST"): T = gson.fromJson(exchange(path, body, method), type)
    suspend fun labAccess(keyguardLocked: Boolean): LabAccessView =
        gson.fromJson(exchange(uk.jarvis.mobile.contracts.CoreLabProtocol.ACCESS, null, "GET", LabRoutes.lockReport(keyguardLocked)), LabAccessView::class.java)
    suspend fun labCreateNotebook(keyguardLocked: Boolean, body: LabCreateBody): LabMutationDto =
        gson.fromJson(exchange(uk.jarvis.mobile.contracts.CoreLabProtocol.NOTEBOOKS, body, "POST", LabRoutes.lockReport(keyguardLocked)), LabMutationDto::class.java)
    suspend fun labNotebook(keyguardLocked: Boolean, id: String): LabNotebookDto =
        gson.fromJson(exchange(LabRoutes.notebook(id), null, "GET", LabRoutes.lockReport(keyguardLocked)), LabNotebookDto::class.java)
    // The source registry for a granted phone (ADR 0046). The action body carries the PIN: it is written to the pinned TLS
    // connection and nowhere else; this class never logs a request body.
    suspend fun labSources(keyguardLocked: Boolean): List<LabSourceDto> =
        gson.fromJson(exchange(uk.jarvis.mobile.contracts.CoreLabProtocol.PHONE_SOURCES, null, "GET", LabRoutes.lockReport(keyguardLocked)),
            TypeToken.getParameterized(List::class.java, LabSourceDto::class.java).type)
    suspend fun labSourceVersions(keyguardLocked: Boolean, key: String): LabSourceVersionsDto =
        gson.fromJson(exchange(LabRoutes.sourceVersions(key), null, "GET", LabRoutes.lockReport(keyguardLocked)), LabSourceVersionsDto::class.java)
    // ADR 0058: Core's public, authored explanation catalogue. Validated here before anything is shown or saved.
    suspend fun labExplanations(keyguardLocked: Boolean): List<LabExplanation> =
        gson.fromJson<List<LabExplanation>>(exchange(uk.jarvis.mobile.contracts.CoreLabProtocol.EXPLANATIONS, null, "GET", LabRoutes.lockReport(keyguardLocked)),
            TypeToken.getParameterized(List::class.java, LabExplanation::class.java).type).also { lessons ->
            require(lessons.size in 1..12 && lessons.map { it.id }.distinct().size == lessons.size)
            lessons.forEach(LabExplanation::validate)
        }
    // ADR 0054: a source's notes (read) and a new video note (create). The phone never edits or deletes a note.
    suspend fun labSourceNotes(keyguardLocked: Boolean, key: String): LabSourceNotesDto =
        gson.fromJson(exchange(LabRoutes.sourceNotes(key), null, "GET", LabRoutes.lockReport(keyguardLocked)), LabSourceNotesDto::class.java)
    suspend fun labAddVideoNote(keyguardLocked: Boolean, key: String, body: LabSourceVideoNoteBody): LabSourceNoteDto =
        gson.fromJson(exchange(LabRoutes.sourceNotes(key), body, "POST", LabRoutes.lockReport(keyguardLocked)), LabSourceNoteDto::class.java)
    suspend fun labSourceChallenge(keyguardLocked: Boolean, key: String, body: LabSourceChallengeBody): LabSourceChallengeDto =
        gson.fromJson(exchange(LabRoutes.sourceChallenge(key), body, "POST", LabRoutes.lockReport(keyguardLocked)), LabSourceChallengeDto::class.java)
    suspend fun labSourceAction(keyguardLocked: Boolean, key: String, body: LabSourceActionBody): LabSourceDto =
        gson.fromJson(exchange(LabRoutes.sourceActions(key), body, "POST", LabRoutes.lockReport(keyguardLocked)), LabSourceDto::class.java)
    // ADR 0050: a notebook's AI notes, a question about part of it (the body carries a PNG of the selection, never logged), and a
    // decision on a note.
    suspend fun labNotes(keyguardLocked: Boolean, id: String): List<LabNoteDto> =
        gson.fromJson(exchange(LabRoutes.notes(id), null, "GET", LabRoutes.lockReport(keyguardLocked)),
            TypeToken.getParameterized(List::class.java, LabNoteDto::class.java).type)
    suspend fun labAsk(keyguardLocked: Boolean, id: String, body: LabAskBody): LabAskResultDto =
        gson.fromJson(exchange(LabRoutes.ask(id), body, "POST", LabRoutes.lockReport(keyguardLocked)), LabAskResultDto::class.java)
    suspend fun labDecide(keyguardLocked: Boolean, id: String, noteId: String, body: LabNoteDecisionBody): LabNoteDecisionResultDto =
        gson.fromJson(exchange(LabRoutes.decision(id, noteId), body, "POST", LabRoutes.lockReport(keyguardLocked)), LabNoteDecisionResultDto::class.java)
    suspend fun labSaveCanvas(keyguardLocked: Boolean, id: String, body: LabSaveBody): LabMutationDto =
        gson.fromJson(exchange(LabRoutes.canvas(id), body, "PUT", LabRoutes.lockReport(keyguardLocked)), LabMutationDto::class.java)
}
