package id.pejuang.agentbridge

import android.annotation.SuppressLint
import android.app.KeyguardManager
import android.content.Context
import android.content.Intent
import android.graphics.Color
import android.graphics.PixelFormat
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.hardware.display.DisplayManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.text.TextUtils
import android.view.Display
import android.view.Gravity
import android.view.HapticFeedbackConstants
import android.view.View
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.view.WindowManager
import android.widget.LinearLayout
import android.widget.TextView

// Floating card at the top of the screen for agent prompts (Tepi's agent island, prompts only).
// Collapses to a small pill; hidden on the lock screen, where the notification takes over.
class Island(service: Context, private val pc: Pc) {
    private val ctx: Context = windowContext(service)
    private val wm = ctx.getSystemService(WindowManager::class.java)
    private val km = ctx.getSystemService(KeyguardManager::class.java)
    private val main = Handler(Looper.getMainLooper())
    private val d = ctx.resources.displayMetrics.density
    private fun dp(v: Float) = (v * d).toInt()

    private val ink = Color.WHITE
    private val sub = Color.argb(160, 255, 255, 255)
    private val fill = Color.argb(30, 255, 255, 255)
    private val strong = Color.argb(64, 255, 255, 255)
    private val body = Color.rgb(12, 12, 14)

    private val root = LinearLayout(ctx).apply {
        orientation = LinearLayout.VERTICAL
        background = GradientDrawable().apply { setColor(body); cornerRadius = 26 * d }
        elevation = 8 * d
    }
    private val frame = LinearLayout(ctx).apply {
        // Room for the shadow
        setPadding(dp(6f), 0, dp(6f), dp(10f))
        clipToPadding = false
        addView(root, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
    }
    private val lp = WindowManager.LayoutParams(
        WRAP_CONTENT, WRAP_CONTENT, WindowManager.LayoutParams.TYPE_APPLICATION_OVERLAY,
        WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or WindowManager.LayoutParams.FLAG_LAYOUT_IN_SCREEN or WindowManager.LayoutParams.FLAG_HARDWARE_ACCELERATED,
        PixelFormat.TRANSLUCENT,
    ).apply {
        gravity = Gravity.TOP or Gravity.CENTER_HORIZONTAL
        title = "Agent Bridge"
        if (Build.VERSION.SDK_INT >= 28) layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
    }

    private var attached = false
    private var expanded = true
    private var topId = -1
    private var page = 0
    private var done: AgentDone? = null
    private val doneGone = Runnable { done = null; refresh() }

    // On screen right now (the notification may stay quiet)
    val visible get() = attached && expanded && frame.visibility == View.VISIBLE

    private fun open() = pc.asks.filter { !AskState.showing(it) }

    fun done(item: AgentDone) {
        done = item
        main.removeCallbacks(doneGone)
        main.postDelayed(doneGone, if (item.waiting) 20_000L else 8000L)
        refresh()
    }

    fun refresh() {
        val asks = open()
        val fin = done?.takeIf { f -> pc.done.any { it.id == f.id } || !f.hold }
        if (fin == null) done = null
        if ((asks.isEmpty() && fin == null) || km.isKeyguardLocked || !Power.screenOn) { hide(); return }
        val first = asks.firstOrNull()
        // A new prompt opens the card again
        if (first != null && first.id != topId) { expanded = true; page = 0 }
        topId = first?.id ?: -1
        root.removeAllViews()
        if (!expanded) pill(asks.size)
        else if (first != null) card(first, asks.size)
        else if (fin != null) doneCard(fin)
        show()
    }

    fun detach() {
        main.removeCallbacks(doneGone)
        hide()
    }

    private fun hide() {
        if (!attached) return
        try { wm.removeView(frame) } catch (_: Exception) { }
        attached = false
    }

    private fun show() {
        val width = minOf(ctx.resources.displayMetrics.widthPixels - dp(12f), dp(432f))
        lp.width = if (expanded) width else WRAP_CONTENT
        lp.y = top()
        if (attached) { try { wm.updateViewLayout(frame, lp) } catch (_: Exception) { }; return }
        try {
            wm.addView(frame, lp)
            attached = true
            if (!Prefs(ctx).calm) {
                frame.alpha = 0f
                frame.translationY = -dp(16f).toFloat()
                frame.animate().alpha(1f).translationY(0f).setDuration(220).start()
            }
        } catch (_: Exception) { attached = false }
    }

    // Just under the status bar, where the camera sits
    @SuppressLint("DiscouragedApi", "InternalInsetResource")
    private fun top(): Int {
        val id = ctx.resources.getIdentifier("status_bar_height", "dimen", "android")
        val bar = if (id > 0) ctx.resources.getDimensionPixelSize(id) else dp(24f)
        return bar + dp(4f)
    }

    // Small pill: how many wait; a tap opens the card
    private fun pill(n: Int) {
        val row = LinearLayout(ctx).apply {
            gravity = Gravity.CENTER_VERTICAL
            setPadding(dp(14f), dp(8f), dp(16f), dp(8f))
            addView(View(ctx).apply { background = GradientDrawable().apply { shape = GradientDrawable.OVAL; setColor(Color.rgb(255, 159, 10)) } },
                LinearLayout.LayoutParams(dp(8f), dp(8f)).apply { marginEnd = dp(8f) })
            addView(text(if (n > 0) ctx.resources.getQuantityString(R.plurals.island_waiting, n, n) else ctx.getString(R.string.done_public), 13f, ink, bold = true))
        }
        row.press(26f, ink) { tick(row); expanded = true; refresh() }
        root.addView(row)
    }

    private fun head(title: String, meta: String) {
        val row = LinearLayout(ctx).apply { gravity = Gravity.CENTER_VERTICAL }
        row.addView(View(ctx).apply { background = IconDrawable(Icon.Laptop, ink, dp(36f), fill, 18 * d) }, LinearLayout.LayoutParams(dp(36f), dp(36f)))
        val texts = LinearLayout(ctx).apply {
            orientation = LinearLayout.VERTICAL
            addView(text(title, 15f, ink, bold = true).apply { maxLines = 1; ellipsize = TextUtils.TruncateAt.END })
            if (meta.isNotEmpty()) addView(text(meta, 12f, sub).apply { maxLines = 1; ellipsize = TextUtils.TruncateAt.END })
        }
        row.addView(texts, LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f).apply { marginStart = dp(12f); marginEnd = dp(4f) })
        val small = View(ctx).apply {
            background = IconDrawable(Icon.Up, sub, dp(20f))
            contentDescription = ctx.getString(R.string.island_collapse)
        }
        val tap = LinearLayout(ctx).apply { gravity = Gravity.CENTER; addView(small, LinearLayout.LayoutParams(dp(20f), dp(20f))) }
        tap.press(20f, ink) { tick(tap); expanded = false; refresh() }
        row.addView(tap, LinearLayout.LayoutParams(dp(40f), dp(40f)))
        root.addView(row, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
    }

    private fun card(a: AgentAsk, count: Int) {
        root.setPadding(dp(14f), dp(14f), dp(14f), dp(10f))
        val more = if (count > 1) "  +${count - 1}" else ""
        head(Alerts.title(ctx, a) + more, listOf(a.project, a.note).filter { it.isNotEmpty() }.joinToString(" · "))
        when {
            a.question -> question(a)
            a.isPlan -> plan(a)
            else -> permission(a)
        }
        // Back to the prompt in the terminal
        val term = text(ctx.getString(R.string.ask_terminal), 12f, sub).apply {
            gravity = Gravity.CENTER
            setPadding(dp(8f), dp(8f), dp(8f), dp(4f))
        }
        term.press(12f, ink) { tick(term); pc.terminal(a.id) }
        root.addView(term, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
    }

    private fun mono(s: String, lines: Int) = text(s, 12f, ink).apply {
        typeface = Typeface.MONOSPACE
        maxLines = lines
        ellipsize = TextUtils.TruncateAt.END
        setPadding(dp(12f), dp(10f), dp(12f), dp(10f))
        background = GradientDrawable().apply { setColor(fill); cornerRadius = 12 * d }
    }

    private fun gap(h: Float) = root.addView(View(ctx), LinearLayout.LayoutParams(1, dp(h)))

    private fun permission(a: AgentAsk) {
        gap(12f)
        val shown = a.key.ifEmpty { a.detail }
        root.addView(mono(shown, 6), LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        if (a.flags.isNotEmpty()) root.addView(text(a.flags.joinToString(" · "), 12f, sub).apply { setPadding(dp(2f), dp(6f), dp(2f), 0) })
        // Nobody allows what the card cannot show
        val whole = a.brief && !a.cut && shown.length <= 300 && shown.count { it == '\n' } < 6
        val acts = buttons()
        acts.addView(button(ctx.getString(R.string.deny), false, Icon.Close) { pc.decide(a.id, "deny") }, cell())
        if (whole && a.similar.isNotEmpty() && a.risk.isEmpty())
            acts.addView(button(ctx.getString(R.string.similar_short), false, null) {
                go(Intent(ctx, Confirm::class.java).putExtra(Confirm.ID, a.id).putExtra(Confirm.WHAT, ctx.getString(R.string.similar_what, a.similar)).putExtra(Confirm.SIMILAR, true))
            }, cell())
        if (whole) acts.addView(button(ctx.getString(R.string.allow), true, Icon.Check) {
            go(Intent(ctx, Confirm::class.java).putExtra(Confirm.ID, a.id).putExtra(Confirm.WHAT, a.key))
        }, cell())
        else acts.addView(button(ctx.getString(R.string.request_read), true, Icon.Eye) { request(a) }, cell())
    }

    private fun plan(a: AgentAsk) {
        gap(12f)
        root.addView(mono(a.plan.ifEmpty { a.detail }, 8), LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        val acts = buttons()
        acts.addView(button(ctx.getString(R.string.deny), false, Icon.Close) { pc.decide(a.id, "deny") }, cell())
        acts.addView(button(ctx.getString(R.string.plan_read), true, Icon.Eye) { request(a) }, cell())
    }

    // Options picked right on the card, like Tepi; own words on the full page
    private fun question(a: AgentAsk) {
        val n = a.questions.size
        page = page.coerceIn(0, n - 1)
        val q = a.questions[page]
        val hint = ctx.getString(if (q.multi) R.string.ask_pick_any else R.string.ask_pick_one)
        gap(10f)
        root.addView(text(listOf(q.header, hint).filter { it.isNotEmpty() }.joinToString(" · ") + if (n > 1) "   ${page + 1}/$n" else "", 12f, sub))
        root.addView(text(q.question, 15f, ink).apply { maxLines = 4; ellipsize = TextUtils.TruncateAt.END; setPadding(0, dp(4f), 0, dp(6f)) })
        val chosen = AskState.picked(q)
        for ((oi, op) in q.options.withIndex().take(MAX_OPTIONS)) {
            val on = oi in chosen
            val row = LinearLayout(ctx).apply {
                gravity = Gravity.CENTER_VERTICAL
                minimumHeight = dp(40f)
                setPadding(dp(12f), dp(6f), dp(12f), dp(6f))
                background = GradientDrawable().apply { setColor(if (on) strong else fill); cornerRadius = 12 * d }
                isSelected = on
            }
            val box = View(ctx).apply {
                background = if (on) IconDrawable(Icon.Check, body, dp(18f), ink, if (q.multi) 4 * d else 9 * d)
                else GradientDrawable().apply { setStroke(dp(1.5f), sub); cornerRadius = if (q.multi) 4 * d else 9 * d }
            }
            row.addView(box, LinearLayout.LayoutParams(dp(18f), dp(18f)).apply { marginEnd = dp(12f) })
            val texts = LinearLayout(ctx).apply {
                orientation = LinearLayout.VERTICAL
                addView(text(op.label, 14f, ink, bold = on).apply { maxLines = 2; ellipsize = TextUtils.TruncateAt.END })
                if (op.description.isNotEmpty()) addView(text(op.description, 12f, sub).apply { maxLines = 2; ellipsize = TextUtils.TruncateAt.END })
            }
            row.addView(texts, LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f))
            row.contentDescription = if (op.description.isEmpty()) op.label else "${op.label}, ${op.description}"
            val act = { tick(row); AskState.toggle(q, oi); refresh() }
            if (q.multi) row.check(12f, ink, act) else row.radio(12f, ink, act)
            root.addView(row, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT).apply { topMargin = dp(6f) })
        }
        // Own words or a long list: the full page
        val typed = AskState.other(q).replace('\n', ' ').trim()
        val other = text(when {
            typed.isNotEmpty() -> "\u201C$typed\u201D"
            q.options.size > MAX_OPTIONS -> ctx.getString(R.string.island_all_options, q.options.size)
            else -> ctx.getString(R.string.ask_other) + "…"
        }, 13f, sub).apply {
            maxLines = 1
            ellipsize = TextUtils.TruncateAt.END
            setPadding(dp(12f), dp(10f), dp(12f), dp(10f))
        }
        other.press(12f, ink) { request(a) }
        root.addView(other, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        val acts = buttons()
        acts.addView(button(ctx.getString(R.string.deny), false, Icon.Close) { pc.decide(a.id, "deny") }, cell())
        if (n > 1) acts.addView(button("\u2039  ${page + 1}/$n", false, null, page > 0) { page--; refresh() }, cell())
        if (page < n - 1) acts.addView(button("\u203A", true, null, AskState.value(q) != null) { page++; refresh() }, cell())
        else acts.addView(button(ctx.getString(R.string.ask_send), true, Icon.Check, AskState.ready(a)) {
            AskState.answers(a)?.let { map -> pc.answer(a.id, map); AskState.forget(a) }
        }, cell())
    }

    private fun doneCard(f: AgentDone) {
        root.setPadding(dp(14f), dp(14f), dp(14f), dp(14f))
        head(Finished.title(ctx, f), listOf(f.project, Words.duration(ctx, f.secs)).filter { it.isNotEmpty() }.joinToString(" · "))
        if (f.summary.isNotEmpty()) root.addView(text(f.summary, 13f, sub).apply { maxLines = 3; ellipsize = TextUtils.TruncateAt.END; setPadding(0, dp(10f), 0, 0) })
        val acts = buttons()
        if (f.waiting) {
            acts.addView(button(ctx.getString(R.string.done_stop), false, Icon.Close) { pc.dismissDone(f.id); Finished.cancel(ctx, f.id); done = null; refresh() }, cell())
            acts.addView(button(ctx.getString(R.string.done_reply), true, Icon.Reply) { done = null; go(Finished.page(ctx, f.id)) }, cell())
        } else {
            acts.addView(button(ctx.getString(R.string.close), false, Icon.Close) { done = null; refresh() }, cell())
            acts.addView(button(ctx.getString(R.string.open), true, Icon.Open) { done = null; go(Finished.page(ctx, f.id)) }, cell())
        }
    }

    private fun request(a: AgentAsk) = go(Intent(ctx, Request::class.java).putExtra(Confirm.ID, a.id))

    // The overlay may start activities (display-over-apps is a background-start exemption)
    private fun go(i: Intent) {
        try { ctx.startActivity(i.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)) } catch (_: Exception) { }
        refresh()
    }

    private fun buttons(): LinearLayout {
        val acts = LinearLayout(ctx).apply { gravity = Gravity.CENTER_VERTICAL }
        root.addView(acts, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT).apply { topMargin = dp(12f) })
        return acts
    }

    private fun cell() = LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f).apply { marginStart = dp(3f); marginEnd = dp(3f) }

