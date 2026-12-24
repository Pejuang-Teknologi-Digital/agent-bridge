package id.pejuang.agentbridge

import android.content.Context
import android.content.Intent
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.net.Uri
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.text.Editable
import android.text.InputType
import android.text.SpannableStringBuilder
import android.text.Spanned
import android.text.TextPaint
import android.text.TextUtils
import android.text.TextWatcher
import android.text.method.LinkMovementMethod
import android.text.style.BackgroundColorSpan
import android.text.style.ClickableSpan
import android.text.style.ForegroundColorSpan
import android.text.style.LeadingMarginSpan
import android.text.style.LineBackgroundSpan
import android.text.style.QuoteSpan
import android.text.style.RelativeSizeSpan
import android.text.style.StyleSpan
import android.text.style.TypefaceSpan
import android.view.Gravity
import android.view.View
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.widget.EditText
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView

// One agent session as a chat (protocol 5): its conversation read from the laptop, commands typed
// at the bottom go to its next Stop (protocol 4). Older laptops: status and commands, no conversation.
class SessionPage : Page() {
    private val pc get() = Hub.pc(this)
    private val handle get() = intent.getIntExtra(HANDLE, 0)
    private val project get() = intent.getStringExtra(PROJECT).orEmpty()
    private val watcher: () -> Unit = { chrome(); status(); if (stamp() != seen) refresh() }
    private var seen = ""
    // Survives rebuilds
    private var typed = ""
    private var sent = false
    private var open = false

    // Conversation so far, oldest first
    private val lines = ArrayList<ChatLine>()
    private var more = false
    private var off = false
    private var loaded = false
    private var asking = false
    private var polls = 0
    // Follows new lines while at the bottom
    private var stick = true
    // Long bubbles opened in full (by seq), kept across rebuilds
    private val opened = HashSet<Long>()

    private val clock = Handler(Looper.getMainLooper())
    private val second = object : Runnable {
        override fun run() { status(); clock.postDelayed(this, 1000) }
    }
    private val poll = object : Runnable {
        override fun run() { fetch(); clock.postDelayed(this, POLL_MS) }
    }

    // Fixed parts around the scrolling lines (made on first build)
    private var top: LinearLayout? = null
    private var name: TextView? = null
    private var who: TextView? = null
    private var chipBox: LinearLayout? = null
    private var strip: LinearLayout? = null
    private var stripMain: TextView? = null
    private var stripHint: TextView? = null
    private var bar: LinearLayout? = null
    private var box: EditText? = null
    private var go: ImageView? = null
    private var lane: ScrollView? = null

    private fun run(): AgentRun? = pc.runs.firstOrNull { if (handle > 0) it.handle == handle else it.project == project }

