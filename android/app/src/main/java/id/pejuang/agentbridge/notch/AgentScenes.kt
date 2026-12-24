// Adapted from Tepi (MIT)
package id.pejuang.agentbridge.notch

import android.content.Intent
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.RectF
import android.graphics.Typeface
import android.os.Handler
import android.os.SystemClock
import android.text.StaticLayout
import android.text.TextPaint
import id.pejuang.agentbridge.AgentAsk
import id.pejuang.agentbridge.AgentDone
import id.pejuang.agentbridge.AskQuestion
import id.pejuang.agentbridge.AskState
import id.pejuang.agentbridge.Confirm
import id.pejuang.agentbridge.Finished
import id.pejuang.agentbridge.Icon
import id.pejuang.agentbridge.shortModel
import id.pejuang.agentbridge.Pc
import id.pejuang.agentbridge.R
import id.pejuang.agentbridge.Request
import kotlin.math.min

private val AMBER = Color.rgb(255, 159, 10)

// Camera gap plus the rounded end
private const val SIDE_DP = 26f
// Project name beside the lens, at most
private const val MAX_TEXT_DP = 84f

// Context bar colour: calm, then amber, then red
internal fun ctxColor(ui: Ui, pct: Int) = when {
    pct >= 90 -> Color.rgb(255, 69, 58)
    pct >= 75 -> AMBER
    else -> ui.ink
}

// Short text beside the camera, sized to its words
private fun textWing(ui: Ui, s: String) = (ui.wide(s, ui.compact) + ui.dp(SIDE_DP)).coerceIn(ui.dp(40f), ui.dp(110f))

// Right-aligned, cut only when too long
private fun tail(ui: Ui, c: Canvas, s: String, r: RectF, a: Float) =
    ui.text(c, s, ui.compact, r.right - min(ui.wide(s, ui.compact), r.width()), ui.baseline(ui.compact, r.centerY()), r.width(), a)

// Laptop in a round tile, title and meta beside it (36 dp row)
private fun head(ui: Ui, c: Canvas, r: RectF, tmp: RectF, title: String, meta: String, a: Float) {
    tmp.set(r.left, r.top, r.left + ui.dp(36f), r.top + ui.dp(36f))
    ui.fill(c, tmp, ui.dp(18f), ui.fill, a)
    ui.icon(c, Icon.Laptop, tmp.centerX(), tmp.centerY(), ui.dp(18f), ui.ink, a)
    val tx = tmp.right + ui.s12
    if (meta.isEmpty()) { ui.text(c, title, ui.title, tx, ui.baseline(ui.title, tmp.centerY()), r.right - tx, a); return }
    ui.text(c, title, ui.title, tx, r.top + ui.dp(15f), r.right - tx, a)
    ui.text(c, meta, ui.body, tx, r.top + ui.dp(32f), r.right - tx, a)
}

// Permission request, question or plan from a laptop agent
class AskScene(host: Host, private val pc: Pc) : Scene(host) {
    override val id = "agent"
    override val priority = 100
    private val taps = Taps()
    private val tmp = RectF()
    private val mono = TextPaint(Paint.ANTI_ALIAS_FLAG).apply { typeface = Typeface.MONOSPACE }
    private val asked = Block(6)
    private val planned = Block(8)
    private val question = Block(4)

    // Texts of the request on screen
    private var ask: AgentAsk? = null
    private var count = 0
    private var title = ""
    private var meta = ""
    private var flags = ""
    private var waiting = ""
    // Question page on the card
    private var page = 0
    // Made small: this prompt stays a pill until it changes
    private var small = -1

    // The full page already shows this prompt: stay out of its way
    private fun open() = pc.asks.filter { !AskState.showing(it) }

    override fun live() = open().isNotEmpty()
    override fun card() = load()?.let { it.id != small } == true
    override fun shrinks() = true
    override fun grows() = true
    override fun grow() { small = -1 }
    override fun dismiss() { small = load()?.id ?: -1 }

