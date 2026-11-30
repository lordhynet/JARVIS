package uk.jarvis.mobile

import android.content.Context
import android.util.AtomicFile
import com.google.gson.Gson
import com.google.gson.reflect.TypeToken
import java.io.File

/** One bounded cache of Core's public authored catalogue, NOT private generated lessons or a session/history store.
 * No notebook input, owner answers, recording or identifiers are ever written here. Private lessons need a separate
 * reviewed extension of existing notebook persistence; they must never be passed to this cache. Excluded from backups. */
internal class LabExplanationCache(context: Context) {
    private val file = AtomicFile(File(context.noBackupFilesDir, "lab-public-explanations.json"))
    private var generation = 0L
    @Synchronized fun generation(): Long = generation
    @Synchronized fun save(lessons: List<LabExplanation>, expectedGeneration: Long) {
        check(generation == expectedGeneration) { "Lab access changed before the examples could be saved." }
        require(lessons.size in 1..12); lessons.forEach(LabExplanation::validate)
        val bytes = Gson().toJson(lessons).toByteArray(Charsets.UTF_8)
        require(bytes.size <= 65_536)
        val output = file.startWrite()
        try { output.write(bytes); file.finishWrite(output) }
        catch (error: Exception) { file.failWrite(output); throw error }
    }
    @Synchronized fun read(): List<LabExplanation> = runCatching {
        require(file.baseFile.length() in 1..65_536)
        Gson().fromJson<List<LabExplanation>>(file.openRead().bufferedReader().use { it.readText() },
            TypeToken.getParameterized(List::class.java, LabExplanation::class.java).type).also { lessons ->
            require(lessons.size in 1..12); lessons.forEach(LabExplanation::validate)
        }
    }.getOrDefault(emptyList())
    @Synchronized fun clear() { generation++; file.delete() }
}