    // Lines are rebuilt for these; state and activity only touch the strip
    private fun stamp() = run()?.let { r -> "${pc.pv}${pc.queueOn}${r.commands}" + r.queue.joinToString { "${it.id}${it.sent}" } }.orEmpty()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        // Header and input stay put; only the lines scroll. The page's insets (keyboard too) pad the whole stack.
        val scroll = col.parent as ScrollView
        lane = scroll
        val root = scroll.parent as LinearLayout
        val at = root.indexOfChild(scroll)
        val lp = scroll.layoutParams
        root.removeView(scroll)
        val stack = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        stack.addView(top!!, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        stack.addView(scroll, LinearLayout.LayoutParams(MATCH_PARENT, 0, 1f))
        stack.addView(bar!!, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        root.addView(stack, at, lp)
        scroll.setOnScrollChangeListener { _, _, y, _, _ -> stick = y + scroll.height >= col.height - dpi(96f) }
        // Keyboard up or new lines: stay at the newest
        scroll.addOnLayoutChangeListener { _, _, t, _, b, _, ot, _, ob -> if (stick && b - t != ob - ot) scroll.post { bottom() } }
        chrome()
        status()
        scroll.post { bottom() }
    }

    override fun onResume() {
        super.onResume()
        open = true
        // Back from the device check: the command went out
        if (sent) { sent = false; typed = ""; box?.setText("") }
        Hub.watch(watcher)
        chrome()
        status()
        refresh()
        clock.post(second)
        clock.post(poll)
    }

    override fun onPause() {
        open = false
        Hub.unwatch(watcher)
        clock.removeCallbacks(second)
        clock.removeCallbacks(poll)
        super.onPause()
    }

    private fun refresh() {
        rebuild()
        if (stick) lane?.post { bottom() }
    }

    private fun bottom() { lane?.let { it.scrollTo(0, maxOf(0, col.height - it.height)) } }

    // Conversation from the laptop: whole at first and now and then, else only what is new
    private fun fetch() {
        if (asking || !open || !pc.linked) return
        val r = run() ?: return
        if (pc.pv < CHAT_PV || !r.commands || r.handle <= 0) return
        if (!pc.chatOn) { if (!off) { off = true; loaded = true; refresh() }; return }
        val full = lines.isEmpty() || polls % FULL_EVERY == 0
        polls++
        val after = if (full) -1L else lines.last().seq
        asking = true
        val asked = r.handle
        pc.chat(asked, after) { page ->
            asking = false
            // An answer for another session (page reused): ignored
            if (!isDestroyed && page != null && page.session == asked) take(page, after)
        }
    }

    private fun take(p: ChatPage?, after: Long) {
        if (p == null) return
        var moved = !loaded || p.off != off
        loaded = true
        off = p.off
        if (p.reset) {
            lines.clear()
            lines.addAll(p.items)
            more = p.more
            moved = true
        } else if (after < 0L) {
            // Same newest line: what is here already is longer, keep it
            if (lines.lastOrNull()?.seq != p.items.lastOrNull()?.seq || lines.isEmpty() != p.items.isEmpty()) {
                lines.clear()
                lines.addAll(p.items)
                more = p.more
                moved = true
            }
        } else if (p.more) {
            // Too much at once: start again from the newest
            lines.clear()
            lines.addAll(p.items)
            more = true
            moved = true
        } else {
            val last = lines.lastOrNull()?.seq ?: -1L
            val add = p.items.filter { it.seq > last }
            if (add.isNotEmpty()) { lines.addAll(add); moved = true }
        }
        while (lines.size > KEEP) { lines.removeAt(0); more = true }
        if (moved) refresh()
    }

    // Title, state chip and the input box: made once, kept in step with the state
    private fun chrome() {
        if (top == null) {
            top = LinearLayout(this).apply {
                orientation = LinearLayout.VERTICAL
                setBackgroundColor(paper)
                setPadding(dpi(20f), dpi(4f), dpi(20f), dpi(8f))
                val head = LinearLayout(context).apply { gravity = Gravity.CENTER_VERTICAL }
                head.addView(tool(Icon.Up, getString(R.string.back)) { finish() }.apply { rotation = -90f }, LinearLayout.LayoutParams(dpi(48f), dpi(48f)).apply { marginStart = -dpi(13f) })
                val names = LinearLayout(context).apply { orientation = LinearLayout.VERTICAL }
                val title = heading(text("", 20f, ink, bold = true)).apply { maxLines = 1; ellipsize = TextUtils.TruncateAt.END }
                val agent = text("", 13f, sub).apply { maxLines = 1; ellipsize = TextUtils.TruncateAt.END }
                name = title
                who = agent
                names.addView(title)
                names.addView(agent)
                head.addView(names, LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f))
                val chips = LinearLayout(context).apply { gravity = Gravity.CENTER_VERTICAL }
                chipBox = chips
                head.addView(chips, LinearLayout.LayoutParams(WRAP_CONTENT, WRAP_CONTENT).apply { marginStart = dpi(8f) })
                addView(head)
                // Always one line: long commands end in …
                val main = text("", 14f, ink).apply { setSingleLine(true); ellipsize = TextUtils.TruncateAt.END }
                val hint = small("").apply { setPadding(0, dpi(2f), 0, 0) }
                stripMain = main
                stripHint = hint
                val band = LinearLayout(context).apply {
                    orientation = LinearLayout.VERTICAL
                    setPadding(dpi(14f), dpi(9f), dpi(14f), dpi(9f))
                    background = GradientDrawable().apply { setColor(fill); cornerRadius = dp(14f) }
                    addView(main)
                    addView(hint)
                }
                strip = band
                addView(band, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT).apply { topMargin = dpi(4f) })
            }
        }
        if (bar == null) {
            bar = LinearLayout(this).apply {
                gravity = Gravity.BOTTOM
                setBackgroundColor(paper)
                setPadding(dpi(12f), dpi(8f), dpi(8f), dpi(10f))
                val input = EditText(context).apply {
                    // Same id after rotation keeps the text
                    id = BOX_ID
                    textSize = 16f
                    setTextColor(ink)
                    setHintTextColor(sub)
                    typeface = android.graphics.Typeface.DEFAULT
                    inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_MULTI_LINE or InputType.TYPE_TEXT_FLAG_CAP_SENTENCES
                    // Grows with the text up to four lines, then scrolls
                    minLines = 1
                    maxLines = 4
                    isVerticalScrollBarEnabled = true
                    gravity = Gravity.CENTER_VERTICAL or Gravity.START
                    minHeight = dpi(44f)
                    setPadding(dpi(16f), dpi(10f), dpi(16f), dpi(10f))
                    background = GradientDrawable().apply { setColor(fill); cornerRadius = dp(22f) }
                    setText(typed)
                    addTextChangedListener(object : TextWatcher {
                        override fun beforeTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) {}
                        override fun onTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) {}
                        override fun afterTextChanged(s: Editable?) { typed = s?.toString().orEmpty() }
                    })
                }
                box = input
                addView(input, LinearLayout.LayoutParams(0, WRAP_CONTENT, 1f))
                val arrow = ImageView(context).apply {
                    setImageDrawable(IconDrawable(Icon.Send, paper, dpi(20f)))
                    scaleType = ImageView.ScaleType.CENTER
                    contentDescription = getString(R.string.queue_send)
                    background = ripple(GradientDrawable().apply { shape = GradientDrawable.OVAL; setColor(ink) }, 22f)
                    press(22f, ink) { send() }
                }
                go = arrow
                addView(arrow, LinearLayout.LayoutParams(dpi(44f), dpi(44f)).apply { marginStart = dpi(8f) })
            }
        }
        val r = run()
        val title = if (r != null) r.project.ifEmpty { r.agent } else project.ifEmpty { getString(R.string.laptop) }
        setTitle(title)
        name?.text = title
        who?.text = r?.agent.orEmpty()
        who?.visibility = if (r?.agent.isNullOrEmpty() || r?.project.isNullOrEmpty()) View.GONE else View.VISIBLE
        chipBox?.removeAllViews()
        if (r != null) chipBox?.addView(chip(state(this, r.state), tone(r.state)))
        val why = blocked(r)
        box?.isEnabled = why == null
        box?.hint = why ?: getString(R.string.chat_hint)
        go?.isEnabled = why == null
        go?.alpha = if (why == null) 1f else 0.35f
        bar?.visibility = if (r == null) View.GONE else View.VISIBLE
    }

    // Why commands cannot go to this session, or null
    private fun blocked(r: AgentRun?): String? = when {
        r == null -> getString(R.string.session_gone)
        r.handle <= 0 -> getString(R.string.queue_old)
        !r.commands -> getString(R.string.queue_claude_only)
        !pc.queueOn -> getString(R.string.queue_off)
        else -> null
    }

    // Working, held for a reply (countdown), or idle with the reason a command waits
    private fun status() {
        val s = strip ?: return
        val r = run()
        if (r == null) { s.visibility = View.GONE; return }
        s.visibility = View.VISIBLE
        val now = System.currentTimeMillis()
        var hint: String? = null
        val main = when {
            r.wait == "held" && r.waitUntil > now -> getString(R.string.chat_held, left(r.waitUntil - now))
            r.state == "working" -> getString(R.string.chat_working, doing(r).ifEmpty { getString(R.string.state_working) })
            r.state == "waiting" -> getString(R.string.chat_terminal, brief(r.activity).ifEmpty { getString(R.string.state_waiting) })
            else -> {
                // Instant only with the reply hold on the laptop
                if (r.commands && !pc.replyOn) hint = getString(R.string.chat_idle_hint)
                getString(R.string.chat_idle)
            }
        }
        if (stripMain?.text?.toString() != main) stripMain?.text = main
        stripHint?.text = hint.orEmpty()
        stripHint?.visibility = if (hint == null) View.GONE else View.VISIBLE
    }

    private fun left(ms: Long): String {
        val secs = ((ms + 999) / 1000).toInt()
        return "%d:%02d".format(secs / 60, secs % 60)
    }

    // "Bash · git status": the tool from the newest chip when it matches what the laptop says it does
    private fun doing(r: AgentRun): String {
        val what = brief(r.activity)
        val chip = lines.lastOrNull()?.takeIf { it.role == "tool" }?.text.orEmpty()
        val tool = chip.substringBefore(" · ", "")
        val rest = flat(chip.substringAfter(" · ", "")).removeSuffix("…")
        val act = flat(r.activity)
        val same = tool.isNotEmpty() && tool.length <= 24 && ' ' !in tool && rest.isNotEmpty() && act.isNotEmpty() &&
            (act.startsWith(rest.take(16)) || rest.startsWith(act.take(16)))
        return if (same) "$tool · $what" else what
    }

    private fun send() {
        val r = run() ?: return
        blocked(r)?.let { toast(it); return }
        val text = typed.trim()
        if (text.isEmpty()) { toast(getString(R.string.done_reply_empty)); return }
        if (r.waiting.size >= QUEUE_MAX) { toast(getString(R.string.queue_full)); return }
        // Makes the agent act: fingerprint or screen lock first
        sent = true
        startActivity(Intent(this, Confirm::class.java).putExtra(Confirm.ID, r.handle).putExtra(Confirm.QUEUE, text).putExtra(Confirm.WHAT, text))
    }

    override fun build() {
        seen = stamp()
        chrome()
        val r = run()
        if (r == null) {
            empty(Icon.Code, getString(R.string.session_gone), null)
            return
        }
        val now = System.currentTimeMillis()
        val rules = r.similar.filter { it.second > now }
        if (rules.isNotEmpty()) note(getString(R.string.session_similar) + ": " +
            rules.joinToString(" · ") { (what, until) -> what + " (" + getString(R.string.similar_left, ((until - now + 59_999) / 60_000).toInt()) + ")" })
        when {
            !r.commands -> note(getString(R.string.chat_claude_only))
            pc.pv in 1 until CHAT_PV -> note(getString(R.string.chat_old))
            off -> note(getString(R.string.chat_off))
            loaded && lines.isEmpty() && r.queue.isEmpty() -> empty(Icon.Chat, getString(R.string.chat_empty), null)
            more -> note(getString(R.string.chat_more))
        }
        // Same speaker in a row: one group, close together, the time under its last line
        var last = ""
        for ((i, l) in lines.withIndex()) {
            val g = side(l.role)
            val space = gap(last, g)
            when (l.role) {
                "tool" -> chipLine(l.text, "c.${l.seq}", space)
                "user", "phone" -> bubble(l.text, true, false, null, "c.${l.seq}", space, seq = l.seq)
                else -> bubble(l.text, false, false, null, "c.${l.seq}", space, seq = l.seq, md = true)
            }
            val next = lines.getOrNull(i + 1)
            if (next == null || side(next.role) != g) footer(l)
            last = g
        }
        // Sent ones show until the conversation has them
        val said = lines.filter { it.role == "phone" || it.role == "user" }.map { it.text.trim() }.toSet()
        for (q in r.queue) {
            if (q.sent && q.text.trim() in said) continue
            val caption = if (q.sent) getString(R.string.chat_sent) else getString(R.string.chat_pending)
            bubble(q.text, true, true, caption + " · " + Words.time(if (q.sent && q.sentAt > 0) q.sentAt else q.at, this), "q.${q.id}",
                if (last == "q") 6f else gap(last, "q"), if (q.sent) null else ({ pc.cancelQueued(q.id) }))
            last = "q"
        }
    }

    // Groups: the agent (text and tools), what was typed at the terminal, what came from the phone
    private fun side(role: String) = when (role) {
        "assistant", "tool" -> "a"
        "phone" -> "p"
        else -> "u"
    }

    // Wider gap where the speaker changes
    private fun gap(last: String, now: String) = if (last.isEmpty()) 8f else if (last == now) 3f else 14f

    // Small time (and "from phone") under the last line of a group
    private fun footer(l: ChatLine) {
        val parts = ArrayList<String>()
        if (l.role == "phone") parts.add(getString(R.string.chat_from_phone))
        if (l.at > 0) parts.add(Words.time(l.at, this))
        if (parts.isEmpty()) return
        val mine = l.role == "user" || l.role == "phone"
        col.addView(small(parts.joinToString(" · ")).apply { textSize = 11.5f; setPadding(dpi(4f), 0, dpi(4f), 0) },
            LinearLayout.LayoutParams(WRAP_CONTENT, WRAP_CONTENT).apply { topMargin = dpi(3f); gravity = if (mine) Gravity.END else Gravity.START })
    }

    private val bubbleMax get() = (minOf(resources.displayMetrics.widthPixels - dpi(40f), dpi(600f)) * 0.85f).toInt()

    private fun openLink(url: String) {
        // Only web links are made clickable (Md)
        try { startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(url)).addCategory(Intent.CATEGORY_BROWSABLE)) } catch (e: Exception) {}
    }

    // Bubble: mine on the right (ink), the agent's on the left (card, light Markdown); pending ones grey.
    // Long ones (seq >= 0) fold to FOLD lines with a toggle.
    private fun bubble(s: String, mine: Boolean, pending: Boolean, caption: String?, key: String, space: Float, cancel: (() -> Unit)? = null,
                       seq: Long = -1L, md: Boolean = false) {
        val wrap = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = if (mine) Gravity.END else Gravity.START
            tag = key
        }
        val r = dp(18f)
        val tail = dp(6f)
        val most = bubbleMax
        var full = false
        val t = text("", 15f, if (mine && !pending) paper else if (pending) sub else ink).apply {
            setLineSpacing(0f, 1.15f)
            maxWidth = most
            setPadding(dpi(14f), dpi(10f), dpi(14f), dpi(10f))
            background = GradientDrawable().apply {
                setColor(if (pending) fill else if (mine) ink else card)
                // Corner nearest the speaker is tighter
                val rtl = resources.configuration.layoutDirection == View.LAYOUT_DIRECTION_RTL
                val endTop = mine != rtl
                cornerRadii = if (endTop) floatArrayOf(r, r, tail, tail, r, r, r, r) else floatArrayOf(tail, tail, r, r, r, r, r, r)
            }
        }
        if (md) {
            val m = Md(t.paint, fill, sub, dp(1f)) { openLink(it) }
            t.text = m.render(s)
            full = m.structured
            t.setTextIsSelectable(true)
            if (m.links) t.movementMethod = LinkMovementMethod.getInstance()
        } else {
            t.text = s
            t.setTextIsSelectable(true)
        }
        wrap.addView(t, LinearLayout.LayoutParams(if (full) most else WRAP_CONTENT, WRAP_CONTENT))
        // Fold: measured here, before layout, so the page does not jump
        if (seq >= 0 && (s.length > FOLD_CHARS || s.count { it == '\n' } >= FOLD - 1)) {
            t.measure(View.MeasureSpec.makeMeasureSpec(most, if (full) View.MeasureSpec.EXACTLY else View.MeasureSpec.AT_MOST),
                View.MeasureSpec.makeMeasureSpec(0, View.MeasureSpec.UNSPECIFIED))
            if (t.lineCount > FOLD) {
                if (seq !in opened) t.maxLines = FOLD
                val fold = text(getString(if (seq in opened) R.string.chat_show_less else R.string.chat_show_all), 13f, ink, bold = true)
                fold.setPadding(dpi(6f), dpi(6f), dpi(6f), dpi(6f))
                fold.background = ripple(null, 10f)
                fold.setOnClickListener {
                    val whole = seq !in opened
                    if (whole) opened.add(seq) else opened.remove(seq)
                    t.maxLines = if (whole) Int.MAX_VALUE else FOLD
                    fold.text = getString(if (whole) R.string.chat_show_less else R.string.chat_show_all)
                }
                wrap.addView(fold, LinearLayout.LayoutParams(WRAP_CONTENT, WRAP_CONTENT).apply { topMargin = dpi(1f) })
            }
        }
        if (caption != null) {
            val line = LinearLayout(this).apply { gravity = Gravity.CENTER_VERTICAL }
            line.addView(small(caption).apply { textSize = 12f })
            if (cancel != null) line.addView(ImageView(this).apply {
                setImageDrawable(IconDrawable(Icon.Close, sub, dpi(14f)))
                scaleType = ImageView.ScaleType.CENTER
                contentDescription = getString(R.string.cancel) + ", " + s.take(60)
                background = ripple(null, 18f)
                press(18f, ink) { cancel() }
            }, LinearLayout.LayoutParams(dpi(36f), dpi(36f)).apply { marginStart = dpi(2f) })
            wrap.addView(line, LinearLayout.LayoutParams(WRAP_CONTENT, WRAP_CONTENT).apply { topMargin = dpi(if (cancel != null) 0f else 3f) })
        }
        col.addView(wrap, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT).apply { topMargin = dpi(space) })
    }

    // What the agent ran: one small grey line
    private fun chipLine(s: String, key: String, space: Float) {
        val t = text(s, 12.5f, sub).apply {
            tag = key
            setSingleLine(true)
            ellipsize = TextUtils.TruncateAt.END
            maxWidth = bubbleMax
            setPadding(dpi(10f), dpi(4f), dpi(12f), dpi(4f))
            setCompoundDrawablesRelative(IconDrawable(Icon.Code, sub, dpi(13f)).apply { setBounds(0, 0, dpi(13f), dpi(13f)) }, null, null, null)
            compoundDrawablePadding = dpi(6f)
            gravity = Gravity.CENTER_VERTICAL
            background = GradientDrawable().apply { setColor(fill); cornerRadius = dp(10f) }
        }
        col.addView(t, LinearLayout.LayoutParams(WRAP_CONTENT, WRAP_CONTENT).apply { topMargin = dpi(space); gravity = Gravity.START })
    }

    companion object {
        const val HANDLE = "handle"
        const val PROJECT = "project"

        // The chat page of one session (home rows, the island, notifications)
        fun open(c: Context, handle: Int, project: String = "") {
            val i = Intent(c, SessionPage::class.java).putExtra(HANDLE, handle).putExtra(PROJECT, project)
            if (c !is android.app.Activity) i.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            c.startActivity(i)
        }
        // Same cap as the desktop
        private const val QUEUE_MAX = 5
        // Laptops that answer {chat}
        private const val CHAT_PV = 5
        private const val POLL_MS = 2000L
        // A whole read every so many polls (a new transcript after /clear)
        private const val FULL_EVERY = 15
        private const val KEEP = 300
        private const val BOX_ID = 0x5E5501
        // Long bubbles fold to this many lines; shorter texts are not measured
        private const val FOLD = 12
        private const val FOLD_CHARS = 280
        // Status strip: the summary after the tool name
        private const val BRIEF = 40

        private val SPACES = Regex("\\s+")
        // C:\a\b\c.txt, \\host\share\x, /a/b/c, ~/a/b: to the last part (cmd /c, URLs left alone)
        private val PATH = Regex("""(?<![\w:/.\\])(?:[A-Za-z]:[\\/]|\\\\|~?/)(?:[^\s"'`;|&<>]+[\\/])+[^\s"'`;|&<>]*""")

        fun flat(s: String) = s.replace(SPACES, " ").trim()

        // One short line for the status strip: spaces collapsed, paths to their last part, at most BRIEF chars
        fun brief(s: String): String {
            var t = flat(s.replace("\\\"", "\""))
            t = PATH.replace(t) { m ->
                val v = m.value.trimEnd('\\', '/')
                v.substring(maxOf(v.lastIndexOf('\\'), v.lastIndexOf('/')) + 1).ifEmpty { m.value }
            }
            return if (t.length > BRIEF) t.take(BRIEF).trimEnd() + "…" else t
        }

        // Chip colour: 1 busy, 2 needs you, 0 quiet
        fun tone(s: String) = when (s) {
            "working" -> 1
            "waiting" -> 2
            else -> 0
        }

        fun state(c: Context, s: String) = when (s) {
            "working" -> c.getString(R.string.state_working)
            "waiting" -> c.getString(R.string.state_waiting)
            "done" -> c.getString(R.string.state_done)
            "ready" -> c.getString(R.string.state_ready)
            // Restored after a desktop restart: commands wait for the session's next use
            "idle" -> c.getString(R.string.state_idle)
            else -> s
        }
    }
}