    private fun load(): AgentAsk? {
        val all = open()
        val it = all.firstOrNull()
        if (it === ask && all.size == count) return it
        val was = ask
        if (it == null || was == null || AskState.keyOf(it) != AskState.keyOf(was)) page = 0
        ask = it
        count = all.size
        if (it == null) return null
        val c = host.ctx
        title = when {
            it.question -> c.getString(R.string.agent_question, it.agent)
            it.isPlan -> c.getString(R.string.agent_plan, it.agent)
            else -> c.getString(R.string.agent_asks, it.agent, it.tool)
        } + if (count > 1) "  +${count - 1}" else ""
        meta = listOf(it.project, it.note).filter { s -> s.isNotEmpty() }.joinToString(" · ")
        flags = it.flags.joinToString(" · ")
        waiting = c.resources.getQuantityString(R.plurals.island_waiting_short, count, count)
        return it
    }

    // Small: amber laptop, how many wait
    override fun wing() = textWing(ui, if (load() == null) "" else waiting)

    override fun drawCompact(c: Canvas, left: RectF, right: RectF, a: Float) {
        if (load() == null) return
        val s = min(left.height(), ui.dp(20f))
        ui.icon(c, Icon.Laptop, left.left + s / 2, left.centerY(), s, AMBER, a)
        tail(ui, c, waiting, right, a)
    }

    // Follows the font size
    private fun body(ask: AgentAsk, w: Float): StaticLayout {
        mono.color = ui.ink
        mono.textSize = ui.sp(11f)
        return when {
            ask.question -> question.of(ask.questions[page.coerceIn(0, ask.questions.size - 1)].question, mono, w.toInt())
            ask.isPlan -> planned.of(ask.plan.ifEmpty { ask.detail }, mono, (w - ui.s24).toInt())
            else -> asked.of(ask.key.ifEmpty { ask.detail }, mono, (w - ui.s24).toInt())
        }
    }

    // Back to the prompt in the terminal, under the buttons
    private fun term() = ui.s4 + ui.dp(32f)

    override fun panelHeight(w: Float): Float {
        val it = load() ?: return 0f
        if (it.question) return askHeight(it, w)
        return ui.dp(36f) + ui.s12 + body(it, w).height + ui.s20 + (if (flags.isEmpty() || it.isPlan) 0f else ui.dp(16f)) + ui.s12 + ui.btnH + term()
    }

    override fun drawPanel(c: Canvas, r: RectF, a: Float) {
        taps.clear()
        val it = load() ?: return
        head(ui, c, r, tmp, title, meta, a)
        if (it.question) { drawAsk(c, r, it, a); return }
        var y = r.top + ui.dp(36f) + ui.s12
        val l = body(it, r.width())
        // The whole text on the full page
        val block = taps.add(READ, r.left, y, r.right, y + l.height + ui.s20)
        ui.fill(c, block, ui.dp(10f), ui.fill, a)
        l.drawAt(c, r.left + ui.s12, y + ui.dp(10f), a)
        y = block.bottom
        if (it.isPlan) {
            y += ui.s12
            ui.button(c, taps.slot(ui, KEEP, r, y, 0, 2), host.ctx.getString(R.string.plan_keep), a, false, Icon.Note)
            // Only a plan shown whole can be approved here
            if (it.planCut) ui.button(c, taps.slot(ui, READ, r, y, 1, 2), host.ctx.getString(R.string.plan_read), a, true, Icon.Eye)
            else ui.button(c, taps.slot(ui, APPROVE, r, y, 1, 2), host.ctx.getString(R.string.plan_approve), a, true, Icon.Check)
            terminal(c, r, y + ui.btnH, a)
            return
        }
        if (flags.isNotEmpty()) { ui.text(c, flags, ui.small, r.left, y + ui.dp(13f), r.width(), a); y += ui.dp(16f) }
        y += ui.s12
        // Nobody allows what the card cannot show
        val whole = it.brief && !it.cut && l.lineCount > 0 && l.getEllipsisCount(l.lineCount - 1) == 0
        // Laptop protocol 3: "similar" between Deny and Allow
        val similar = whole && it.similar.isNotEmpty() && it.risk.isEmpty()
        // The exact same request for the rest of the session
        val always = whole && it.canAlways
        val of = 2 + (if (similar) 1 else 0) + (if (always) 1 else 0)
        var at = 0
        ui.button(c, taps.slot(ui, DENY, r, y, at++, of), host.ctx.getString(R.string.deny), a, false, Icon.Close)
        if (similar) ui.button(c, taps.slot(ui, SIMILAR, r, y, at++, of), host.ctx.getString(R.string.similar_short), a, false)
        if (always) ui.button(c, taps.slot(ui, ALWAYS, r, y, at++, of), host.ctx.getString(R.string.always_short), a, false)
        val go = taps.slot(ui, if (whole) ALLOW else READ, r, y, at, of)
        if (whole) ui.button(c, go, host.ctx.getString(R.string.allow), a, true, Icon.Check)
        else ui.button(c, go, host.ctx.getString(R.string.request_read), a, true, Icon.Eye)
        terminal(c, r, y + ui.btnH, a)
    }

