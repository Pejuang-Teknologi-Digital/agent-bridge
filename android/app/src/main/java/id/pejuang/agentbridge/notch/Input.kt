// Adapted from Tepi (MIT)
package id.pejuang.agentbridge.notch

import android.animation.LayoutTransition
import android.annotation.SuppressLint
import android.annotation.TargetApi
import android.content.Context
import android.graphics.PixelFormat
import android.graphics.Rect
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.os.Build
import android.os.SystemClock
import android.text.InputType
import android.util.TypedValue
import android.view.Gravity
import android.view.KeyEvent
import android.view.View
import android.view.ViewGroup
import android.view.WindowManager
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputMethodManager
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.TextView
import android.window.OnBackInvokedCallback
import android.window.OnBackInvokedDispatcher
import id.pejuang.agentbridge.R
import kotlin.math.max

// Focusable card under the island for typing
@SuppressLint("ViewConstructor")
class Input(context: Context, private val ui: Ui, private val grown: (Int) -> Unit) : LinearLayout(context) {
    private val wm = context.getSystemService(WindowManager::class.java)
    private var shown = false
    private var up = false
    private var wide = 0
    private var at = 0
    private val cut = Rect()
    private var done: ((String?) -> Unit)? = null
    private var back: Back? = null
    // Unsent text waits for the same question
    private var draft = ""
    private var about = ""
    private var leftAt = 0L

    private val hint = TextView(context)
    private val field = EditText(context)
    private val cancel: TextView
    private val send: TextView

    init {
        orientation = VERTICAL
        // New lines open with the body
        layoutTransition = LayoutTransition().apply {
            enableTransitionType(LayoutTransition.CHANGING)
            setDuration(LayoutTransition.CHANGING, 200)
        }
        val p = ui.s16.toInt()
        hint.setTextSize(TypedValue.COMPLEX_UNIT_PX, ui.sp(12f))
        addView(hint)
        field.setTextSize(TypedValue.COMPLEX_UNIT_PX, ui.sp(14f))
        field.setPadding(p, ui.s12.toInt(), p, ui.s12.toInt())
        field.inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_CAP_SENTENCES or InputType.TYPE_TEXT_FLAG_MULTI_LINE
        field.maxLines = 4
        field.imeOptions = EditorInfo.IME_ACTION_SEND
        field.setOnEditorActionListener { _, id, _ -> if (id == EditorInfo.IME_ACTION_SEND) { finish(true); true } else false }
        addView(field, LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply { topMargin = ui.s8.toInt() })
        val row = LinearLayout(context).apply { orientation = HORIZONTAL; gravity = Gravity.END }
        cancel = button(context.getString(R.string.cancel)) { field.text.clear(); finish(false) }
        send = button(context.getString(R.string.ask_send)) { finish(true) }
        row.addView(cancel)
        row.addView(send, LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply { marginStart = ui.s8.toInt() })
        addView(row, LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply { topMargin = ui.s12.toInt() })
        paint()
    }

    private fun button(label: String, onClick: () -> Unit) = TextView(context).apply {
        text = label
        setTextSize(TypedValue.COMPLEX_UNIT_PX, ui.sp(13f))
        typeface = Typeface.DEFAULT_BOLD
        gravity = Gravity.CENTER
        minHeight = ui.dp(44f).toInt()
        minWidth = ui.dp(72f).toInt()
        setPadding(ui.s16.toInt(), 0, ui.s16.toInt(), 0)
        isFocusable = true
        setOnClickListener { onClick() }
    }

    private fun paint() {
        hint.setTextColor(ui.sub)
        field.setTextColor(ui.ink)
        field.setHintTextColor(ui.faint)
        field.background = GradientDrawable().apply { setColor(ui.fill); cornerRadius = ui.radiusButton }
        cancel.setTextColor(ui.ink)
        cancel.background = GradientDrawable().apply { setColor(ui.fill); cornerRadius = ui.radiusButton }
        send.setTextColor(ui.surface)
        send.background = GradientDrawable().apply { setColor(ui.ink); cornerRadius = ui.radiusButton }
    }

    // Height it needs, before it shows
    fun fill(hintText: String, initial: String, width: Int): Int {
        val fresh = SystemClock.elapsedRealtime() - leftAt < DRAFT_MS
        hint.text = hintText
        field.setText(if (initial.isEmpty() && fresh && about == hintText) draft else initial)
        field.setSelection(field.length())
        fit(width)
        layout(0, 0, measuredWidth, measuredHeight)
        return measuredHeight
    }

