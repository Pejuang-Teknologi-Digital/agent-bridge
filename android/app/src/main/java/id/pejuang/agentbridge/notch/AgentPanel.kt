// Adapted from Tepi (MIT)
package id.pejuang.agentbridge.notch

import android.content.Intent
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.RectF
import android.os.SystemClock
import android.text.StaticLayout
import android.text.TextPaint
import id.pejuang.agentbridge.AgentRun
import id.pejuang.agentbridge.ChatLine
import id.pejuang.agentbridge.Confirm
import id.pejuang.agentbridge.Icon
import id.pejuang.agentbridge.MainActivity
import id.pejuang.agentbridge.Pc
import id.pejuang.agentbridge.QueueItem
import id.pejuang.agentbridge.R
import id.pejuang.agentbridge.SessionPage
import id.pejuang.agentbridge.Usage
import id.pejuang.agentbridge.Words
import id.pejuang.agentbridge.shortModel
import id.pejuang.agentbridge.shortTokens
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

// The notch opened by a tap: agents and their tokens, the command queue, a few controls,
// and one session up close (last lines, queued commands, a new command). Works without the app.
class AgentPanel(host: Host, private val pc: Pc, private val ctl: Controls) : Scene(host) {
    override val id = "panel"
    private val taps = Taps()
    private val tmp = RectF()
    private val box = RectF()
    private val measureBox = RectF()

    // Drawing when set; measuring when null (same code, so heights match)
    private var cv: Canvas? = null
    private var alpha = 1f

    private var tab = AGENTS
    // Session up close, by handle; 0 none
    private var session = 0
    // Just swiped back from: still drawn while it slides out
    private var gone = 0

    // Sideways swipe, as in Tepi: the page follows the finger, the neighbour rides along
    private val shift = Spring(0f, 0.3f)
    private var beside = NO_PAGE
    // Neighbour to the right 1, to the left -1
    private var side = 1
    private var dragging = false
    // Taps are laid only for the page at rest
    private var hot = true
    private var wide = 0f

    // Last lines of that session (protocol 5)
    private var lines: List<ChatLine> = emptyList()
    private var chatFor = 0
    private var loaded = false
    private var chatOff = false
    private var asking = false
    private var askedAt = 0L
    private val said = Array(KEEP) { Block(2) }
    private val strip = Block(2)
    private val hint = Block(2)

    override fun live() = false
    override fun drawCompact(c: Canvas, left: RectF, right: RectF, a: Float) {}

    // Countdowns and the chat read tick once a second
    override fun pace(panel: Boolean) = Pace.Frame
    override val gapMs get() = 1000L
    override fun panelWidth(max: Float) = min(max, ui.dp(WIDE_DP))

    // Opened fresh: the list, not an old session
    fun reset() {
        dragging = false
        shift.snap(0f)
        beside = NO_PAGE
        tab = AGENTS
        leave()
    }

    private fun leave() {
        session = 0
        gone = 0
        lines = emptyList()
        chatFor = 0
        loaded = false
        chatOff = false
    }

    private fun run(): AgentRun? = if (session == 0) null else pc.runs.firstOrNull { it.handle == session }

    // While a finger drags, the height blends toward the neighbour
    override fun panelHeight(w: Float): Float {
        cv = null
        if (wide <= 0f) wide = w
        check()
        val h = tall(current(), w)
        val b = beside
        if (!dragging || b == NO_PAGE) return h
        return h + (tall(b, w) - h) * min(1f, abs(shift.value) / (w + ui.pad * 2))
    }

    private fun tall(kind: Int, w: Float): Float {
        measureBox.set(0f, 0f, w, 100_000f)
        return page(measureBox, kind) - measureBox.top
    }

    override fun drawPanel(c: Canvas, r: RectF, a: Float) {
        taps.clear()
        cv = c
        alpha = a
        wide = r.width()
        try { draw(c, r) } finally { cv = null; hot = true }
        if (session != 0) fetch()
    }

