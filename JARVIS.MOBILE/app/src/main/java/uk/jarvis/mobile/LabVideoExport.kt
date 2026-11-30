package uk.jarvis.mobile

import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.media.Image
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaExtractor
import android.media.MediaFormat
import android.media.MediaMuxer
import android.os.SystemClock
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import java.io.ByteArrayOutputStream
import java.io.File
import java.nio.ByteBuffer
import kotlin.math.max
import kotlin.math.roundToInt

/** Local, bounded MP4 export. Only validated scenes, no arbitrary code, server renderer, screen capture or paid provider.
 * Caller owns the unique temporary directory and publishes only after this function completes successfully. */
internal object LabVideoExport {
    suspend fun render(context: Context, lesson: LabExplanation, narrated: Boolean, reducedMotion: Boolean, directory: File,
        progress: (String) -> Unit): File = withTimeout(240_000) {
        lesson.validate()
        val speech = if (narrated) lesson.scenes.mapIndexed { index, scene ->
            progress("Preparing narration ${index + 1}/${lesson.scenes.size}…")
            synthesizeLabNarration(context, scene.narration, File(directory, "speech-$index.wav"))
        } else emptyList()
        withContext(Dispatchers.Default) {
            val rate = speech.firstOrNull()?.rate ?: 24_000
            check(speech.all { it.rate == rate }) { "The local voice changed audio format during export." }
            val frames = lesson.scenes.mapIndexed { i, scene ->
                val duration = speech.getOrNull(i)?.let { it.mono.size.toDouble() / (rate * 2) + 0.5 } ?: 0.0
                LabExplanationTimeline.frameCount(max(scene.seconds.toDouble(), duration))
            }
            check(frames.sum() <= 180 * LabExplanationTimeline.FPS) { "The narrated lesson is too long for one export." }
            val video = File(directory, "video.mp4")
            encodeVideo(lesson, frames, reducedMotion, video, progress)
            if (!narrated) return@withContext video
            val pcm = ByteArrayOutputStream()
            frames.forEachIndexed { i, count ->
                val size = (count.toLong() * rate / LabExplanationTimeline.FPS * 2).toInt()
                pcm.write(speech[i].mono)
                check(size >= speech[i].mono.size)
                pcm.write(ByteArray(size - speech[i].mono.size))
            }
            val audio = File(directory, "audio.mp4")
            encodeAudio(pcm.toByteArray(), rate, audio)
            File(directory, "lesson.mp4").also { combine(video, audio, it) }
        }
    }