// Light Markdown for the agent's bubbles, as spans on one TextView (selectable, foldable): **bold**,
// *italic*, `code`, fenced blocks, lists with hanging indent, headings, quotes, tables, http(s) links.
private class Md(private val paint: TextPaint, private val tint: Int, private val quiet: Int, private val dp: Float, private val go: (String) -> Unit) {
    // Lists, code, quotes, tables: the bubble takes its full width (margins would wrap early otherwise)
    var structured = false
    var links = false
    private val out = SpannableStringBuilder()

    fun render(src: String): CharSequence {
        val lines = src.replace("\r\n", "\n").split('\n')
        var i = 0
        var blank = false
        while (i < lines.size) {
            val line = lines[i].trimEnd()
            val lead = line.trimStart()
            if (lead.startsWith("```") || lead.startsWith("~~~")) {
                val fence = lead.substring(0, 3)
                val body = ArrayList<String>()
                i++
                while (i < lines.size && !lines[i].trimStart().startsWith(fence)) { body.add(lines[i].trimEnd()); i++ }
                // Past the closing fence (or the end)
                i++
                codeBlock(body.joinToString("\n").trim('\n'))
                blank = false
                continue
            }
            if (lead.startsWith("|") && i + 1 < lines.size && rule(lines[i + 1])) {
                val rows = ArrayList<List<String>>()
                rows.add(cells(lead))
                i += 2
                while (i < lines.size && lines[i].trimStart().startsWith("|")) { rows.add(cells(lines[i].trimStart())); i++ }
                table(rows)
                blank = false
                continue
            }
            if (lead.isEmpty()) {
                // One empty line between paragraphs, however many there were
                if (!blank && out.isNotEmpty()) out.append('\n')
                blank = true
            } else {
                para(line)
                blank = false
            }
            i++
        }
        while (out.isNotEmpty() && out[out.length - 1] == '\n') out.delete(out.length - 1, out.length)
        return out
    }