    // The session went away, or the neighbour became the page itself
    private fun check() {
        if (session != 0 && run() == null) leave()
        if (beside == current()) { beside = NO_PAGE; if (!dragging) shift.snap(0f) }
    }

    private fun current() = if (session != 0) DETAIL else tab

    private fun draw(c: Canvas, r: RectF) {
        check()
        val cur = current()
        val b = beside
        val o = shift.value
        if (b == NO_PAGE && o == 0f) { page(r, cur); return }
        hot = false
        val w = r.width() + ui.pad * 2
        if (cur != DETAIL && b != DETAIL) {
            // Between tabs the bar stays; its mark follows the finger
            val p = if (b == NO_PAGE) 0f else min(1f, abs(o) / w)
            val y = tabs(r, if (b == NO_PAGE) cur.toFloat() else cur + (b - cur) * p)
            slid(c, o) { content(r, y, cur) }
            if (b != NO_PAGE) slid(c, o + side * w) { content(r, y, b) }
        } else {
            // To and from a session the whole page moves
            slid(c, o) { page(r, cur) }
            if (b != NO_PAGE) slid(c, o + side * w) { page(r, b) }
        }
    }

    private inline fun slid(c: Canvas, dx: Float, f: () -> Unit) {
        val at = c.save()
        c.translate(dx, 0f)
        try { f() } finally { c.restoreToCount(at) }
    }

    // A whole page: a tab under the bar, or a session up close. Returns its bottom.
    private fun page(r: RectF, kind: Int): Float {
        if (kind == DETAIL) return detailPage(r)
        return content(r, tabs(r, kind.toFloat()), kind)
    }

    private fun content(r: RectF, y: Float, kind: Int): Float = when (kind) {
        QUEUE -> queue(r, y)
        CONTROL -> control(r, y)
        else -> agents(r, y)
    }

    // The session just left, drawn as it slides away
    private fun detailPage(r: RectF): Float {
        if (session != 0) return detail(r)
        if (gone == 0) return r.top
        session = gone
        try { return detail(r) } finally { session = 0 }
    }

    // Swipe: begins once the finger has picked the sideways axis
    fun grab() {
        dragging = true
        shift.snap(0f)
        beside = NO_PAGE
        if (session == 0 && gone != 0) leave()
    }

    // Finger dx from where the swipe began; calm moves nothing until it lets go
    fun swipe(dx: Float, calm: Boolean) {
        dragging = true
        val cur = current()
        side = if (dx < 0f) 1 else -1
        val n = next(cur, side)
        beside = n
        if (calm) { shift.snap(0f); return }
        // Nothing further: the page resists
        shift.snap(if (n == NO_PAGE) dx * RESIST else dx)
    }

    // Right of a tab is the next tab; left of a session is the list it came from
    private fun next(cur: Int, dir: Int): Int {
        if (cur == DETAIL) return if (dir < 0) tab else NO_PAGE
        val n = cur + dir
        return if (n in AGENTS..CONTROL) n else NO_PAGE
    }

    // True when the page changed; then the neighbour slides out on a spring
    fun letGo(dx: Float, vx: Float, done: Boolean, calm: Boolean): Boolean {
        dragging = false
        val b = beside
        val w = wide + ui.pad * 2
        val fast = abs(vx) > ui.dp(FLING_DP)
        val far = (abs(dx) > w * COMMIT || (fast && vx * dx > 0f)) && !(fast && vx * dx < 0f)
        if (b == NO_PAGE || b == DETAIL || !done || !far) {
            if (calm) { finish(); return false }
            shift.to(0f, SETTLE)
            shift.push(if (b == NO_PAGE) vx * RESIST else vx)
            return false
        }
        val old = current()
        if (old == DETAIL) { gone = session; session = 0 }
        tab = b
        if (calm) { finish(); return true }
        // The new page was riding beside; now the old one does
        shift.snap(shift.value + side * w)
        beside = old
        side = -side
        shift.to(0f, SETTLE)
        shift.push(vx)
        return true
    }

    // Screen off or a new touch: straight to the end
    fun halt() {
        dragging = false
        finish()
    }