    private fun terminal(c: Canvas, r: RectF, y: Float, a: Float) {
        val b = taps.add(TERM, r.left, y + ui.s4, r.right, y + term())
        ui.centered(c, host.ctx.getString(R.string.ask_terminal), ui.body, b.centerX(), b.centerY(), b.width() - ui.s16, a)
    }

    override fun tap(x: Float, y: Float): Boolean {
        val it = load() ?: return false
        val id = taps.at(ui, x, y)
        if (id == Taps.NONE) return false
        host.haptic()
        val c = host.ctx
        if (it.question) {
            val q = it.questions[page.coerceIn(0, it.questions.size - 1)]
            when {
                id >= OPT -> AskState.toggle(q, id - OPT)
                id == OFF -> {}
                id == PREV -> if (page > 0) page--
                id == NEXT -> if (page < it.questions.size - 1) page++
                id == SEND -> AskState.answers(it)?.let { map -> pc.answer(it.id, map); AskState.forget(it) }
                id == DENY -> pc.decide(it.id, "deny")
                id == TERM -> pc.terminal(it.id)
                // More options than fit: the full page
                id == OTHER && cut -> request(it)
                // Own words, typed right on the island
                id == OTHER -> host.input(c.getString(R.string.ask_other), AskState.other(q)) { t ->
                    if (t != null) {
                        AskState.setOther(q, t)
                        if (!q.multi && t.isNotBlank()) AskState.picked(q).clear()
                    }
                    host.refresh()
                }
                else -> request(it)
            }
            host.refresh()
            return true
        }
        when (id) {
            DENY -> pc.decide(it.id, "deny")
            TERM -> pc.terminal(it.id)
            READ -> request(it)
            SIMILAR -> host.open(Intent(c, Confirm::class.java).putExtra(Confirm.ID, it.id).putExtra(Confirm.WHAT, c.getString(R.string.similar_what, it.similar))
                .putExtra(Confirm.SIMILAR, true))
            ALWAYS -> host.open(Intent(c, Confirm::class.java).putExtra(Confirm.ID, it.id).putExtra(Confirm.WHAT, c.getString(R.string.always_what, it.key))
                .putExtra(Confirm.ALWAYS, true))
            APPROVE -> host.open(Intent(c, Confirm::class.java).putExtra(Confirm.ID, it.id).putExtra(Confirm.WHAT, c.getString(R.string.plan_approve))
                .putExtra(Confirm.PLAN, true))
            // Keep planning, with optional feedback typed on the island
            KEEP -> {
                val at = it.id
                host.input(c.getString(R.string.plan_feedback_hint), "") { t ->
                    if (t != null) pc.plan(at, false, t)
                    host.refresh()
                }
            }
            ALLOW -> host.open(Intent(c, Confirm::class.java).putExtra(Confirm.ID, it.id).putExtra(Confirm.WHAT, it.key))
        }
        host.refresh()
        return true
    }

    private fun request(a: AgentAsk) = host.open(Intent(host.ctx, Request::class.java).putExtra(Confirm.ID, a.id))

    override fun describe(): String {
        val it = load() ?: return ""
        return if (card()) "$title. ${if (it.question) it.questions.first().question else it.key}" else waiting
    }

    // Question card: options picked right on the island, like the laptop
    private fun row(q: AskQuestion) = ui.dp(if (q.options.any { o -> o.description.isNotEmpty() }) 46f else 38f)
    private fun otherRow() = ui.dp(34f)

    // Some options did not fit
    private var cut = false

