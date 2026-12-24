// Adapted from Tepi (MIT)
package id.pejuang.agentbridge.notch

import android.content.Context
import android.content.Intent
import android.graphics.Canvas
import android.graphics.RectF
import android.text.Layout
import android.text.StaticLayout
import android.text.TextPaint
import android.text.TextUtils
import kotlin.math.min

// What scenes may ask of the island
interface Host {
    val ui: Ui
    val ctx: Context

    // Tallest panel content that fits
    val room: Float
    fun refresh()
    fun open(i: Intent)
    fun haptic()

    // Own words typed right on the island; null when cancelled
    fun input(hint: String, initial: String, done: (String?) -> Unit)

    // The agent panel: opened from the idle or working pill, closed again
    fun expand() {}
    fun collapse() {}
}

// What the panel's Control page may change on the notch itself
interface Controls {
    val eyes: Boolean
    val moved: Boolean
    fun eyes(on: Boolean)
    fun hideHour()
    fun home()
}

// One thing the island can show
abstract class Scene(protected val host: Host) {
    protected val ui get() = host.ui

    abstract val id: String
    open val priority = 0

    // Shown without being opened
    abstract fun live(): Boolean

    // Auto-opened card instead of compact
    open fun card() = false

    // Pulled up: becomes its own compact pill instead of leaving
    open fun shrinks() = false

    // Compact pill that a pull down opens into its card
    open fun grows() = false
    open fun grow() {}

    // Swipe up on the compact pill puts it away
    open fun dismissable() = false

    // Compact: zones beside the camera
    open fun wing() = 0f
    abstract fun drawCompact(c: Canvas, left: RectF, right: RectF, a: Float)

    // Widest this panel wants to be
    open fun panelWidth(max: Float) = min(max, ui.dp(NARROW_DP))
    abstract fun panelHeight(w: Float): Float
    abstract fun drawPanel(c: Canvas, r: RectF, a: Float)

    // True when handled
    open fun tap(x: Float, y: Float) = false
    open fun tapCompact() = false

    // A finger landed on the island
    open fun touched() {}

    open fun dismiss() {}

    // How often it changes while shown
    open fun pace(panel: Boolean) = Pace.Still

    // Rest between frames at Pace.Frame
    open val gapMs get() = 16L

    open fun describe() = ""

    companion object {
        // Two-line cards look empty beyond this
        const val NARROW_DP = 420f
    }
}

// Tap targets laid while drawing, boxes reused
class Taps {
    private class Spot {
        val box = RectF()
        var id = 0
    }
    private val spots = ArrayList<Spot>()
    private var n = 0

    fun clear() { n = 0 }

    fun add(id: Int, l: Float, t: Float, r: Float, b: Float): RectF {
        if (n == spots.size) spots.add(Spot())
        val s = spots[n++]
        s.id = id
        s.box.set(l, t, r, b)
        return s.box
    }

    // One of several equal buttons
    fun slot(ui: Ui, id: Int, r: RectF, y: Float, i: Int, of: Int): RectF {
        val w = (r.width() - ui.s8 * (of - 1)) / of
        val x = r.left + i * (w + ui.s8)
        return add(id, x, y, x + w, y + ui.btnH)
    }

    // Exact box first, widened ones second
    fun at(ui: Ui, x: Float, y: Float): Int {
        for (i in 0 until n) if (spots[i].box.contains(x, y)) return spots[i].id
        for (i in 0 until n) if (ui.hit(spots[i].box, x, y)) return spots[i].id
        return NONE
    }

    companion object {
        const val NONE = -1
    }
}

// Wrapped text, laid out when it changes
class Block(private val max: Int) {
    private var made: StaticLayout? = null
    private var text: CharSequence = ""
    private var paint: TextPaint? = null
    private var width = 0
    private var size = 0f

    fun of(s: CharSequence, p: TextPaint, w: Int): StaticLayout {
        val at = w.coerceAtLeast(1)
        made?.let { if (paint === p && width == at && size == p.textSize && text == s) return it }
        text = s
        paint = p
        width = at
        size = p.textSize
        return StaticLayout.Builder.obtain(s, 0, s.length, p, at)
            .setAlignment(Layout.Alignment.ALIGN_NORMAL)
            .setIncludePad(false)
            .setMaxLines(max)
            .setEllipsize(TextUtils.TruncateAt.END)
            .build().also { made = it }
    }
}

// Shared paint, so its alpha returns
fun StaticLayout.drawAt(c: Canvas, x: Float, y: Float, a: Float) {
    val p = paint
    val base = p.alpha
    p.alpha = (base * a).toInt()
    c.save()
    c.translate(x, y)
    draw(c)
    c.restore()
    p.alpha = base
}