    private fun finish() {
        shift.snap(0f)
        if (beside == DETAIL || (session == 0 && gone != 0)) leave()
        beside = NO_PAGE
    }

    // One frame of the settle; true while moving
    fun step(dt: Float): Boolean {
        if (dragging) return false
        if (beside == NO_PAGE && shift.value == 0f && shift.target == 0f && shift.v == 0f) return false
        if (shift.step(dt)) return true
        finish()
        return false
    }

    // A finger mid-settle: land first, so taps hit what is shown
    override fun touched() { if (!dragging) finish() }

    // Drawing helpers; nothing happens while measuring
    private fun spot(id: Int, l: Float, t: Float, rr: Float, b: Float): RectF =
        if (cv != null && hot) taps.add(id, l, t, rr, b) else box.apply { set(l, t, rr, b) }

    private fun text(s: CharSequence, p: TextPaint, x: Float, base: Float, w: Float, a: Float = alpha) { cv?.let { ui.text(it, s, p, x, base, w, a) } }
    private fun end(s: CharSequence, p: TextPaint, x: Float, base: Float, a: Float = alpha) { cv?.let { ui.textEnd(it, s, p, x, base, a) } }
    private fun mid(s: CharSequence, p: TextPaint, cx: Float, cy: Float, w: Float, a: Float = alpha) { cv?.let { ui.centered(it, s, p, cx, cy, w, a) } }
    private fun fill(b: RectF, radius: Float, color: Int, a: Float = alpha) { cv?.let { ui.fill(it, b, radius, color, a) } }
    private fun icon(i: Icon, cx: Float, cy: Float, size: Float, color: Int, a: Float = alpha) { cv?.let { ui.icon(it, i, cx, cy, size, color, a) } }
    private fun dot(cx: Float, cy: Float, rad: Float, color: Int, a: Float = alpha) { cv?.let { ui.dot(it, cx, cy, rad, color, a) } }
    private fun button(b: RectF, s: String, primary: Boolean, i: Icon?, a: Float = alpha) { cv?.let { ui.button(it, b, s, a, primary, i) } }
    private fun block(l: StaticLayout, x: Float, y: Float, a: Float = alpha) { cv?.let { l.drawAt(it, x, y, a) } }
    private fun str(id: Int, vararg args: Any): String = if (args.isEmpty()) host.ctx.getString(id) else host.ctx.getString(id, *args)

    // Thin bar, filled to pct
    private fun bar(l: Float, t: Float, rr: Float, pct: Int) {
        box.set(l, t, rr, t + ui.dp(3f))
        fill(box, ui.dp(1.5f), ui.fill)
        if (pct <= 0) return
        box.set(l, t, l + (rr - l) * pct.coerceIn(0, 100) / 100f, t + ui.dp(3f))
        fill(box, ui.dp(1.5f), ctxColor(ui, pct))
    }

    // Segmented tabs at the top; the mark sits at tab index `mark`, between two while swiping
    private fun tabs(r: RectF, mark: Float): Float {
        val h = ui.dp(TAB_DP)
        box.set(r.left, r.top, r.right, r.top + h)
        fill(box, h / 2, ui.fill)
        val names = intArrayOf(R.string.notch_tab_agents, R.string.notch_tab_queue, R.string.notch_tab_control)
        val w = r.width() / names.size
        val ml = r.left + mark * w
        tmp.set(ml + ui.dp(2f), r.top + ui.dp(2f), ml + w - ui.dp(2f), r.top + h - ui.dp(2f))
        fill(tmp, tmp.height() / 2, ui.fillStrong)
        val lit = mark.roundToInt()
        for (i in names.indices) {
            val l = r.left + i * w
            val b = spot(TAB + i, l, r.top, l + w, r.top + h)
            val on = i == lit
            var label = str(names[i])
            if (i == QUEUE) { val n = queued().count { !it.second.sent }; if (n > 0) label += " $n" }
            mid(label, if (on) ui.label else ui.body, (b.left + b.right) / 2, (b.top + b.bottom) / 2, w - ui.s8)
        }
        return r.top + h + ui.s12
    }

