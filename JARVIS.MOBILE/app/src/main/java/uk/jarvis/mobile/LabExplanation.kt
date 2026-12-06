package uk.jarvis.mobile

import kotlin.math.ceil

/** Bounded plain-text storyboards from Core. Worked examples, never executable graphics or mastery evidence. */
data class LabExplanation(
    val id: String, val version: Int, val title: String, val concept: String, val analogyLimit: String,
    val scenes: List<LabExplanationScene>, val kind: String = "authored-public"
) {
    fun validate() {
        require(kind == "authored-public") { "Private generated lessons cannot use the public lesson cache." }
        require(id.matches(Regex("[a-z][a-z0-9-]{0,63}")) && version > 0)
        require(title.length in 1..100 && concept.length in 1..100 && analogyLimit.length in 1..600)
        require(scenes.size in 2..12)
        scenes.forEach { scene ->
            require(scene.heading.length in 1..100 && scene.caption.length in 1..260 && scene.narration.length in 1..600)
            require(scene.nodes.size == 3 && scene.nodes.all { it.length in 1..32 })
            require(scene.from in 0..2 && scene.to in 0..2 && scene.from != scene.to && scene.seconds in 3..20)
            require(scene.predict == null || scene.predict.length in 1..300)
        }
        require(scenes.sumOf { it.seconds } <= 180)
    }
}

data class LabExplanationScene(
    val heading: String, val caption: String, val narration: String, val nodes: List<String>,
    val from: Int, val to: Int, val seconds: Int, val analogy: Boolean, val predict: String? = null
)

/** A single timeline shared by the player and exporter. Prediction prompts pause the player before moving on. */
internal object LabExplanationTimeline {
    const val FPS = 10
    const val WIDTH = 640
    const val HEIGHT = 360
    fun frameCount(seconds: Double): Int {
        require(seconds.isFinite() && seconds > 0 && seconds <= 180)
        return ceil(seconds * FPS).toInt()
    }
    fun progress(frame: Int, count: Int): Float {
        require(count > 0 && frame in 0 until count)
        return if (count == 1) 1f else frame.toFloat() / (count - 1)
    }
    fun narrationAvailable(voiceActive: Boolean, wakeListening: Boolean, recording: Boolean): Boolean =
        !voiceActive && !wakeListening && !recording
}

/** What the Lab's Explanations section shows: Core's lessons (or, offline, the saved public ones) and why, when not fresh. */
data class LabExplanationsView(val lessons: List<LabExplanation> = emptyList(), val notice: String = "") {
    companion object {
        const val OFFLINE = "Offline: saved public worked examples only. Private Lab content still needs current Core access."
        const val NOT_REFRESHED = "Core's examples could not be refreshed. Only previously saved public examples are shown."

        /** LEP-M1: whether a failed read is a loss of authority, the same rule every other Lab section uses. */
        fun authorityLoss(error: Exception, revoked: Boolean): Boolean = revoked || LabModePolicy.knownGrantLoss(error) ||
            error is CoreHttpException && error.status == 403 && error.labRefusal == uk.jarvis.mobile.contracts.CoreLabProtocol.REFUSAL_LOCKED
    }
}
