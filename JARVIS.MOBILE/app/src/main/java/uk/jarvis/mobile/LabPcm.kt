package uk.jarvis.mobile

import java.nio.ByteBuffer
import java.nio.ByteOrder

/** Only bounded PCM WAV from the local Android speech engine. Reject compressed/unsupported formats, never guess. */
internal data class LabPcm(val rate: Int, val mono: ByteArray) {
    companion object {
        fun read(bytes: ByteArray): LabPcm {
            require(bytes.size in 44..4_000_000) { "Speech output is missing or too large." }
            val b = ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN)
            fun tag(at: Int) = String(bytes, at, 4, Charsets.US_ASCII)
            require(tag(0) == "RIFF" && tag(8) == "WAVE") { "This speech engine did not produce a supported WAV file." }
            var at = 12; var channels = 0; var rate = 0; var data: ByteArray? = null
            while (at <= bytes.size - 8) {
                val length = b.getInt(at + 4)
                require(length >= 0 && length <= bytes.size - at - 8)
                val start = at + 8
                when (tag(at)) {
                    "fmt " -> {
                        require(length >= 16 && b.getShort(start).toInt() == 1 && b.getShort(start + 14).toInt() == 16) {
                            "This speech engine needs 16-bit PCM output for video export."
                        }
                        channels = b.getShort(start + 2).toInt(); rate = b.getInt(start + 4)
                        require(channels in 1..2 && rate in 8_000..48_000)
                    }
                    "data" -> { require(data == null); data = bytes.copyOfRange(start, start + length) }
                }
                at = start + length + (length and 1)
            }
            val pcm = requireNotNull(data)
            require(channels in 1..2 && rate > 0 && pcm.isNotEmpty() && pcm.size % (channels * 2) == 0)
            if (channels == 1) return LabPcm(rate, pcm)
            val input = ByteBuffer.wrap(pcm).order(ByteOrder.LITTLE_ENDIAN)
            val output = ByteBuffer.allocate(pcm.size / 2).order(ByteOrder.LITTLE_ENDIAN)
            while (input.remaining() >= 4) output.putShort(((input.short.toInt() + input.short.toInt()) / 2).toShort())
            return LabPcm(rate, output.array())
        }
    }
}