    private fun agents(r: RectF, top: Float): Float {
        var y = top
        if (!pc.online) {
            icon(Icon.Laptop, r.left + ui.dp(9f), y + ui.dp(14f), ui.dp(16f), ui.sub)
            text(str(R.string.notch_offline), ui.body, r.left + ui.dp(26f), ui.baseline(ui.body, y + ui.dp(14f)), r.width() - ui.dp(26f))
            return y + ui.dp(28f)
        }
        // Agent kinds with hooks on the laptop
        val kinds = pc.agents
        if (kinds.isNotEmpty()) {
            val h = ui.dp(24f)
            var x = r.left
            for (k in kinds) {
                val w = ui.wide(k.name, ui.label) + ui.dp(26f)
                if (x + w > r.right + 1f) break
                box.set(x, y, x + w, y + h)
                fill(box, h / 2, ui.fill)
                dot(x + ui.dp(10f), y + h / 2, ui.dp(3f), if (k.linked) ONLINE else ui.faint)
                text(k.name, if (k.linked) ui.label else ui.body, x + ui.dp(18f), ui.baseline(ui.label, y + h / 2), w - ui.dp(22f))
                x += w + ui.s8
            }
            y += h + ui.s12
        }
        val runs = pc.runs
        val quota = pc.quota
        val foot = if (quota != null) ui.dp(24f) else 0f
        val known = kinds.isNotEmpty() || quota != null || runs.any { it.ctx != null || it.model.isNotEmpty() }
        val tip = if (known) null else hint.of(str(R.string.notch_token_hint), ui.small, r.width().toInt())
        val tipH = tip?.let { it.height + ui.s8 } ?: 0f
        if (runs.isEmpty()) {
            text(str(R.string.notch_no_sessions), ui.body, r.left, ui.baseline(ui.body, y + ui.dp(12f)), r.width())
            y += ui.dp(24f)
        } else {
            val row = ui.dp(ROW_DP)
            val left = host.room - (y - top) - ui.dp(TAB_DP) - ui.s12 - foot - tipH
            val n = min(runs.size, max(1, (left / row).toInt()))
            for (i in 0 until n) { sessionRow(r, y, runs[i], ROW + i); y += row }
            if (n < runs.size) {
                text("+${runs.size - n}", ui.small, r.left, y + ui.dp(10f), r.width())
                y += ui.dp(14f)
            }
        }
        if (tip != null) { y += ui.s8; block(tip, r.left, y); y += tip.height }
        if (quota != null) y = quotaLine(r, y + ui.s8, quota.fiveHour, quota.sevenDay)
        return y
    }

    // Project · state; agent · model and tokens; context bar
    private fun sessionRow(r: RectF, y: Float, it: AgentRun, id: Int) {
        spot(id, r.left, y, r.right, y + ui.dp(ROW_DP) - ui.s4)
        val state = SessionPage.state(host.ctx, it.state)
        val sw = ui.wide(state, ui.body) + ui.s8
        text(it.project.ifEmpty { it.agent }, ui.label, r.left, y + ui.dp(15f), r.width() - sw)
        val tone = when (it.state) { "working" -> ui.ink; "waiting" -> AMBER; else -> ui.faint }
        dot(r.right - sw + ui.dp(1f), y + ui.dp(11f), ui.dp(3f), tone)
        end(state, ui.body, r.right, y + ui.dp(15f))
        val c = it.ctx
        val tokens = if (c == null) "" else listOf(if (c.size > 0) "${shortTokens(c.used)} / ${shortTokens(c.size)}" else shortTokens(c.used), "ctx ${c.pct}%")
            .filter { s -> s.isNotEmpty() && s != "0" }.joinToString(" \u00b7 ")
        val tw = if (tokens.isEmpty()) 0f else ui.wide(tokens, ui.small) + ui.s8
        val who = listOf(if (it.project.isEmpty()) "" else it.agent, shortModel(it.model)).filter { s -> s.isNotEmpty() }.joinToString(" \u00b7 ")
        text(who, ui.small, r.left, y + ui.dp(31f), r.width() - tw)
        if (tokens.isNotEmpty()) end(tokens, ui.small, r.right, y + ui.dp(31f))
        if (c != null) bar(r.left, y + ui.dp(37f), r.right, c.pct)
    }