    // Each block on its own line; a blank line before it has added one more
    private fun next() { if (out.isNotEmpty()) out.append('\n') }

    private fun span(what: Any, start: Int) { if (out.length > start) out.setSpan(what, start, out.length, Spanned.SPAN_EXCLUSIVE_EXCLUSIVE) }

    private fun para(line: String) {
        next()
        val start = out.length
        val lead = line.trimStart()
        val depth = minOf((line.length - lead.length) / 2, 3)
        val head = HEAD.matchEntire(lead)
        val bullet = BULLET.matchEntire(lead)
        val number = NUMBER.matchEntire(lead)
        when {
            head != null -> {
                inline(head.groupValues[2])
                span(StyleSpan(Typeface.BOLD), start)
                span(RelativeSizeSpan(when (head.groupValues[1].length) { 1 -> 1.25f; 2 -> 1.15f; else -> 1.05f }), start)
            }
            RULE.matches(lead) -> {
                out.append("———")
                span(ForegroundColorSpan(quiet), start)
            }
            lead.startsWith(">") -> {
                structured = true
                inline(lead.substring(1).trimStart())
                span(QuoteSpan(quiet), start)
            }
            bullet != null || number != null -> {
                structured = true
                val mark = if (bullet != null) "•  " else number!!.groupValues[1] + ".  "
                val rest = if (bullet != null) bullet.groupValues[1] else number!!.groupValues[2]
                val indent = (depth * 16 * dp).toInt()
                out.append(mark)
                inline(rest)
                // Wrapped lines start under the text, not under the mark
                span(LeadingMarginSpan.Standard(indent, indent + paint.measureText(mark).toInt()), start)
            }
            else -> inline(lead)
        }
    }