    private suspend fun encodeVideo(lesson: LabExplanation, frames: List<Int>, reducedMotion: Boolean, file: File,
        progress: (String) -> Unit) {
        val width = LabExplanationTimeline.WIDTH; val height = LabExplanationTimeline.HEIGHT
        val format = MediaFormat.createVideoFormat("video/avc", width, height).apply {
            setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatYUV420Flexible)
            setInteger(MediaFormat.KEY_BIT_RATE, 900_000); setInteger(MediaFormat.KEY_FRAME_RATE, LabExplanationTimeline.FPS)
            setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1)
        }
        val bitmap = Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888)
        try {
            encoding(format, file) { codec, sink ->
                var frameNumber = 0
                frames.forEachIndexed { scene, count ->
                    progress("Drawing scene ${scene + 1}/${frames.size}…")
                    repeat(count) { frame ->
                        currentCoroutineContext().ensureActive()
                        LabExplanationDrawing.draw(Canvas(bitmap), width, height, lesson, scene,
                            LabExplanationTimeline.progress(frame, count), reducedMotion)
                        val index = input(codec, sink)
                        val image = codec.getInputImage(index) ?: error("This device's video encoder does not support local diagram export.")
                        image.use { fillYuv(it, bitmap) }
                        codec.queueInputBuffer(index, 0, width * height * 3 / 2,
                            frameNumber.toLong() * 1_000_000 / LabExplanationTimeline.FPS, 0)
                        frameNumber++
                        sink.drain()
                    }
                }
                val index = input(codec, sink)
                codec.queueInputBuffer(index, 0, 0, frameNumber.toLong() * 1_000_000 / LabExplanationTimeline.FPS, MediaCodec.BUFFER_FLAG_END_OF_STREAM)
                sink.drain(end = true)
            }
        } finally { bitmap.recycle() }
    }

    private suspend fun encodeAudio(pcm: ByteArray, rate: Int, file: File) {
        val format = MediaFormat.createAudioFormat("audio/mp4a-latm", rate, 1).apply {
            setInteger(MediaFormat.KEY_AAC_PROFILE, MediaCodecInfo.CodecProfileLevel.AACObjectLC)
            setInteger(MediaFormat.KEY_BIT_RATE, 64_000)
        }
        encoding(format, file) { codec, sink ->
            var offset = 0
            while (offset < pcm.size) {
                val index = input(codec, sink)
                val buffer = requireNotNull(codec.getInputBuffer(index)).apply { clear() }
                val count = minOf(buffer.remaining() and -2, pcm.size - offset)
                check(count > 0)
                buffer.put(pcm, offset, count)
                codec.queueInputBuffer(index, 0, count, offset.toLong() / 2 * 1_000_000 / rate, 0)
                offset += count; sink.drain()
            }
            val index = input(codec, sink)
            codec.queueInputBuffer(index, 0, 0, offset.toLong() / 2 * 1_000_000 / rate, MediaCodec.BUFFER_FLAG_END_OF_STREAM)
            sink.drain(end = true)
        }
    }

    private suspend fun encoding(format: MediaFormat, file: File, action: suspend (MediaCodec, Sink) -> Unit) {
        val codec = MediaCodec.createEncoderByType(requireNotNull(format.getString(MediaFormat.KEY_MIME)))
        var started = false
        try {
            codec.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE); codec.start(); started = true
            val muxer = MediaMuxer(file.absolutePath, MediaMuxer.OutputFormat.MUXER_OUTPUT_MPEG_4)
            val sink = Sink(codec, muxer)
            try { action(codec, sink); check(sink.complete) { "The video encoder stopped before completing the file." } }
            finally { try { if (sink.started) muxer.stop() } finally { muxer.release() } }
        } finally { try { if (started) codec.stop() } finally { codec.release() } }
    }

    private suspend fun input(codec: MediaCodec, sink: Sink): Int {
        val deadline = SystemClock.elapsedRealtime() + 15_000
        while (true) {
            currentCoroutineContext().ensureActive()
            val index = codec.dequeueInputBuffer(10_000)
            if (index >= 0) return index
            sink.drain()
            check(SystemClock.elapsedRealtime() < deadline) { "The device's encoder stopped responding." }
        }
    }

    private class Sink(val codec: MediaCodec, val muxer: MediaMuxer) {
        var started = false; private set
        var complete = false; private set
        private var track = -1
        suspend fun drain(end: Boolean = false) {
            var deadline = SystemClock.elapsedRealtime() + 15_000
            val info = MediaCodec.BufferInfo()
            while (!complete) {
                currentCoroutineContext().ensureActive()
                val index = codec.dequeueOutputBuffer(info, if (end) 10_000 else 0)
                when {
                    index == MediaCodec.INFO_TRY_AGAIN_LATER -> {
                        if (!end) return
                        check(SystemClock.elapsedRealtime() < deadline) { "The device's encoder did not finish." }
                    }
                    index == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED -> {
                        check(!started); track = muxer.addTrack(codec.outputFormat); muxer.start(); started = true
                    }
                    index >= 0 -> {
                        try {
                            if (info.size > 0 && info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG == 0) {
                                check(started)
                                val buffer = requireNotNull(codec.getOutputBuffer(index))
                                buffer.position(info.offset); buffer.limit(info.offset + info.size)
                                muxer.writeSampleData(track, buffer, info)
                            }
                            if (info.flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM != 0) complete = true
                        } finally { codec.releaseOutputBuffer(index, false) }
                        deadline = SystemClock.elapsedRealtime() + 15_000
                    }
                }
            }
        }
    }

    private fun fillYuv(image: Image, bitmap: Bitmap) {
        val pixels = IntArray(bitmap.width * bitmap.height)
        bitmap.getPixels(pixels, 0, bitmap.width, 0, 0, bitmap.width, bitmap.height)
        val y = image.planes[0]; val u = image.planes[1]; val v = image.planes[2]
        fun write(plane: Image.Plane, x: Int, row: Int, value: Double) {
            plane.buffer.put(plane.buffer.position() + row * plane.rowStride + x * plane.pixelStride,
                value.roundToInt().coerceIn(0, 255).toByte())
        }
        for (row in 0 until bitmap.height) for (x in 0 until bitmap.width) {
            val pixel = pixels[row * bitmap.width + x]
            val r = (pixel shr 16) and 255; val g = (pixel shr 8) and 255; val b = pixel and 255
            write(y, x, row, 16 + 0.257 * r + 0.504 * g + 0.098 * b)
            if (row % 2 == 0 && x % 2 == 0) {
                write(u, x / 2, row / 2, 128 - 0.148 * r - 0.291 * g + 0.439 * b)
                write(v, x / 2, row / 2, 128 + 0.439 * r - 0.368 * g - 0.071 * b)
            }
        }
    }

    private suspend fun combine(video: File, audio: File, result: File) {
        val muxer = MediaMuxer(result.absolutePath, MediaMuxer.OutputFormat.MUXER_OUTPUT_MPEG_4)
        val inputs = mutableListOf<MediaExtractor>(); var started = false
        try {
            val tracks = listOf(video, audio).map { file ->
                val extractor = MediaExtractor().also { inputs.add(it); it.setDataSource(file.absolutePath) }
                check(extractor.trackCount == 1); extractor.selectTrack(0)
                muxer.addTrack(extractor.getTrackFormat(0))
            }
            muxer.start(); started = true
            val buffer = ByteBuffer.allocate(2_000_000)
            val info = MediaCodec.BufferInfo()
            inputs.forEachIndexed { i, extractor ->
                while (true) {
                    currentCoroutineContext().ensureActive(); buffer.clear()
                    val size = extractor.readSampleData(buffer, 0)
                    if (size < 0) break
                    check(size <= buffer.capacity())
                    check(extractor.sampleFlags and (MediaExtractor.SAMPLE_FLAG_ENCRYPTED or MediaExtractor.SAMPLE_FLAG_PARTIAL_FRAME) == 0)
                    val flags = if (extractor.sampleFlags and MediaExtractor.SAMPLE_FLAG_SYNC != 0) MediaCodec.BUFFER_FLAG_KEY_FRAME else 0
                    info.set(0, size, extractor.sampleTime, flags)
                    muxer.writeSampleData(tracks[i], buffer, info)
                    extractor.advance()
                }
            }
        } finally {
            inputs.forEach { it.release() }
            try { if (started) muxer.stop() } finally { muxer.release() }
        }
    }
}