    private fun askHeight(it: AgentAsk, w: Float): Float {
        val q = it.questions[page.coerceIn(0, it.questions.size - 1)]
        val h = ui.dp(36f) + ui.s12 + ui.dp(16f) + body(it, w).height + ui.s8 + q.options.size * row(q) + otherRow() + ui.s12 + ui.btnH + term()
        // Long lists still fit the screen; the full page has the rest
        return minOf(h, host.room)
    }

    private fun drawAsk(c: Canvas, r: RectF, it: AgentAsk, a: Float) {
        val n = it.questions.size
        page = page.coerceIn(0, n - 1)
        val q = it.questions[page]
        val chosen = AskState.picked(q)
        var y = r.top + ui.dp(36f) + ui.s12
        val hint = host.ctx.getString(if (q.multi) R.string.ask_pick_any else R.string.ask_pick_one)
        val head = listOf(q.header, hint).filter { s -> s.isNotEmpty() }.joinToString(" · ") + if (n > 1) "   ${page + 1}/$n" else ""
        ui.text(c, head, ui.small, r.left, y + ui.dp(11f), r.width(), a)
        y += ui.dp(16f)
        val l = body(it, r.width())
        l.drawAt(c, r.left, y, a)
        y += l.height + ui.s8
        val rh = row(q)
        // Keep the buttons on screen when the list is long
        val floor = r.bottom - term() - ui.btnH - ui.s12 - otherRow()
        var drawn = 0
        for ((oi, op) in q.options.withIndex()) {
            if (y + rh > floor + ui.s4) break
            drawn++
            val box = taps.add(OPT + oi, r.left, y, r.right, y + rh - ui.s4)
            val on = oi in chosen
            ui.fill(c, box, ui.dp(10f), if (on) ui.fillStrong else ui.fill, a)
            val cx = box.left + ui.dp(18f)
            val cy = box.centerY()
            val round = if (q.multi) ui.dp(4f) else ui.dp(8f)
            if (on) {
                tmp.set(cx - ui.dp(8f), cy - ui.dp(8f), cx + ui.dp(8f), cy + ui.dp(8f))
                ui.fill(c, tmp, round, ui.ink, a)
                ui.icon(c, Icon.Check, cx, cy, ui.dp(12f), ui.surface, a)
            } else {
                ui.stroke.color = ui.alpha(ui.faint, a)
                ui.stroke.strokeWidth = ui.dp(1.5f)
                tmp.set(cx - ui.dp(7.5f), cy - ui.dp(7.5f), cx + ui.dp(7.5f), cy + ui.dp(7.5f))
                c.drawRoundRect(tmp, round, round, ui.stroke)
            }
            val tx = cx + ui.dp(18f)
            val tw = box.right - tx - ui.s8
            if (op.description.isEmpty()) ui.text(c, op.label, ui.label, tx, ui.baseline(ui.label, cy), tw, a)
            else {
                ui.text(c, op.label, ui.label, tx, cy - ui.dp(2f), tw, a)
                ui.text(c, op.description, ui.small, tx, cy + ui.dp(12f), tw, a)
            }
            y += rh
        }
        cut = drawn < q.options.size
        // "Other": typed on the island; a long list opens the full page
        val typed = AskState.other(q).replace('\n', ' ').trim()
        val ob = taps.add(OTHER, r.left, y, r.right, y + otherRow() - ui.s4)
        ui.icon(c, Icon.Note, ob.left + ui.dp(18f), ob.centerY(), ui.dp(14f), ui.faint, a)
        val other = when {
            cut -> host.ctx.getString(R.string.island_all_options, q.options.size)
            typed.isEmpty() -> host.ctx.getString(R.string.ask_other) + "…"
            else -> "\u201C$typed\u201D"
        }
        ui.text(c, other, ui.body, ob.left + ui.dp(36f), ui.baseline(ui.body, ob.centerY()), ob.width() - ui.dp(42f), a)
        y = r.bottom - term() - ui.btnH
        // Deny, back, then next or send
        val of = if (n > 1) 3 else 2
        ui.button(c, taps.slot(ui, DENY, r, y, 0, of), host.ctx.getString(R.string.deny), a, false, Icon.Close)
        if (n > 1) ui.button(c, taps.slot(ui, if (page > 0) PREV else OFF, r, y, 1, of), "\u2039  ${page + 1}/$n", if (page > 0) a else a * 0.4f, false)
        if (page < n - 1) {
            val ok = AskState.value(q) != null
            ui.button(c, taps.slot(ui, if (ok) NEXT else OFF, r, y, of - 1, of), "\u203A", if (ok) a else a * 0.4f, ok)
        } else {
            val ready = AskState.ready(it)
            ui.button(c, taps.slot(ui, if (ready) SEND else OFF, r, y, of - 1, of), host.ctx.getString(R.string.ask_send), if (ready) a else a * 0.4f, true, Icon.Check)
        }
        terminal(c, r, y + ui.btnH, a)
    }