    private fun inline(s: String) {
        var i = 0
        while (i < s.length) {
            val c = s[i]
            if (c == '\\' && i + 1 < s.length && s[i + 1] in ESCAPED) { out.append(s[i + 1]); i += 2; continue }
            if (c == '`') {
                val e = s.indexOf('`', i + 1)
                if (e > i + 1) {
                    val st = out.length
                    out.append(s, i + 1, e)
                    span(TypefaceSpan("monospace"), st)
                    span(RelativeSizeSpan(0.9f), st)
                    span(BackgroundColorSpan(tint), st)
                    i = e + 1
                    continue
                }
            }
            if ((c == '*' || c == '_') && s.startsWith("$c$c", i) && i + 2 < s.length && !s[i + 2].isWhitespace()) {
                val e = s.indexOf("$c$c", i + 2)
                if (e > i + 2 && !s[e - 1].isWhitespace()) {
                    val st = out.length
                    inline(s.substring(i + 2, e))
                    span(StyleSpan(Typeface.BOLD), st)
                    i = e + 2
                    continue
                }
            }
            if ((c == '*' || c == '_') && i + 1 < s.length && !s[i + 1].isWhitespace() && s[i + 1] != c && (c == '*' || i == 0 || !s[i - 1].isLetterOrDigit())) {
                val e = closer(s, c, i + 1)
                if (e > 0) {
                    val st = out.length
                    inline(s.substring(i + 1, e))
                    span(StyleSpan(Typeface.ITALIC), st)
                    i = e + 1
                    continue
                }
            }
            if (c == '[') {
                val mid = s.indexOf("](", i + 1)
                val end = if (mid > i) s.indexOf(')', mid + 2) else -1
                if (mid > i + 1 && end > mid + 2 && s.indexOf('[', i + 1).let { it < 0 || it > mid }) {
                    val url = s.substring(mid + 2, end).trim()
                    val st = out.length
                    inline(s.substring(i + 1, mid))
                    if (web(url) && ' ' !in url) link(url, st)
                    i = end + 1
                    continue
                }
            }
            if ((s.startsWith("https://", i) || s.startsWith("http://", i)) && (i == 0 || !s[i - 1].isLetterOrDigit())) {
                var e = i
                while (e < s.length && !s[e].isWhitespace() && s[e] !in URL_STOP) e++
                while (e > i && s[e - 1] in URL_TAIL) e--
                val url = s.substring(i, e)
                if (url.length > 8) {
                    val st = out.length
                    out.append(url)
                    link(url, st)
                    i = e
                    continue
                }
            }
            out.append(c)
            i++
        }
    }

