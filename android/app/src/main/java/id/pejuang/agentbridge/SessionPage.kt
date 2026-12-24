package id.pejuang.agentbridge

import android.content.Context
import android.content.Intent
import android.graphics.drawable.GradientDrawable
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.text.Editable
import android.text.InputType
import android.text.TextUtils
import android.text.TextWatcher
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
                val main = text("", 14f, ink).apply { setLineSpacing(0f, 1.1f) }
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
            r.state == "working" -> getString(R.string.chat_working, r.activity.ifEmpty { getString(R.string.state_working) })
            r.state == "waiting" -> getString(R.string.chat_terminal, r.activity.ifEmpty { getString(R.string.state_waiting) })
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
        var last = ""
        for (l in lines) {
            when (l.role) {
                "tool" -> chipLine(l.text, "c.${l.seq}", last == "tool")
                "user", "phone" -> bubble(l.text, true, false, if (l.role == "phone") getString(R.string.chat_from_phone) else null, "c.${l.seq}", gap(last, "user"))
                else -> bubble(l.text, false, false, null, "c.${l.seq}", gap(last, "assistant"))
            }
            last = if (l.role == "phone") "user" else l.role
        }
        // Sent ones show until the conversation has them
        val said = lines.filter { it.role == "phone" || it.role == "user" }.map { it.text.trim() }.toSet()
        for (q in r.queue) {
            if (q.sent && q.text.trim() in said) continue
            val caption = if (q.sent) getString(R.string.chat_sent) else getString(R.string.chat_pending)
            bubble(q.text, true, true, caption + " · " + Words.time(if (q.sent && q.sentAt > 0) q.sentAt else q.at, this), "q.${q.id}",
                gap(last, "user"), if (q.sent) null else ({ pc.cancelQueued(q.id) }))
            last = "user"
        }
    }

    // Wider gap where the speaker changes
    private fun gap(last: String, now: String) = if (last.isEmpty()) 8f else if (last == now) 4f else 14f

    // Bubble: mine on the right (ink), the agent's on the left (card); pending ones grey
    private fun bubble(s: String, mine: Boolean, pending: Boolean, caption: String?, key: String, space: Float, cancel: (() -> Unit)? = null) {
        val wrap = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = if (mine) Gravity.END else Gravity.START
            tag = key
        }
        val r = dp(18f)
        val tail = dp(6f)
        val t = text(s, 15f, if (mine && !pending) paper else if (pending) sub else ink).apply {
            setTextIsSelectable(true)
            setLineSpacing(0f, 1.15f)
            maxWidth = (minOf(resources.displayMetrics.widthPixels, dpi(600f)) * 0.8f).toInt()
            setPadding(dpi(14f), dpi(9f), dpi(14f), dpi(10f))
            background = GradientDrawable().apply {
                setColor(if (pending) fill else if (mine) ink else card)
                // Corner nearest the speaker is tighter
                val rtl = resources.configuration.layoutDirection == View.LAYOUT_DIRECTION_RTL
                val endTop = mine != rtl
                cornerRadii = if (endTop) floatArrayOf(r, r, tail, tail, r, r, r, r) else floatArrayOf(tail, tail, r, r, r, r, r, r)
            }
        }
        wrap.addView(t, LinearLayout.LayoutParams(WRAP_CONTENT, WRAP_CONTENT))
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
    private fun chipLine(s: String, key: String, follows: Boolean) {
        val t = text(s, 12.5f, sub).apply {
            tag = key
            maxLines = 1
            ellipsize = TextUtils.TruncateAt.END
            maxWidth = (minOf(resources.displayMetrics.widthPixels, dpi(600f)) * 0.85f).toInt()
            setPadding(dpi(10f), dpi(4f), dpi(12f), dpi(4f))
            setCompoundDrawablesRelative(IconDrawable(Icon.Code, sub, dpi(13f)).apply { setBounds(0, 0, dpi(13f), dpi(13f)) }, null, null, null)
            compoundDrawablePadding = dpi(6f)
            gravity = Gravity.CENTER_VERTICAL
            background = GradientDrawable().apply { setColor(fill); cornerRadius = dp(10f) }
        }
        col.addView(t, LinearLayout.LayoutParams(WRAP_CONTENT, WRAP_CONTENT).apply { topMargin = dpi(if (follows) 3f else 8f); gravity = Gravity.START })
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