    private fun quotaLine(r: RectF, y: Float, five: Usage?, seven: Usage?): Float {
        val parts = ArrayList<String>()
        if (five != null) parts.add(str(R.string.notch_quota_5h, five.pct))
        if (seven != null) parts.add(str(R.string.notch_quota_7d, seven.pct))
        val at = five?.resetsAt?.takeIf { it > System.currentTimeMillis() } ?: 0L
        val reset = if (at > 0L) str(R.string.notch_resets, Words.time(at, host.ctx)) else ""
        val rw = if (reset.isEmpty()) 0f else ui.wide(reset, ui.small) + ui.s8
        icon(Icon.Timer, r.left + ui.dp(7f), y + ui.dp(10f), ui.dp(13f), ui.sub)
        text(parts.joinToString(" \u00b7 "), ui.body, r.left + ui.dp(20f), ui.baseline(ui.body, y + ui.dp(10f)), r.width() - ui.dp(20f) - rw)
        if (reset.isNotEmpty()) end(reset, ui.small, r.right, ui.baseline(ui.small, y + ui.dp(10f)))
        return y + ui.dp(20f)
    }

    // Every queued command, newest last
    private fun queued(): List<Pair<AgentRun, QueueItem>> = pc.runs.flatMap { r -> r.queue.map { r to it } }

    private fun queue(r: RectF, top: Float): Float {
        var y = top
        if (pc.pv >= 4 && !pc.queueOn) {
            val l = hint.of(str(R.string.queue_off), ui.small, r.width().toInt())
            block(l, r.left, y)
            y += l.height + ui.s12
        }
        val all = queued()
        if (all.isEmpty()) {
            text(str(R.string.notch_queue_empty), ui.body, r.left, ui.baseline(ui.body, y + ui.dp(12f)), r.width())
            y += ui.dp(24f)
        } else {
            val row = ui.dp(40f)
            val n = min(all.size, max(1, ((host.room - (y - top) - ui.dp(TAB_DP) - ui.dp(40f)) / row).toInt()))
            for (i in 0 until n) {
                val (run, q) = all[i]
                item(r, y, q, run.project.ifEmpty { run.agent }, CANCEL + i)
                y += row
            }
        }
        y += ui.s8
        text(str(R.string.notch_queue_tip), ui.small, r.left, y + ui.dp(10f), r.width())
        return y + ui.dp(16f)
    }

    // A queued command; unsent ones can be dropped
    private fun item(r: RectF, y: Float, q: QueueItem, about: String, id: Int) {
        val x = if (q.sent) 0f else ui.dp(36f)
        text(q.text.replace('\n', ' '), ui.bodyInk, r.left, y + ui.dp(15f), r.width() - x)
        val meta = listOf(about, str(if (q.sent) R.string.chat_sent else R.string.chat_pending), Words.time(if (q.sent && q.sentAt > 0) q.sentAt else q.at, host.ctx))
            .filter { it.isNotEmpty() }.joinToString(" \u00b7 ")
        text(meta, ui.small, r.left, y + ui.dp(30f), r.width() - x)
        if (q.sent) return
        val b = spot(id, r.right - ui.dp(28f), y + ui.dp(4f), r.right, y + ui.dp(32f))
        fill(b, ui.dp(14f), ui.fill)
        icon(Icon.Close, (b.left + b.right) / 2, (b.top + b.bottom) / 2, ui.dp(13f), ui.ink)
    }