    fun fit(width: Int): Int {
        wide = width
        measure(MeasureSpec.makeMeasureSpec(width, MeasureSpec.EXACTLY), MeasureSpec.makeMeasureSpec(0, MeasureSpec.UNSPECIFIED))
        return measuredHeight
    }

    fun show(x: Int, y: Int, onDone: (String?) -> Unit) {
        val lp = WindowManager.LayoutParams(
            wide, WindowManager.LayoutParams.WRAP_CONTENT, WindowManager.LayoutParams.TYPE_APPLICATION_OVERLAY,
            // Touches outside reach the island and apps
            WindowManager.LayoutParams.FLAG_LAYOUT_IN_SCREEN or WindowManager.LayoutParams.FLAG_NOT_TOUCH_MODAL,
            PixelFormat.TRANSLUCENT,
        ).apply {
            gravity = Gravity.TOP or Gravity.LEFT
            this.x = x
            this.y = y
            softInputMode = WindowManager.LayoutParams.SOFT_INPUT_STATE_ALWAYS_VISIBLE or WindowManager.LayoutParams.SOFT_INPUT_ADJUST_NOTHING
            title = "Agent Bridge input"
            // Same origin as the island
            if (Build.VERSION.SDK_INT >= 30) { layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_ALWAYS; fitInsetsTypes = 0 }
            else if (Build.VERSION.SDK_INT >= 28) layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
            steady()
        }
        at = y
        // Refused window counts as cancelled
        try { wm.addView(this, lp) } catch (_: Exception) { onDone(null); return }
        done = onDone
        up = true
        shown = true
        if (Build.VERSION.SDK_INT >= 33) back = Back(this) { finish(false) }
        field.requestFocus()
        field.postDelayed({
            try { context.getSystemService(InputMethodManager::class.java).showSoftInput(field, InputMethodManager.SHOW_IMPLICIT) } catch (_: Exception) { }
        }, 120)
    }

    // The screen turned under it
    fun move(x: Int, y: Int) {
        val lp = layoutParams as? WindowManager.LayoutParams ?: return
        if (!shown) return
        lp.width = wide
        lp.x = x
        lp.y = y
        at = y
        try { wm.updateViewLayout(this, lp) } catch (_: Exception) { }
    }

    // Faded, and cut at the body's edge
    fun reveal(a: Float, floor: Float) {
        alpha = a
        cut.set(0, 0, width, max(0, floor.toInt() - at))
        clipBounds = if (cut.bottom >= height) null else cut
    }

    // Another line of text
    override fun onSizeChanged(w: Int, h: Int, oldW: Int, oldH: Int) {
        if (shown && oldH > 0 && h != oldH) post { grown(h) }
    }

    private fun finish(sent: Boolean) {
        if (!shown) return
        shown = false
        if (Build.VERSION.SDK_INT >= 33) back?.off()
        back = null
        val typed = field.text.toString()
        draft = if (sent) "" else typed
        about = hint.text.toString()
        leftAt = SystemClock.elapsedRealtime()
        try { context.getSystemService(InputMethodManager::class.java).hideSoftInputFromWindow(field.windowToken, 0) } catch (_: Exception) { }
        // Fades with the island's content
        postDelayed(off, 120)
        val cb = done
        done = null
        cb?.invoke(if (sent) typed.trim() else null)
    }

    private val off = Runnable {
        if (up) try { wm.removeViewImmediate(this) } catch (_: Exception) { }
        up = false
    }

    fun leave() = finish(false)

    fun close() {
        leave()
        removeCallbacks(off)
        off.run()
    }

    // Android 12 and older still send this
    override fun dispatchKeyEvent(event: KeyEvent): Boolean {
        if (event.keyCode == KeyEvent.KEYCODE_BACK && event.action == KeyEvent.ACTION_UP) { finish(false); return true }
        return super.dispatchKeyEvent(event)
    }

    private companion object {
        const val DRAFT_MS = 10 * 60_000L
    }
}

// Back on Android 13 and up
@TargetApi(33)
private class Back(view: View, done: () -> Unit) {
    private val call = OnBackInvokedCallback { done() }
    private val from = view.findOnBackInvokedDispatcher()

    init { from?.registerOnBackInvokedCallback(OnBackInvokedDispatcher.PRIORITY_OVERLAY, call) }

    fun off() { from?.unregisterOnBackInvokedCallback(call) }
}