    private fun button(label: String, primary: Boolean, icon: Icon?, enabled: Boolean = true, act: () -> Unit): TextView {
        val fg = if (primary) body else ink
        return text(label, 14f, fg, bold = true).apply {
            gravity = Gravity.CENTER
            minHeight = dp(44f)
            maxLines = 1
            ellipsize = TextUtils.TruncateAt.END
            setPadding(dp(10f), dp(8f), dp(10f), dp(8f))
            if (icon != null) {
                setCompoundDrawablesRelative(IconDrawable(icon, fg, dp(16f)).apply { setBounds(0, 0, dp(16f), dp(16f)) }, null, null, null)
                compoundDrawablePadding = dp(6f)
            }
            background = GradientDrawable().apply { setColor(if (primary) ink else fill); cornerRadius = 14 * d }
            alpha = if (enabled) 1f else 0.4f
            isEnabled = enabled
            press(14f, if (primary) body else ink) { if (isEnabled) { tick(this); act() } }
        }
    }

    private fun text(s: String, size: Float, color: Int, bold: Boolean = false) = TextView(ctx).apply {
        text = s
        textSize = size
        setTextColor(color)
        if (bold) typeface = Typeface.DEFAULT_BOLD
    }

    private fun tick(v: View) = v.performHapticFeedback(HapticFeedbackConstants.VIRTUAL_KEY)

    companion object {
        private const val MAX_OPTIONS = 5

        // Android 12+: overlays get their own window context
        private fun windowContext(c: Context): Context {
            if (Build.VERSION.SDK_INT < 31) return c
            return try {
                val display = c.getSystemService(DisplayManager::class.java).getDisplay(Display.DEFAULT_DISPLAY) ?: return c
                c.createWindowContext(display, WindowManager.LayoutParams.TYPE_APPLICATION_OVERLAY, null)
            } catch (_: Exception) { c }
        }
    }
}