    private fun control(r: RectF, top: Float): Float {
        var y = top
        // Laptop and its route
        val name = pc.name.ifEmpty { pc.where }.ifEmpty { str(R.string.laptop) }
        val route = str(when { !pc.online -> R.string.route_off; pc.relayed -> R.string.route_relay; else -> R.string.route_lan })
        val rw = ui.wide(route, ui.body) + ui.s12
        dot(r.left + ui.dp(5f), y + ui.dp(14f), ui.dp(4f), if (pc.online) ONLINE else ui.faint)
        text(name, ui.label, r.left + ui.dp(18f), ui.baseline(ui.label, y + ui.dp(14f)), r.width() - ui.dp(18f) - rw)
        end(route, ui.body, r.right, ui.baseline(ui.body, y + ui.dp(14f)))
        y += ui.dp(28f) + ui.s4
        y = line(r, y, EYES, str(R.string.notch_eyes), null, ctl.eyes)
        y = line(r, y, HIDE, str(R.string.notch_hide_hour), Icon.Hide, null)
        y = line(r, y, HOME, str(R.string.notch_home), Icon.Camera, null, ctl.moved)
        y += ui.s8
        button(spot(APP, r.left, y, r.right, y + ui.btnH), str(R.string.notch_open_app), true, Icon.Open)
        return y + ui.btnH
    }

    // One control row: a switch or an action icon at the end
    private fun line(r: RectF, y: Float, id: Int, label: String, i: Icon?, on: Boolean?, live: Boolean = true): Float {
        val h = ui.dp(40f)
        val a = if (live) alpha else alpha * 0.4f
        box.set(r.left, y, r.right, y + h - ui.s4)
        fill(box, ui.dp(12f), ui.fill, a)
        if (live) spot(id, r.left, y, r.right, y + h - ui.s4)
        val cy = y + (h - ui.s4) / 2
        text(label, ui.label, r.left + ui.s12, ui.baseline(ui.label, cy), r.width() - ui.dp(64f), a)
        if (on != null) {
            // Small switch
            val tw = ui.dp(32f)
            val th = ui.dp(18f)
            tmp.set(r.right - ui.s12 - tw, cy - th / 2, r.right - ui.s12, cy + th / 2)
            fill(tmp, th / 2, if (on) ONLINE else ui.fillStrong, a)
            val kx = if (on) tmp.right - th / 2 else tmp.left + th / 2
            dot(kx, cy, th / 2 - ui.dp(2f), Color.WHITE, a)
        } else if (i != null) icon(i, r.right - ui.s12 - ui.dp(9f), cy, ui.dp(16f), ui.ink, a)
        return y + h
    }

    // Why commands cannot go to this session, or null
    private fun blocked(r: AgentRun): Int? = when {
        r.handle <= 0 -> R.string.queue_old
        !r.commands -> R.string.queue_claude_only
        !pc.queueOn -> R.string.queue_off
        r.waiting.size >= QUEUE_MAX -> R.string.queue_full
        else -> null
    }

