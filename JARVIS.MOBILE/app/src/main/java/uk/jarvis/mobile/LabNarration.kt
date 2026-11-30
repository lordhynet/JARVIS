package uk.jarvis.mobile

import android.content.Context
import android.speech.tts.TextToSpeech
import android.speech.tts.UtteranceProgressListener
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import java.io.File
import java.util.UUID

/** Synthesis to a temporary file only: no microphone, cloud speech fallback, playback or audio ownership request. */
internal suspend fun synthesizeLabNarration(context: Context, text: String, file: File): LabPcm = withContext(Dispatchers.Main.immediate) {
    val initialized = CompletableDeferred<Int>()
    val speech = TextToSpeech(context) { initialized.complete(it) }
    try {
        withTimeout(30_000) {
            check(initialized.await() == TextToSpeech.SUCCESS) { "Local narration could not start. Try caption-only export." }
            val voice = offlineEnglishVoice(speech) ?: error("No installed offline English voice. Choose caption-only export or install a voice in Android settings.")
            check(speech.setVoice(voice) == TextToSpeech.SUCCESS)
            val id = UUID.randomUUID().toString()
            val done = CompletableDeferred<Boolean>()
            speech.setOnUtteranceProgressListener(object : UtteranceProgressListener() {
                override fun onStart(utteranceId: String) = Unit
                override fun onDone(utteranceId: String) { if (utteranceId == id) done.complete(true) }
                @Deprecated("Legacy engine callback")
                override fun onError(utteranceId: String) { if (utteranceId == id) done.complete(false) }
                override fun onError(utteranceId: String, errorCode: Int) { if (utteranceId == id) done.complete(false) }
                override fun onStop(utteranceId: String, interrupted: Boolean) { if (utteranceId == id) done.complete(false) }
            })
            check(speech.synthesizeToFile(text, null, file, id) == TextToSpeech.SUCCESS && done.await()) { "Local narration failed. No paid fallback was used." }
            withContext(Dispatchers.IO) {
                check(file.length() in 44..4_000_000) { "Local narration exceeded the safe export limit." }
                LabPcm.read(file.readBytes())
            }
        }
    } finally { speech.stop(); speech.shutdown(); file.delete() }
}
