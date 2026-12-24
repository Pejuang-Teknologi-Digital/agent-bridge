package id.pejuang.agentbridge

import android.annotation.SuppressLint
import android.app.KeyguardManager
import android.content.Context
import android.content.Intent
import android.graphics.Color
import android.graphics.PixelFormat
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.InsetDrawable
import android.hardware.display.DisplayManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.text.TextUtils
import android.util.TypedValue
import android.view.Display
import android.view.Gravity
import android.view.HapticFeedbackConstants
import android.view.View
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.view.WindowManager
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView

// Floating card at the top of the screen for agent prompts (Tepi's agent island, prompts only).
// Collapses to a small pill; hidden on the lock screen, where the notification takes over.
// Looks follow Tepi's Ui.kt / AgentScenes.kt: black body, 16 dp padding, 36 dp buttons, 8 dp gaps.
class Island(service: Context, private val pc: Pc) {
    private val ctx: Context = windowContext(service)
    private val wm = ctx.getSystemService(WindowManager::class.java)
    private val km = ctx.getSystemService(KeyguardManager::class.java)
    private val main = Handler(Looper.getMainLooper())
    private val d = ctx.resources.displayMetrics.density
    private fun dp(v: Float) = (v * d).toInt()

    // Row heights are fixed, so text growth stops at 130 % (Tepi's MAX_FONT)
    private fun sp(v: Float) = minOf(TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_SP, v, ctx.resources.displayMetrics), v * d * MAX_FONT)

    // Tone.Dark from Tepi
    private val ink = Color.rgb(245, 245, 247)
    private val sub = Color.argb(158, 245, 245, 247)
    private val faint = Color.argb(136, 245, 245, 247)
    private val fill = Color.argb(28, 255, 255, 255)
    private val strong = Color.argb(46, 255, 255, 255)
    private val edge = Color.argb(23, 255, 255, 255)
    private val body = Color.BLACK
    private val semi: Typeface = if (Build.VERSION.SDK_INT >= 28) Typeface.create(Typeface.DEFAULT, 600, false) else Typeface.DEFAULT_BOLD

    private val skin = GradientDrawable().apply {
        setColor(body)
        cornerRadius = RADIUS * d
        // Visible edge on dark wallpapers
        setStroke(maxOf(1, dp(1f)), edge)
    }
    private val root = LinearLayout(ctx).apply {
        orientation = LinearLayout.VERTICAL
        background = skin
        elevation = 8 * d
    }
    private val frame = LinearLayout(ctx).apply {
        // Room for the shadow
        setPadding(dp(8f), 0, dp(8f), dp(12f))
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
        // Pill when small, Tepi's panel radius when open
        skin.cornerRadius = (if (expanded) RADIUS else PILL / 2) * d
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
        val width = minOf(ctx.resources.displayMetrics.widthPixels, dp(PANEL_MAX + 16f))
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
        root.setPadding(0, 0, 0, 0)
        val row = LinearLayout(ctx).apply {
            gravity = Gravity.CENTER_VERTICAL
            minimumHeight = dp(PILL)
            setPadding(dp(14f), dp(6f), dp(16f), dp(6f))
            addView(View(ctx).apply { background = GradientDrawable().apply { shape = GradientDrawable.OVAL; setColor(Color.rgb(255, 159, 10)) } },
                LinearLayout.LayoutParams(dp(8f), dp(8f)).apply { marginEnd = dp(8f) })
            addView(text(if (n > 0) ctx.resources.getQuantityString(R.plurals.island_waiting, n, n) else ctx.getString(R.string.done_public), 12f, ink, bold = true).apply { maxLines = 1 })
        }
        row.press(PILL / 2, ink) { tick(row); expanded = true; refresh() }
        root.addView(row)
    }

    // Laptop in a round tile, title and meta beside it, collapse at the end (Tepi: 36 dp row)
    private fun head(title: String, meta: String) {
        val row = LinearLayout(ctx).apply { gravity = Gravity.CENTER_VERTICAL; minimumHeight = dp(36f) }
        row.addView(ImageView(ctx).apply {
            setImageDrawable(IconDrawable(Icon.Laptop, ink, dp(18f)))
            scaleType = ImageView.ScaleType.CENTER
            importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
            background = GradientDrawable().apply { shape = GradientDrawable.OVAL; setColor(fill) }
        }, LinearLayout.LayoutParams(dp(36f), dp(36f)))
        val texts = LinearLayout(ctx).apply {
            orientation = LinearLayout.VERTICAL
            addView(text(title, 14f, ink, bold = true).apply { maxLines = 1; ellipsize = TextUtils.TruncateAt.END })
            if (meta.isNotEmpty()) addView(text(meta, 12f, sub).apply { maxLines = 1; ellipsize = TextUtils.TruncateAt.END })
        }
        row.addView(texts, LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f).apply { marginStart = dp(12f); marginEnd = dp(4f) })
        val small = View(ctx).apply {
            background = IconDrawable(Icon.Up, faint, dp(18f))
            importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
        }
        val tap = LinearLayout(ctx).apply {
            gravity = Gravity.CENTER
            contentDescription = ctx.getString(R.string.island_collapse)
            addView(small, LinearLayout.LayoutParams(dp(18f), dp(18f)))
        }
        tap.press(22f, ink) { tick(tap); expanded = false; refresh() }
        row.addView(tap, LinearLayout.LayoutParams(dp(44f), dp(44f)).apply { marginEnd = -dp(8f) })
        root.addView(row, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
    }

    private fun card(a: AgentAsk, count: Int) {
        // Buttons carry 4 dp of touch room below their face
        root.setPadding(dp(PAD), dp(PAD), dp(PAD), dp(PAD - 4f))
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
            minHeight = dp(36f)
            setPadding(dp(8f), dp(4f), dp(8f), dp(4f))
        }
        term.press(12f, ink) { tick(term); pc.terminal(a.id) }
        root.addView(term, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT).apply { topMargin = dp(2f) })
    }

    // Request text on a soft block (Tepi: 11 sp mono, 12 dp side padding, 10 dp radius)
    private fun mono(s: String, lines: Int) = text(s, 11f, ink).apply {
        typeface = Typeface.MONOSPACE
        maxLines = lines
        ellipsize = TextUtils.TruncateAt.END
        setLineSpacing(0f, 1.1f)
        setPadding(dp(12f), dp(10f), dp(12f), dp(10f))
        background = GradientDrawable().apply { setColor(fill); cornerRadius = 10 * d }
    }

    private fun gap(h: Float) = root.addView(View(ctx), LinearLayout.LayoutParams(1, dp(h)))

    private fun permission(a: AgentAsk) {
        gap(12f)
        val shown = a.key.ifEmpty { a.detail }
        root.addView(mono(shown, 6), LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        if (a.flags.isNotEmpty()) root.addView(text(a.flags.joinToString(" · "), 10f, faint).apply { setPadding(0, dp(6f), 0, 0) })
        // Nobody allows what the card cannot show
        val whole = a.brief && !a.cut && shown.length <= 300 && shown.count { it == '\n' } < 6
        val acts = buttons()
        acts.cell(button(ctx.getString(R.string.deny), false, Icon.Close) { pc.decide(a.id, "deny") })
        if (whole && a.similar.isNotEmpty() && a.risk.isEmpty())
            acts.cell(button(ctx.getString(R.string.similar_short), false, null) {
                go(Intent(ctx, Confirm::class.java).putExtra(Confirm.ID, a.id).putExtra(Confirm.WHAT, ctx.getString(R.string.similar_what, a.similar)).putExtra(Confirm.SIMILAR, true))
            })
        if (whole) acts.cell(button(ctx.getString(R.string.allow), true, Icon.Check) {
            go(Intent(ctx, Confirm::class.java).putExtra(Confirm.ID, a.id).putExtra(Confirm.WHAT, a.key))
        })
        else acts.cell(button(ctx.getString(R.string.request_read), true, Icon.Eye) { request(a) })
    }

    private fun plan(a: AgentAsk) {
        gap(12f)
        root.addView(mono(a.plan.ifEmpty { a.detail }, 8), LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        val acts = buttons()
        acts.cell(button(ctx.getString(R.string.deny), false, Icon.Close) { pc.decide(a.id, "deny") })
        acts.cell(button(ctx.getString(R.string.plan_read), true, Icon.Eye) { request(a) })
    }

    // Options picked right on the card, like Tepi; own words on the full page
    private fun question(a: AgentAsk) {
        val n = a.questions.size
        page = page.coerceIn(0, n - 1)
        val q = a.questions[page]
        val hint = ctx.getString(if (q.multi) R.string.ask_pick_any else R.string.ask_pick_one)
        gap(12f)
        root.addView(text(listOf(q.header, hint).filter { it.isNotEmpty() }.joinToString(" · ") + if (n > 1) "   ${page + 1}/$n" else "", 10f, faint).apply { maxLines = 1; ellipsize = TextUtils.TruncateAt.END })
        root.addView(text(q.question, 11f, ink).apply {
            typeface = Typeface.MONOSPACE
            maxLines = 4
            ellipsize = TextUtils.TruncateAt.END
            setLineSpacing(0f, 1.1f)
            setPadding(0, dp(4f), 0, dp(4f))
        })
        val chosen = AskState.picked(q)
        val tall = q.options.any { it.description.isNotEmpty() }
        for ((oi, op) in q.options.withIndex().take(MAX_OPTIONS)) {
            val on = oi in chosen
            val row = LinearLayout(ctx).apply {
                gravity = Gravity.CENTER_VERTICAL
                minimumHeight = dp(if (tall) 42f else 34f)
                setPadding(dp(10f), dp(5f), dp(10f), dp(5f))
                background = GradientDrawable().apply { setColor(if (on) strong else fill); cornerRadius = 10 * d }
                isSelected = on
            }
            val round = if (q.multi) 4 * d else 8 * d
            val box = View(ctx).apply {
                background = if (on) IconDrawable(Icon.Check, body, dp(16f), ink, round)
                else GradientDrawable().apply { setStroke(dp(1.5f), faint); cornerRadius = round }
            }
            row.addView(box, LinearLayout.LayoutParams(dp(16f), dp(16f)).apply { marginEnd = dp(10f) })
            val texts = LinearLayout(ctx).apply {
                orientation = LinearLayout.VERTICAL
                addView(text(op.label, 12f, ink, bold = true).apply { maxLines = 2; ellipsize = TextUtils.TruncateAt.END })
                if (op.description.isNotEmpty()) addView(text(op.description, 10f, faint).apply { maxLines = 2; ellipsize = TextUtils.TruncateAt.END })
            }
            row.addView(texts, LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f))
            row.contentDescription = if (op.description.isEmpty()) op.label else "${op.label}, ${op.description}"
            val act = { tick(row); AskState.toggle(q, oi); refresh() }
            if (q.multi) row.check(10f, ink, act) else row.radio(10f, ink, act)
            root.addView(row, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT).apply { topMargin = dp(4f) })
        }
        // Own words or a long list: the full page
        val typed = AskState.other(q).replace('\n', ' ').trim()
        val other = text(when {
            typed.isNotEmpty() -> "\u201C$typed\u201D"
            q.options.size > MAX_OPTIONS -> ctx.getString(R.string.island_all_options, q.options.size)
            else -> ctx.getString(R.string.ask_other) + "…"
        }, 12f, sub).apply {
            maxLines = 1
            ellipsize = TextUtils.TruncateAt.END
            gravity = Gravity.CENTER_VERTICAL
            minHeight = dp(34f)
            setPadding(dp(11f), dp(4f), dp(10f), dp(4f))
            setCompoundDrawablesRelative(IconDrawable(Icon.Note, faint, dp(14f)).apply { setBounds(0, 0, dp(14f), dp(14f)) }, null, null, null)
            compoundDrawablePadding = dp(11f)
        }
        other.press(10f, ink) { request(a) }
        root.addView(other, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT).apply { topMargin = dp(4f) })
        val acts = buttons()
        acts.cell(button(ctx.getString(R.string.deny), false, Icon.Close) { pc.decide(a.id, "deny") })
        if (n > 1) acts.cell(button("\u2039  ${page + 1}/$n", false, null, page > 0) { page--; refresh() })
        if (page < n - 1) acts.cell(button("\u203A", true, null, AskState.value(q) != null) { page++; refresh() })
        else acts.cell(button(ctx.getString(R.string.ask_send), true, Icon.Check, AskState.ready(a)) {
            AskState.answers(a)?.let { map -> pc.answer(a.id, map); AskState.forget(a) }
        })
    }

    private fun doneCard(f: AgentDone) {
        root.setPadding(dp(PAD), dp(PAD), dp(PAD), dp(PAD - 4f))
        head(Finished.title(ctx, f), listOf(f.project, Words.duration(ctx, f.secs)).filter { it.isNotEmpty() }.joinToString(" · "))
        if (f.summary.isNotEmpty()) root.addView(text(f.summary, 12f, sub).apply {
            maxLines = 3
            ellipsize = TextUtils.TruncateAt.END
            setLineSpacing(0f, 1.1f)
            setPadding(0, dp(10f), 0, 0)
        })
        val acts = buttons()
        if (f.waiting) {
            acts.cell(button(ctx.getString(R.string.done_stop), false, Icon.Close) { pc.dismissDone(f.id); Finished.cancel(ctx, f.id); done = null; refresh() })
            acts.cell(button(ctx.getString(R.string.done_reply), true, Icon.Reply) { done = null; go(Finished.page(ctx, f.id)) })
        } else {
            acts.cell(button(ctx.getString(R.string.close), false, Icon.Close) { done = null; refresh() })
            acts.cell(button(ctx.getString(R.string.open), true, Icon.Open) { done = null; go(Finished.page(ctx, f.id)) })
        }
    }

    private fun request(a: AgentAsk) = go(Intent(ctx, Request::class.java).putExtra(Confirm.ID, a.id))

    // The overlay may start activities (display-over-apps is a background-start exemption)
    private fun go(i: Intent) {
        try { ctx.startActivity(i.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)) } catch (_: Exception) { }
        refresh()
    }

    // 12 dp above the faces (each button keeps 4 dp of touch room above)
    private fun buttons(): LinearLayout {
        val acts = LinearLayout(ctx).apply { gravity = Gravity.CENTER_VERTICAL }
        root.addView(acts, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT).apply { topMargin = dp(8f) })
        return acts
    }

    // Equal widths, 8 dp apart (Tepi's Taps.slot)
    private fun LinearLayout.cell(v: View) = addView(v, LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f).apply { if (childCount > 0) marginStart = dp(8f) })

    // Tepi's Ui.button: 36 dp face, 12 dp radius, 12 sp semibold, 18 dp icon; 44 dp to touch
    private fun button(label: String, primary: Boolean, icon: Icon?, enabled: Boolean = true, act: () -> Unit): TextView {
        val fg = if (primary) body else ink
        return text(label, 12f, fg, bold = true).apply {
            gravity = Gravity.CENTER
            minHeight = dp(44f)
            maxLines = 1
            ellipsize = TextUtils.TruncateAt.END
            setPadding(dp(8f), dp(4f), dp(8f), dp(4f))
            if (icon != null) {
                setCompoundDrawablesRelative(IconDrawable(icon, fg, dp(18f)).apply { setBounds(0, 0, dp(18f), dp(18f)) }, null, null, null)
                compoundDrawablePadding = dp(6f)
            }
            background = InsetDrawable(GradientDrawable().apply { setColor(if (primary) ink else fill); cornerRadius = 12 * d }, 0, dp(4f), 0, dp(4f))
            alpha = if (enabled) 1f else 0.4f
            isEnabled = enabled
            press(12f, if (primary) body else ink) { if (isEnabled) { tick(this); act() } }
        }
    }

    private fun text(s: String, size: Float, color: Int, bold: Boolean = false) = TextView(ctx).apply {
        text = s
        setTextSize(TypedValue.COMPLEX_UNIT_PX, sp(size))
        setTextColor(color)
        if (bold) typeface = semi
    }

    private fun tick(v: View) = v.performHapticFeedback(HapticFeedbackConstants.VIRTUAL_KEY)

    companion object {
        private const val MAX_OPTIONS = 5
        private const val MAX_FONT = 1.3f
        // Tepi's panel: 380 dp wide at most, 24 dp corners, 16 dp padding
        private const val PANEL_MAX = 380f
        private const val RADIUS = 24f
        private const val PAD = 16f
        private const val PILL = 36f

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