    // Closing * or _ of an italic run: not after a space; _ not inside a word
    private fun closer(s: String, c: Char, from: Int): Int {
        var j = s.indexOf(c, from + 1)
        while (j > 0) {
            val after = j + 1 < s.length && (s[j + 1] == c || (c == '_' && s[j + 1].isLetterOrDigit()))
            if (!s[j - 1].isWhitespace() && !after) return j
            j = s.indexOf(c, j + 1)
        }
        return -1
    }

    private fun web(url: String) = url.startsWith("https://") || url.startsWith("http://")

    private fun link(url: String, st: Int) {
        if (out.length <= st) return
        links = true
        span(ChatLink(url, go), st)
    }

    private fun codeBlock(body: String) {
        structured = true
        next()
        val st = out.length
        out.append(body.ifEmpty { " " })
        span(TypefaceSpan("monospace"), st)
        span(RelativeSizeSpan(0.88f), st)
        span(Block(tint), st)
        span(LeadingMarginSpan.Standard((8 * dp).toInt()), st)
    }

    private fun table(rows: List<List<String>>) {
        structured = true
        val plain = rows.map { r -> r.map { it.replace("**", "").replace("__", "").replace("`", "") } }
        val cols = plain.maxOf { it.size }
        val widths = (0 until cols).map { c -> plain.maxOf { it.getOrNull(c)?.length ?: 0 } }
        if (widths.sum() + 3 * (cols - 1) <= TABLE_MONO) {
            // Narrow: aligned columns in monospace
            next()
            val st = out.length
            plain.forEachIndexed { k, r ->
                if (k > 0) out.append('\n')
                val ls = out.length
                out.append((0 until cols).joinToString(" │ ") { c -> (r.getOrNull(c) ?: "").padEnd(widths[c]) }.trimEnd())
                if (k == 0) span(StyleSpan(Typeface.BOLD), ls)
            }
            span(TypefaceSpan("monospace"), st)
            span(RelativeSizeSpan(0.88f), st)
            return
        }
        // Wide: one row per line, cells with · between
        rows.forEachIndexed { k, r ->
            next()
            val ls = out.length
            r.forEachIndexed { c, cell ->
                if (c > 0) out.append("  ·  ")
                inline(cell)
            }
            if (k == 0) span(StyleSpan(Typeface.BOLD), ls)
        }
    }

