package uk.jarvis.mobile

import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Path
import java.io.ByteArrayOutputStream

/**
 * ADR 0050 §2 and ADR 0051: the image sent with a question. Only the selected owner strokes, drawn dark on white and scaled to fit
 * within 1,024 pixels on the longer side ([LabNotesPolicy.imageSize]). Nothing else of the notebook is drawn. The PNG lives in
 * memory for the request only and is never written to disk.
 */
internal object LabSelectionImage {
    private const val PADDING = 8f

    fun png(strokes: List<InkStroke>, box: InkBox): ByteArray {
        val (scale, width, height) = LabNotesPolicy.imageSize(box, PADDING)
        val bitmap = Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888)
        try {
            val canvas = Canvas(bitmap)
            canvas.drawColor(android.graphics.Color.WHITE)
            val paint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
                color = android.graphics.Color.rgb(20, 24, 28); style = Paint.Style.STROKE; strokeCap = Paint.Cap.ROUND; strokeJoin = Paint.Join.ROUND
            }
            for (stroke in strokes) {
                if (stroke.points.isEmpty()) continue
                paint.strokeWidth = maxOf(1f, stroke.widthDp * scale)
                fun x(v: Float) = (v - box.left + PADDING) * scale
                fun y(v: Float) = (v - box.top + PADDING) * scale
                val first = stroke.points.first()
                if (stroke.points.size == 1) { canvas.drawPoint(x(first.x), y(first.y), paint); continue }
                val path = Path().apply { moveTo(x(first.x), y(first.y)); stroke.points.drop(1).forEach { lineTo(x(it.x), y(it.y)) } }
                canvas.drawPath(path, paint)
            }
            return ByteArrayOutputStream().use { out -> bitmap.compress(Bitmap.CompressFormat.PNG, 100, out); out.toByteArray() }
        } finally { bitmap.recycle() }
    }
}
