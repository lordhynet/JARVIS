package uk.jarvis.mobile

import org.junit.Assert.*
import org.junit.Test
import java.nio.ByteBuffer
import java.nio.ByteOrder

class LabExplanationTest {
    private fun scene() = LabExplanationScene("Step", "Caption", "Narration", listOf("A", "B", "C"), 0, 1, 5, true)
    private fun lesson() = LabExplanation("example", 1, "Example", "concept", "An analogy has limits", listOf(scene(), scene()))

    @Test fun invalid_scene_routes_limits_and_future_payloads_are_refused_before_rendering() {
        lesson().validate()
        val invalid = listOf(
            lesson().copy(version = 0), lesson().copy(kind = "private-generated"), lesson().copy(scenes = emptyList()),
            lesson().copy(scenes = listOf(scene().copy(to = 3), scene())),
            lesson().copy(scenes = listOf(scene().copy(to = 0), scene())),
            lesson().copy(scenes = listOf(scene().copy(nodes = listOf("A")), scene())),
            lesson().copy(scenes = listOf(scene().copy(seconds = 200), scene())),
            lesson().copy(scenes = List(12) { scene().copy(seconds = 20) })
        )
        invalid.forEach { assertThrows(IllegalArgumentException::class.java) { it.validate() } }
    }

    @Test fun export_and_player_have_matching_start_and_end_frames_without_division_by_zero() {
        assertEquals(50, LabExplanationTimeline.frameCount(5.0))
        assertEquals(51, LabExplanationTimeline.frameCount(5.01))
        assertEquals(0f, LabExplanationTimeline.progress(0, 50))
        assertEquals(1f, LabExplanationTimeline.progress(49, 50))
        assertEquals(1f, LabExplanationTimeline.progress(0, 1))
        assertThrows(IllegalArgumentException::class.java) { LabExplanationTimeline.frameCount(Double.NaN) }
        assertThrows(IllegalArgumentException::class.java) { LabExplanationTimeline.frameCount(181.0) }
    }

    @Test fun local_narration_yields_to_each_existing_audio_activity() {
        assertTrue(LabExplanationTimeline.narrationAvailable(false, false, false))
        assertFalse(LabExplanationTimeline.narrationAvailable(true, false, false))
        assertFalse(LabExplanationTimeline.narrationAvailable(false, true, false))
        assertFalse(LabExplanationTimeline.narrationAvailable(false, false, true))
    }

    private fun wav(channels: Int, samples: ShortArray): ByteArray {
        val b = ByteBuffer.allocate(44 + samples.size * 2).order(ByteOrder.LITTLE_ENDIAN)
        b.put("RIFF".toByteArray()); b.putInt(b.capacity() - 8); b.put("WAVEfmt ".toByteArray())
        b.putInt(16); b.putShort(1); b.putShort(channels.toShort()); b.putInt(24_000)
        b.putInt(24_000 * channels * 2); b.putShort((channels * 2).toShort()); b.putShort(16)
        b.put("data".toByteArray()); b.putInt(samples.size * 2); samples.forEach { b.putShort(it) }
        return b.array()
    }

    @Test fun wav_reader_downmixes_stereo_and_rejects_truncation_compression_and_unaligned_samples() {
        val parsed = LabPcm.read(wav(2, shortArrayOf(1000, 3000, -3000, -1000)))
        assertEquals(24_000, parsed.rate)
        val samples = ByteBuffer.wrap(parsed.mono).order(ByteOrder.LITTLE_ENDIAN)
        assertEquals(2000.toShort(), samples.short); assertEquals((-2000).toShort(), samples.short)
        val valid = wav(1, shortArrayOf(7, 8))
        assertArrayEquals(byteArrayOf(7, 0, 8, 0), LabPcm.read(valid).mono)
        assertThrows(IllegalArgumentException::class.java) { LabPcm.read(valid.copyOf(45)) }
        val compressed = valid.clone(); compressed[20] = 3
        assertThrows(IllegalArgumentException::class.java) { LabPcm.read(compressed) }
        assertThrows(IllegalArgumentException::class.java) { LabPcm.read(wav(2, shortArrayOf(1))) }
    }
}