    private companion object {
        const val DENY = 0
        const val ALLOW = 1
        const val READ = 2
        const val PREV = 3
        const val NEXT = 4
        const val SEND = 5
        const val OTHER = 6
        const val OFF = 7
        const val SIMILAR = 8
        const val ALWAYS = 9
        const val TERM = 10
        const val KEEP = 11
        const val APPROVE = 12
        const val OPT = 100
    }
}

// Agents at work on the laptop: spinner and project beside the camera
class WorkScene(host: Host, private val pc: Pc) : Scene(host) {
    override val id = "work"
    override val priority = 40
    private val tmp = RectF()
    private var key = ""
    private var text = ""
    // Model and context beside the lens on the other side (protocol 6)
    private var side = ""
    private var pct = -1
    // Swiped away until another session starts or stops
    private var snoozed = ""

    private fun load(): Boolean {
        val busy = if (pc.online) pc.runs.filter { it.state == "working" } else emptyList()
        key = busy.joinToString("\u0001") { "${it.handle}:${it.project}" }
        if (busy.isEmpty()) { text = ""; side = ""; pct = -1; return false }
        val first = busy.first()
        text = first.project.ifEmpty { first.agent } + if (busy.size > 1) " +${busy.size - 1}" else ""
        pct = first.ctx?.pct ?: -1
        // Weekly plan use first when known, then context, each labelled so they are not mixed up
        val week = pc.quota?.sevenDay?.pct ?: -1
        side = listOf(shortModel(first.model).substringBefore(' '), if (week >= 0) "7h $week%" else "", if (pct >= 0) "ctx $pct%" else "").filter { it.isNotEmpty() }.joinToString(" · ")
        return true
    }

    // Spinner and project on the left, model and context on the right
    private fun leftNeed() = ui.dp(20f) + ui.dp(6f) + min(ui.wide(text, ui.compact), ui.dp(MAX_TEXT_DP)) + ui.dp(SIDE_DP)
    private fun rightNeed() = if (side.isEmpty()) 0f else min(ui.wide(side, ui.compact), ui.dp(120f)) + (if (pct >= 0) ui.dp(18f) else 0f) + ui.dp(SIDE_DP)

    override fun live(): Boolean {
        if (!load()) { snoozed = ""; return false }
        return key != snoozed
    }

    override fun pace(panel: Boolean) = Pace.Frame
    override val gapMs get() = 33L
    override fun dismissable() = true
    override fun dismiss() { load(); snoozed = key }
    override fun wing(): Float {
        load()
        return kotlin.math.max(leftNeed(), rightNeed()).coerceIn(ui.dp(40f), ui.dp(MAX_TEXT_DP + 46f))
    }

    override fun drawCompact(c: Canvas, left: RectF, right: RectF, a: Float) {
        val s = min(left.height(), ui.dp(20f))
        val r = s / 2 - ui.dp(1.5f)
        val cx = left.left + s / 2
        val cy = left.centerY()
        ui.stroke.strokeWidth = ui.dp(2.5f)
        ui.stroke.color = ui.alpha(ui.fill, a * 1.6f)
        c.drawCircle(cx, cy, r, ui.stroke)
        ui.stroke.color = ui.alpha(ui.ink, a)
        tmp.set(cx - r, cy - r, cx + r, cy + r)
        c.drawArc(tmp, SystemClock.uptimeMillis() % 1200 * 0.3f, 90f, false, ui.stroke)
        val tx = left.left + s + ui.dp(6f)
        ui.text(c, text, ui.compact, tx, ui.baseline(ui.compact, cy), left.right - tx, a)
        if (side.isEmpty()) return
        var end = right.right
        if (pct >= 0) {
            // Context ring: how full the window is
            val rr = min(right.height(), ui.dp(14f)) / 2
            val rx = end - rr
            ui.stroke.strokeWidth = ui.dp(2f)
            ui.stroke.color = ui.alpha(ui.fill, a * 1.6f)
            c.drawCircle(rx, cy, rr - ui.dp(1f), ui.stroke)
            ui.stroke.color = ui.alpha(ctxColor(ui, pct), a)
            tmp.set(rx - rr + ui.dp(1f), cy - rr + ui.dp(1f), rx + rr - ui.dp(1f), cy + rr - ui.dp(1f))
            c.drawArc(tmp, -90f, 360f * pct / 100f, false, ui.stroke)
            end = rx - rr - ui.dp(5f)
        }
        val w = min(ui.wide(side, ui.compact), end - right.left)
        ui.text(c, side, ui.compact, end - w, ui.baseline(ui.compact, cy), w, a)
    }