    private fun detail(r: RectF): Float {
        val it = run() ?: return r.top
        // Back, name, state
        val h = ui.dp(TAB_DP)
        val back = spot(BACK, r.left, r.top, r.left + h, r.top + h)
        fill(back, h / 2, ui.fill)
        cv?.let { c ->
            c.save()
            c.rotate(180f, (back.left + back.right) / 2, (back.top + back.bottom) / 2)
            ui.icon(c, Icon.Chevron, (back.left + back.right) / 2, (back.top + back.bottom) / 2, ui.dp(14f), ui.ink, alpha)
            c.restore()
        }
        val state = SessionPage.state(host.ctx, it.state)
        val sw = ui.wide(state, ui.body) + ui.s12
        val tx = r.left + h + ui.s8
        text(it.project.ifEmpty { it.agent }, ui.title, tx, ui.baseline(ui.title, r.top + h / 2), r.right - tx - sw)
        end(state, ui.body, r.right, ui.baseline(ui.body, r.top + h / 2))
        var y = r.top + h + ui.s8
        // Status, countdown while the laptop holds it for a reply
        val now = System.currentTimeMillis()
        val say = when {
            it.wait == "held" && it.waitUntil > now -> str(R.string.chat_held, left(it.waitUntil - now))
            it.state == "working" -> str(R.string.chat_working, it.activity.ifEmpty { str(R.string.state_working) })
            it.state == "waiting" -> str(R.string.chat_terminal, it.activity.ifEmpty { str(R.string.state_waiting) })
            else -> str(R.string.chat_idle)
        }
        val sl = strip.of(say, ui.bodyInk, (r.width() - ui.s24).toInt())
        box.set(r.left, y, r.right, y + sl.height + ui.s16)
        fill(box, ui.dp(10f), ui.fill)
        block(sl, r.left + ui.s12, y + ui.s8)
        y += sl.height + ui.s16 + ui.s8
        // Model and context window
        val c = it.ctx
        val model = shortModel(it.model)
        if (c != null || model.isNotEmpty()) {
            val tokens = if (c == null) "" else (if (c.size > 0) "${shortTokens(c.used)} / ${shortTokens(c.size)} \u00b7 " else "") + "ctx ${c.pct}%"
            text(listOf(it.agent, model).filter { s -> s.isNotEmpty() }.joinToString(" \u00b7 "), ui.small, r.left, y + ui.dp(10f), r.width() - ui.wide(tokens, ui.small) - ui.s8)
            if (tokens.isNotEmpty()) end(tokens, ui.small, r.right, y + ui.dp(10f))
            if (c != null) bar(r.left, y + ui.dp(15f), r.right, c.pct)
            y += ui.dp(24f)
        }
        // Last few lines of the conversation
        val note = when {
            it.handle <= 0 || !it.commands -> R.string.chat_claude_only
            pc.pv in 1 until CHAT_PV -> R.string.chat_old
            !pc.chatOn || chatOff -> R.string.chat_off
            !loaded -> R.string.notch_loading
            lines.isEmpty() -> R.string.chat_empty
            else -> 0
        }
        if (note != 0) {
            val l = hint.of(str(note), ui.small, r.width().toInt())
            block(l, r.left, y)
            y += l.height + ui.s8
        } else {
            val w = (r.width() - ui.dp(20f)).toInt()
            for ((i, l) in lines.withIndex()) {
                val mine = l.role == "user" || l.role == "phone"
                val p = if (l.role == "assistant") ui.bodyInk else ui.body
                val lay = said[i].of(l.text.replace('\n', ' ').trim(), p, w)
                icon(when (l.role) { "tool" -> Icon.Code; "assistant" -> Icon.Spark; else -> Icon.User }, r.left + ui.dp(6f), y + ui.dp(8f), ui.dp(12f), if (mine) ui.ink else ui.faint)
                block(lay, r.left + ui.dp(20f), y)
                y += lay.height + ui.s4
            }
            y += ui.s4
        }
        // Commands still waiting
        val heard = lines.filter { l -> l.role == "phone" || l.role == "user" }.map { l -> l.text.trim() }.toSet()
        val waiting = it.queue.filter { q -> !(q.sent && q.text.trim() in heard) }
        for (q in waiting.take(3)) {
            item(r, y, q, "", CANCEL + it.queue.indexOf(q))
            y += ui.dp(40f)
        }
        // Why not, then the actions
        val why = blocked(it)
        if (why != null) {
            text(str(why), ui.small, r.left, y + ui.dp(10f), r.width())
            y += ui.dp(16f)
        }
        y += ui.s4
        button(spot(if (why == null) SEND else OFF, r.left, y, r.left + (r.width() - ui.s8) / 2, y + ui.btnH), str(R.string.notch_send), true, Icon.Send,
            if (why == null) alpha else alpha * 0.4f)
        button(spot(CHAT, r.left + (r.width() + ui.s8) / 2, y, r.right, y + ui.btnH), str(R.string.notch_open_chat), false, Icon.Chat)
        return y + ui.btnH
    }

    private fun left(ms: Long): String {
        val secs = ((ms + 999) / 1000).toInt()
        return "%d:%02d".format(secs / 60, secs % 60)
    }

