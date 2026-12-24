// Adapted from Tepi (MIT)
package id.pejuang.agentbridge.notch

import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.RectF
import android.graphics.Typeface
import android.os.Build
import android.text.TextPaint
import android.text.TextUtils
import android.util.TypedValue
import id.pejuang.agentbridge.Icon
import id.pejuang.agentbridge.Icons
import kotlin.math.max
import kotlin.math.min

// Design tokens and island drawing kit (dark tone, solid black body)
class Ui(context: Context) {
    private val res = context.resources
    fun dp(v: Float) = TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, v, res.displayMetrics)

    // Row heights are fixed, so growth stops
    fun sp(v: Float) = min(TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_SP, v, res.displayMetrics), dp(v * MAX_FONT))

    // Spacing scale
    val s4 = dp(4f)
    val s8 = dp(8f)
    val s12 = dp(12f)
    val s16 = dp(16f)
    val s20 = dp(20f)
    val s24 = dp(24f)

    // Island frame
    val edge = s16
    val pad = s16
    val panelMax = dp(380f)
    val radiusPanel = dp(24f)
    val radiusButton = dp(12f)
    val btnH = dp(36f)
    val tap = dp(44f)
    val iconS = dp(18f)

    // Tone.Dark
    val ink = Color.rgb(245, 245, 247)
    val sub = Color.argb(158, 245, 245, 247)
    val faint = Color.argb(136, 245, 245, 247)
    val fill = Color.argb(28, 255, 255, 255)
    val fillStrong = Color.argb(46, 255, 255, 255)
    val line = Color.argb(46, 255, 255, 255)

    // Island body
    val surface = Color.BLACK

    // Semibold text
    private val semi: Typeface = if (Build.VERSION.SDK_INT >= 28) Typeface.create(Typeface.DEFAULT, 600, false) else Typeface.DEFAULT_BOLD

    val title = TextPaint(Paint.ANTI_ALIAS_FLAG).apply { color = ink; textSize = sp(14f); typeface = semi }
    val body = TextPaint(Paint.ANTI_ALIAS_FLAG).apply { color = sub; textSize = sp(12f) }
    val bodyInk = TextPaint(Paint.ANTI_ALIAS_FLAG).apply { color = ink; textSize = sp(12f) }
    val small = TextPaint(Paint.ANTI_ALIAS_FLAG).apply { color = faint; textSize = sp(10f); fontFeatureSettings = "tnum" }
    val label = TextPaint(Paint.ANTI_ALIAS_FLAG).apply { color = ink; textSize = sp(12f); typeface = semi }
    val labelDark = TextPaint(Paint.ANTI_ALIAS_FLAG).apply { color = surface; textSize = sp(12f); typeface = semi }
    val compact = TextPaint(Paint.ANTI_ALIAS_FLAG).apply { color = ink; textSize = sp(12f); typeface = semi; fontFeatureSettings = "tnum" }

    val solid = Paint(Paint.ANTI_ALIAS_FLAG)
    val stroke = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.STROKE; strokeCap = Paint.Cap.ROUND }

    fun alpha(color: Int, a: Float) = Color.argb((Color.alpha(color) * a).toInt().coerceIn(0, 255), Color.red(color), Color.green(color), Color.blue(color))

    fun fill(c: Canvas, r: RectF, radius: Float, color: Int, a: Float) {
        solid.color = alpha(color, a)
        c.drawRoundRect(r, radius, radius, solid)
    }

    // Measured texts; repeat draws allocate nothing
    private class Run(val src: CharSequence, val p: TextPaint, val size: Float, val full: Float) {
        var cutAt = -1f
        var out = src
        var w = full
    }
    private val runs = arrayOfNulls<Run>(RUNS)
    private var runAt = 0

    private fun run(s: CharSequence, p: TextPaint): Run {
        for (r in runs) if (r != null && r.p === p && r.size == p.textSize && (r.src === s || r.src == s)) return r
        val made = Run(s, p, p.textSize, p.measureText(s, 0, s.length))
        runs[runAt] = made
        runAt = (runAt + 1) % RUNS
        return made
    }

    private fun fit(s: CharSequence, p: TextPaint, width: Float): Run {
        val r = run(s, p)
        if (r.full <= width) {
            r.out = r.src; r.w = r.full; r.cutAt = -1f
        } else if (r.cutAt != width) {
            r.out = TextUtils.ellipsize(s, p, max(0f, width), TextUtils.TruncateAt.END)
            r.w = p.measureText(r.out, 0, r.out.length)
            r.cutAt = width
        }
        return r
    }

    fun wide(s: CharSequence, p: TextPaint) = run(s, p).full

    // Finger-sized target around a smaller shape
    fun hit(r: RectF, x: Float, y: Float): Boolean {
        val gx = max(0f, (tap - r.width()) / 2)
        val gy = max(0f, (tap - r.height()) / 2)
        return x >= r.left - gx && x <= r.right + gx && y >= r.top - gy && y <= r.bottom + gy
    }

    fun text(c: Canvas, s: CharSequence, p: TextPaint, x: Float, baseline: Float, width: Float, a: Float) {
        val t = fit(s, p, width).out
        val base = p.alpha
        p.alpha = (base * a).toInt()
        c.drawText(t, 0, t.length, x, baseline, p)
        p.alpha = base
    }

    // Right-aligned at x
    fun textEnd(c: Canvas, s: CharSequence, p: TextPaint, x: Float, baseline: Float, a: Float) {
        val base = p.alpha
        p.alpha = (base * a).toInt()
        c.drawText(s, 0, s.length, x - wide(s, p), baseline, p)
        p.alpha = base
    }

    // Vertically centred on cy
    fun centered(c: Canvas, s: CharSequence, p: TextPaint, cx: Float, cy: Float, width: Float, a: Float) {
        val f = fit(s, p, width)
        val t = f.out
        val w = f.w
        val base = p.alpha
        p.alpha = (base * a).toInt()
        c.drawText(t, 0, t.length, cx - w / 2, cy - (p.ascent() + p.descent()) / 2, p)
        p.alpha = base
    }

    fun baseline(p: TextPaint, cy: Float) = cy - (p.ascent() + p.descent()) / 2

    fun icon(c: Canvas, i: Icon, cx: Float, cy: Float, size: Float, color: Int, a: Float) = Icons.draw(c, i, cx, cy, size, alpha(color, a))

    // Optional icon, label; primary is filled
    fun button(c: Canvas, r: RectF, text: String, a: Float, primary: Boolean = false, icon: Icon? = null) {
        fill(c, r, radiusButton, if (primary) ink else fill, a)
        val p = if (primary) labelDark else label
        val fg = if (primary) surface else ink
        if (icon == null) { centered(c, text, p, r.centerX(), r.centerY(), r.width() - s16, a); return }
        if (text.isEmpty()) { this.icon(c, icon, r.centerX(), r.centerY(), iconS, fg, a); return }
        val gap = dp(6f)
        val room = r.width() - s16 - iconS - gap
        // Short of room, words win
        if (wide(text, p) > room) { centered(c, text, p, r.centerX(), r.centerY(), r.width() - s16, a); return }
        val f = fit(text, p, room)
        val t = f.out
        val w = iconS + gap + f.w
        val x = r.centerX() - w / 2
        this.icon(c, icon, x + iconS / 2, r.centerY(), iconS, fg, a)
        val base = p.alpha
        p.alpha = (255 * a).toInt()
        c.drawText(t, 0, t.length, x + iconS + gap, baseline(p, r.centerY()), p)
        p.alpha = base
    }

    fun dot(c: Canvas, cx: Float, cy: Float, r: Float, color: Int, a: Float) {
        solid.color = alpha(color, a)
        c.drawCircle(cx, cy, r, solid)
    }

    companion object {
        const val MAX_FONT = 1.3f
        private const val RUNS = 64
    }
}