    // Tap: the agent panel, right on the notch
    override fun tapCompact(): Boolean {
        host.expand()
        return true
    }

    override fun panelHeight(w: Float) = 0f
    override fun drawPanel(c: Canvas, r: RectF, a: Float) {}
    override fun describe() = text
}

// A finished agent turn: card for a few seconds, reply while the laptop holds it
class DoneScene(host: Host, private val pc: Pc, private val main: Handler) : Scene(host) {
    override val id = "done"
    override val priority = 85
    private val taps = Taps()
    private val tmp = RectF()
    private var item: AgentDone? = null
    private val end = Runnable { item = null; host.refresh() }

    fun show(d: AgentDone) {
        item = d
        arm()
    }

    private fun arm() {
        main.removeCallbacks(end)
        val d = item ?: return
        main.postDelayed(end, if (d.waiting) 20_000L else 8000L)
    }

    private fun current(): AgentDone? {
        val f = item ?: return null
        if (f.hold && pc.done.none { it.id == f.id }) { item = null; return null }
        return f
    }

    override fun live() = current() != null
    override fun card() = true
    override fun dismiss() { main.removeCallbacks(end); item = null }
    override fun touched() = arm()
    override fun drawCompact(c: Canvas, left: RectF, right: RectF, a: Float) {}

    private fun about(d: AgentDone) = listOf(d.project, d.summary.replace('\n', ' ')).filter { it.isNotEmpty() }.joinToString(" · ")

    override fun panelHeight(w: Float): Float {
        val d = current() ?: return 0f
        return ui.dp(36f) + if (d.waiting) ui.s12 + ui.btnH else 0f
    }

    override fun drawPanel(c: Canvas, r: RectF, a: Float) {
        taps.clear()
        val d = current() ?: return
        head(ui, c, r, tmp, Finished.title(host.ctx, d), about(d), a)
        if (!d.waiting) return
        val y = r.top + ui.dp(36f) + ui.s12
        ui.button(c, taps.slot(ui, REPLY, r, y, 0, 2), host.ctx.getString(R.string.done_reply), a, true, Icon.Reply)
        ui.button(c, taps.slot(ui, STOP, r, y, 1, 2), host.ctx.getString(R.string.done_stop), a, false, Icon.Close)
    }

    override fun tap(x: Float, y: Float): Boolean {
        val d = current() ?: return false
        val id = taps.at(ui, x, y)
        if (id == STOP) {
            host.haptic()
            pc.dismissDone(d.id)
            Finished.cancel(host.ctx, d.id)
        } else {
            if (id == REPLY) host.haptic()
            host.open(Finished.page(host.ctx, d.id))
        }
        dismiss()
        host.refresh()
        return true
    }

    override fun describe(): String {
        val d = current() ?: return ""
        return "${Finished.title(host.ctx, d)}. ${about(d)}"
    }

    private companion object {
        const val REPLY = 0
        const val STOP = 1
    }
}

// Island body behind the text field
class WriteScene(host: Host, private val fade: (Float) -> Unit) : Scene(host) {
    override val id = "write"
    var tall = 0f

    override fun live() = false
    override fun drawCompact(c: Canvas, left: RectF, right: RectF, a: Float) {}
    override fun panelHeight(w: Float) = tall
    override fun drawPanel(c: Canvas, r: RectF, a: Float) = fade(a)
}