    private fun rule(line: String): Boolean {
        val t = line.trim()
        return t.contains('-') && t.contains('|') && t.all { it == '|' || it == ':' || it == '-' || it == ' ' }
    }

    private fun cells(lead: String) = lead.trim().removePrefix("|").removeSuffix("|").split('|').map { it.trim() }

    companion object {
        private val HEAD = Regex("(#{1,6})\\s+(.*)")
        private val BULLET = Regex("[-*+]\\s+(.*)")
        private val NUMBER = Regex("(\\d{1,3})[.)]\\s+(.*)")
        private val RULE = Regex("([-*_])(\\s*\\1){2,}")
        private const val ESCAPED = "\\`*_[]()#+-.!|>~"
        private const val URL_STOP = "<>\"'`)]"
        private const val URL_TAIL = ".,;:!?"
        // Widest table drawn as aligned columns (characters)
        private const val TABLE_MONO = 34
    }
}

// Code block: a tinted band behind every line of it
private class Block(private val color: Int) : LineBackgroundSpan {
    override fun drawBackground(canvas: Canvas, paint: Paint, left: Int, right: Int, top: Int, baseline: Int, bottom: Int,
                                text: CharSequence, start: Int, end: Int, lineNumber: Int) {
        val old = paint.color
        paint.color = color
        canvas.drawRect(left.toFloat(), top.toFloat(), right.toFloat(), bottom.toFloat(), paint)
        paint.color = old
    }
}

// Web link in the text colour, underlined
private class ChatLink(private val url: String, private val go: (String) -> Unit) : ClickableSpan() {
    override fun onClick(widget: View) = go(url)

    override fun updateDrawState(ds: TextPaint) { ds.isUnderlineText = true }
}