    // The session's newest lines, a little at a time
    private fun fetch() {
        val r = run() ?: return
        if (asking || r.handle <= 0 || !r.commands || pc.pv < CHAT_PV || !pc.chatOn) return
        val now = SystemClock.uptimeMillis()
        if (chatFor == session && now - askedAt < POLL_MS) return
        if (chatFor != session) { lines = emptyList(); loaded = false; chatOff = false; chatFor = session }
        asking = true
        askedAt = now
        val asked = session
        val after = if (lines.isEmpty()) -1L else lines.last().seq
        pc.chat(asked, after) { p ->
            asking = false
            if (p == null || p.session != asked || session != asked) return@chat
            loaded = true
            chatOff = p.off
            val keep = p.items.filter { l -> l.text.isNotBlank() }
            lines = if (after < 0L || p.reset || p.more) keep.takeLast(KEEP)
            else (lines + keep.filter { l -> l.seq > after }).takeLast(KEEP)
            host.refresh()
        }
    }

    override fun tap(x: Float, y: Float): Boolean {
        val id = taps.at(ui, x, y)
        if (id == Taps.NONE || id == OFF) return false
        host.haptic()
        val c = host.ctx
        when {
            id >= TAB && id < TAB + 3 -> { tab = id - TAB; leave() }
            id == BACK -> leave()
            id >= ROW && id < CANCEL -> {
                val r = pc.runs.getOrNull(id - ROW)
                // Older laptops: no handle, so the full page
                if (r != null && r.handle > 0) { session = r.handle; askedAt = 0L }
                else if (r != null) { SessionPage.open(c, r.handle, r.project); host.collapse() }
            }
            id >= CANCEL -> {
                val q = if (session != 0) run()?.queue?.getOrNull(id - CANCEL) else queued().getOrNull(id - CANCEL)?.second
                if (q != null && !q.sent) pc.cancelQueued(q.id)
            }
            id == SEND -> {
                val r = run()
                if (r != null && blocked(r) == null) {
                    val h = r.handle
                    host.input(c.getString(R.string.queue_hint), "") { t ->
                        // Makes the agent act: fingerprint or screen lock first
                        if (!t.isNullOrBlank()) host.open(Intent(c, Confirm::class.java).putExtra(Confirm.ID, h).putExtra(Confirm.QUEUE, t).putExtra(Confirm.WHAT, t))
                        host.refresh()
                    }
                }
            }
            id == CHAT -> run()?.let { r -> SessionPage.open(c, r.handle, r.project); host.collapse() }
            id == EYES -> ctl.eyes(!ctl.eyes)
            id == HIDE -> ctl.hideHour()
            id == HOME -> ctl.home()
            id == APP -> { host.open(Intent(c, MainActivity::class.java)); host.collapse() }
        }
        host.refresh()
        return true
    }

    override fun describe(): String {
        val r = run()
        return if (r != null) "${r.project.ifEmpty { r.agent }}, ${SessionPage.state(host.ctx, r.state)}" else host.ctx.getString(R.string.notch_panel)
    }

    private companion object {
        val ONLINE = Color.rgb(52, 199, 89)
        val AMBER = Color.rgb(255, 159, 10)
        const val WIDE_DP = 380f
        const val TAB_DP = 30f
        const val ROW_DP = 46f
        const val KEEP = 4
        const val QUEUE_MAX = 5
        const val CHAT_PV = 5
        const val POLL_MS = 3000L

        const val AGENTS = 0
        const val QUEUE = 1
        const val CONTROL = 2
        // Pages for the swipe: the tabs above, a session up close, or none
        const val DETAIL = 3
        const val NO_PAGE = -1

        // Swipe: share of the width or a fling turns the page; the ends give a quarter
        const val COMMIT = 0.3f
        const val FLING_DP = 500f
        const val RESIST = 0.25f
        val SETTLE = Tune(420f, 41f)

        const val OFF = 0
        const val BACK = 1
        const val SEND = 2
        const val CHAT = 3
        const val EYES = 4
        const val HIDE = 5
        const val HOME = 6
        const val APP = 7
        const val TAB = 10
        const val ROW = 100
        const val CANCEL = 300
    }
}
