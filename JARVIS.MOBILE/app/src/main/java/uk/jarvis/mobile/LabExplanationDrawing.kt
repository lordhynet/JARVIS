package uk.jarvis.mobile

import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.text.Layout
import android.text.StaticLayout
import android.text.TextPaint

/** The exact same bounded vector drawing is used for the interactive canvas and MP4 frames. No WebView/code/remote assets. */
internal object LabExplanationDrawing {
    fun draw(canvas: Canvas, width: Int, height: Int, lesson: LabExplanation, index: Int, progress: Float, reducedMotion: Boolean) {
        val save = canvas.save()
        try {
            canvas.scale(width / 640f, height / 360f)
            canvas.drawColor(Color.rgb(14, 24, 32))
            val scene = lesson.scenes[index]
            text(canvas, "${index + 1}/${lesson.scenes.size} · ${if (scene.analogy) "EVERYDAY EXAMPLE" else "TECHNICAL FLOW"}", 22f, 15f, 596, 13f, Color.CYAN)
            text(canvas, scene.heading, 22f, 42f, 596, 23f, Color.WHITE)
            val paint = Paint(Paint.ANTI_ALIAS_FLAG)
            val xs = floatArrayOf(112f, 320f, 528f)
            paint.color = Color.rgb(91, 122, 133); paint.strokeWidth = 3f
            val start = xs[scene.from]; val end = xs[scene.to]
            canvas.drawLine(start, 146f, end, 146f, paint)
            val direction = if (end > start) 1 else -1
            val tip = end - direction * 78f
            canvas.drawLine(tip, 146f, tip - direction * 10f, 139f, paint)
            canvas.drawLine(tip, 146f, tip - direction * 10f, 153f, paint)
            for (i in 0..2) {
                paint.color = Color.rgb(30, 51, 62)
                canvas.drawRoundRect(xs[i] - 74, 105f, xs[i] + 74, 186f, 12f, 12f, paint)
                text(canvas, scene.nodes[i], xs[i] - 65, 123f, 130, 16f, Color.WHITE)
            }
            paint.color = Color.rgb(115, 235, 193)
            val p = if (reducedMotion) 1f else progress.coerceIn(0f, 1f)
            canvas.drawCircle(start + (end - start) * p, 200f, 7f, paint)
            text(canvas, scene.caption, 22f, 222f, 596, 17f, Color.WHITE)
            text(canvas, "Illustrative worked example · assisted · not a measured simulation", 22f, 332f, 596, 12f, Color.LTGRAY)
        } finally { canvas.restoreToCount(save) }
    }

    private fun text(canvas: Canvas, value: String, x: Float, y: Float, width: Int, size: Float, color: Int) {
        val paint = TextPaint(Paint.ANTI_ALIAS_FLAG).apply { textSize = size; this.color = color }
        val layout = StaticLayout.Builder.obtain(value, 0, value.length, paint, width)
            .setAlignment(Layout.Alignment.ALIGN_NORMAL).setIncludePad(false).build()
        val save = canvas.save()
        canvas.translate(x, y); layout.draw(canvas); canvas.restoreToCount(save)
    }
}
