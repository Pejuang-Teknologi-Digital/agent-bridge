// Adapted from Tepi (MIT)
package id.pejuang.agentbridge

import android.animation.ValueAnimator
import android.annotation.SuppressLint
import android.app.KeyguardManager
import android.content.Context
import android.content.Intent
import android.content.res.Configuration
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Path
import android.graphics.PixelFormat
import android.graphics.RectF
import android.hardware.display.DisplayManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.view.Choreographer
import android.view.Display
import android.view.Gravity
import android.view.HapticFeedbackConstants
import android.view.MotionEvent
import android.view.VelocityTracker
import android.view.View
import android.view.WindowInsets
import android.view.WindowManager
import id.pejuang.agentbridge.notch.AgentPanel
import id.pejuang.agentbridge.notch.AskScene
import id.pejuang.agentbridge.notch.Beat
import id.pejuang.agentbridge.notch.Contour
import id.pejuang.agentbridge.notch.Controls
import id.pejuang.agentbridge.notch.DoneScene
import id.pejuang.agentbridge.notch.Host
import id.pejuang.agentbridge.notch.Input
import id.pejuang.agentbridge.notch.Pace
import id.pejuang.agentbridge.notch.PathPen
import id.pejuang.agentbridge.notch.Scene
import id.pejuang.agentbridge.notch.Screen
import id.pejuang.agentbridge.notch.Spring
import id.pejuang.agentbridge.notch.Tune
import id.pejuang.agentbridge.notch.Ui
import id.pejuang.agentbridge.notch.WorkScene
import id.pejuang.agentbridge.notch.WriteScene
import id.pejuang.agentbridge.notch.steady
import kotlin.math.abs
import kotlin.math.exp
import kotlin.math.hypot
import kotlin.math.max
import kotlin.math.min

// Black capsule around the front camera (top centre without one). Idle it hugs the lens,
// agents at work make it a pill, prompts and finished turns grow it into a card.
// Hidden on the lock screen, where the notification takes over. Throws when Android refuses the window.
class Island(service: Context, private val pc: Pc) : Host {
    private enum class Kind { Hidden, Compact, Panel }
    private enum class Drag { None, Open, Close, Move, Page, Spent }
    private enum class Hide { None, Fullscreen, Locked }

    // One shape the island can rest in
    private class Aim {
        val box = RectF()
        var neck = 0f
        var split = 0f
        var rt = 0f
        var rb = 0f
    }

    override val ctx: Context = windowContext(service)
    private var tokens = Ui(ctx)
    override val ui: Ui get() = tokens
    private val wm = ctx.getSystemService(WindowManager::class.java)
    private val km = ctx.getSystemService(KeyguardManager::class.java)
    private val main = Handler(Looper.getMainLooper())
    private val displays = ctx.getSystemService(DisplayManager::class.java)
    private val display: Display = defaultDisplay()
    private val prefs = Prefs(service)
    private val view = Notch(ctx)
    private val scr = Screen(view, display, { ui }, { land -> prefs.notchAt(land) }, { prefs.eyes })

    // What the panel's Control page changes
    private val controls = object : Controls {
        override val eyes: Boolean get() = prefs.eyes
        override val moved: Boolean get() = scr.off || prefs.notchMoved
        override fun eyes(on: Boolean) { prefs.eyes = on; lookChanged() }
        override fun hideHour() {
            prefs.hideUntil = System.currentTimeMillis() + HOUR_MS
            opened = null
            lookChanged()
        }
        override fun home() { goHome() }
    }

    // Scenes
    private val ask = AskScene(this, pc)
    private val doneScene = DoneScene(this, pc, main)
    private val work = WorkScene(this, pc)
    private val panel = AgentPanel(this, pc, controls)
    private val write = WriteScene(this) { a -> input?.reveal(a, now.bottom) }
    private val scenes = listOf<Scene>(ask, doneScene, work)

    private val baseFlags = WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or
        WindowManager.LayoutParams.FLAG_LAYOUT_IN_SCREEN or
        WindowManager.LayoutParams.FLAG_LAYOUT_NO_LIMITS or
        WindowManager.LayoutParams.FLAG_WATCH_OUTSIDE_TOUCH or
        WindowManager.LayoutParams.FLAG_HARDWARE_ACCELERATED
    private val lp = WindowManager.LayoutParams(
        1, 1, WindowManager.LayoutParams.TYPE_APPLICATION_OVERLAY, baseFlags or WindowManager.LayoutParams.FLAG_NOT_TOUCHABLE, PixelFormat.TRANSLUCENT,
    ).apply {
        gravity = Gravity.TOP or Gravity.LEFT
        title = "Agent Bridge"
        if (Build.VERSION.SDK_INT >= 30) layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_ALWAYS
        else if (Build.VERSION.SDK_INT >= 28) layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
        if (Build.VERSION.SDK_INT >= 30) fitInsetsTypes = 0
        steady()
    }
    private var attached = false
    private var input: Input? = null

    // Shape, screen px
    private val l = Spring(0f, 0.3f)
    private val t = Spring(0f, 0.3f)
    private val r = Spring(0f, 0.3f)
    private val b = Spring(0f, 0.3f)
    private val rad = Spring(0f, 0.3f)
    private val neck = Spring(0f, 0.3f)
    private val split = Spring(0f, 0.3f)
    private val radB = Spring(0f, 0.3f)
    private val contentA = Spring(0f, 0.004f, 520f, 46f)
    private val bodyA = Spring(1f, 0.004f, 700f, 53f)
    private val press = Spring(1f, 0.001f, 900f, 48f)
    // Eyes: lid open 1, glance -1..1
    private val lid = Spring(1f, 0.01f, 900f, 50f)
    private val gaze = Spring(0f, 0.01f, 260f, 26f)
    private val shaped = arrayOf(l, t, r, b, rad, neck, split, radB)
    private val extras = arrayOf(contentA, press, lid, gaze)
    private val shapeKey = FloatArray(shaped.size) { Float.NaN }
    private val goal = Aim()
    private val from = Aim()
    private val to = Aim()

    // Vertical edges wait for the horizontal ones
    private var lateTune: Tune? = null
    private var lateAt = 0L
    private var snapNext = false

    // State
    private var kind = Kind.Hidden
    private var primary: Scene? = null
    private var opened: Scene? = null
        set(v) {
            val was = field
            field = v
            // No field without its body
            if (was === write && v !== write) input?.leave()
            // The panel closes by itself when left alone
            if (v === panel) armClose() else main.removeCallbacks(closePanel)
        }
    private val closePanel = Runnable { if (opened === panel && !pressed) { opened = null; refresh() } }

    private fun armClose() {
        main.removeCallbacks(closePanel)
        main.postDelayed(closePanel, CLOSE_MS)
    }
    // Scene the text field types for
    private var writeFor: Scene? = null
    private var shownKey = ""
    private var wantedKey = ""
    private var shownScene: Scene? = null
    private var shownKind = Kind.Hidden
    private var adopt = false
    private var fullscreen = false
    private var locked = false
    private var dark = !Power.screenOn
    private var quiet = Hide.None
    private var idle = "pill"

    // Panel frame kept while its content fades
    private val layout = RectF()
    private var roomPx = 0f
    override val room: Float get() = roomPx

    private val now = RectF()
    private val shape = Path()
    private val pen = PathPen(shape)
    private val box = RectF()
    private val loc = IntArray(2)
    private val zoneL = RectF()
    private val zoneR = RectF()
    private val content = RectF()
    private val body = Paint(Paint.ANTI_ALIAS_FLAG)
    private val rim = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.STROKE }
    private val again = Runnable { refresh() }

    // Every token in Ui is measured once
    private var madeFor = Configuration(ctx.resources.configuration)

    // On screen right now as a card (the notification may stay quiet)
    val visible get() = attached && !dark && quiet != Hide.Locked && kind == Kind.Panel

    private fun attach() {
        scr.measure()
        aim(Kind.Hidden, null, goal)
        snap(goal)
        place(scr.hole, false)
        view.visibility = if (dark) View.INVISIBLE else View.VISIBLE
        wm.addView(view, lp)
        attached = true
        try { displays.registerDisplayListener(turnWatch, main) } catch (_: Exception) { }
        lookChanged()
    }

    fun detach() {
        if (!attached) return
        attached = false
        input?.close()
        beat.stop()
        main.removeCallbacksAndMessages(null)
        Choreographer.getInstance().removeFrameCallback(frame)
        ticking = false
        try { displays.unregisterDisplayListener(turnWatch) } catch (_: Exception) { }
        try { wm.removeView(view) } catch (_: Exception) { }
    }

    // A finished agent turn
    fun done(item: AgentDone) {
        doneScene.show(item)
        refresh()
    }

    // Host
    override fun open(i: Intent) {
        // The overlay may start activities (display-over-apps is a background-start exemption)
        try { ctx.startActivity(i.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)) } catch (_: Exception) { }
        refresh()
    }

    override fun haptic() { if (!locked) view.performHapticFeedback(HapticFeedbackConstants.CONTEXT_CLICK) }

    // The agent panel, from the idle or working pill
    override fun expand() {
        if (opened === panel) return
        panel.reset()
        opened = panel
        refresh()
    }

    override fun collapse() {
        if (opened === panel || (opened === write && writeFor === panel)) { opened = null; writeFor = null }
        refresh()
    }

    // Eyes, hiding or the position changed (here or in the app's settings)
    fun lookChanged() {
        if (!attached) return
        main.removeCallbacks(unhide)
        val left = prefs.hideUntil - System.currentTimeMillis()
        if (left > 0) main.postDelayed(unhide, left + 500)
        scr.measure()
        refresh()
    }

    private val unhide = Runnable { refresh() }

    // Back onto the camera
    private fun goHome() {
        prefs.notchHome()
        scr.nudge(0f, 0f)
        buzz(false)
        refresh()
    }

    // The panel turns into the field's body
    override fun input(hint: String, initial: String, done: (String?) -> Unit) {
        val card = input ?: Input(ctx, ui) { write.tall = it.toFloat(); refresh() }.also { input = it }
        card.close()
        write.tall = card.fill(hint, initial, fieldWide()).toFloat()
        writeFor = primary.takeIf { it !== write } ?: writeFor
        opened = write
        refresh()
        card.alpha = if (shownScene === write) contentA.value.coerceIn(0f, 1f) else 0f
        card.show(fieldX(), fieldY()) { text ->
            // Typed for the panel: back to it
            if (opened === write) opened = writeFor.takeIf { it === panel }
            writeFor = null
            refresh()
            done(text)
        }
    }

    // Measured from the body around it
    private fun fieldWide() = (write.panelWidth(widest) - ui.pad * 2).toInt()
    private fun fieldX() = (goal.box.left + ui.pad).toInt()
    private fun fieldY() = (scr.statusBottom + ui.s16).toInt()

    private fun configChanged() {
        val c = ctx.resources.configuration
        if (c.densityDpi != madeFor.densityDpi || c.fontScale != madeFor.fontScale) {
            madeFor = Configuration(c)
            // Sizes and text measured again; the field is rebuilt with them
            opened = null
            input?.close()
            input = null
            tokens = Ui(ctx)
        }
        turned()
        askBars()
    }

    private val turnWatch = object : DisplayManager.DisplayListener {
        override fun onDisplayAdded(id: Int) = Unit
        override fun onDisplayRemoved(id: Int) = Unit

        // Refresh-rate switches land here too
        override fun onDisplayChanged(id: Int) {
            if (id != display.displayId || !attached || !scr.moved()) return
            turned()
            askBars()
        }
    }

    // Old coordinates mean nothing after a turn
    private fun turned() {
        scr.measure()
        snapNext = true
        val field = input?.takeIf { opened === write }
        field?.let { write.tall = it.fit(fieldWide()).toFloat() }
        refresh()
        field?.move(fieldX(), fieldY())
    }

    private fun onInsets(insets: WindowInsets) {
        // Android 9 learns the cutout only here
        if (Build.VERSION.SDK_INT >= 30) full(sense(insets))
        else if (Build.VERSION.SDK_INT == 28) main.post { if (attached && scr.learn()) turned() }
    }

    // No bar at all means unknown
    private fun sense(insets: WindowInsets): Boolean {
        if (Build.VERSION.SDK_INT < 30) return false
        val seen = insets.isVisible(WindowInsets.Type.statusBars())
        if (seen) scr.sawBar()
        return scr.barKnown && !seen
    }

    private fun askBars() { if (attached) view.requestApplyInsets() }

    // Hide at once; return when bars stay
    private fun full(on: Boolean) {
        main.removeCallbacks(back)
        if (!on) { if (fullscreen) main.postDelayed(back, BACK_MS); return }
        if (fullscreen) return
        fullscreen = true
        refresh()
    }

    private val back = Runnable {
        fullscreen = false
        refresh()
    }

    private fun choose() {
        locked = km.isKeyguardLocked
        val wasDark = dark
        dark = !Power.screenOn
        if (dark != wasDark) {
            // Always-on displays may keep the last frame
            view.visibility = if (dark) View.INVISIBLE else View.VISIBLE
            if (dark) let() else {
                askBars()
                // Some phones lock and unlock late
                main.removeCallbacks(again)
                main.postDelayed(again, 400)
            }
        }
        quiet = when {
            locked -> Hide.Locked
            fullscreen -> Hide.Fullscreen
            else -> Hide.None
        }
        // Hidden for an hour: only prompts come through. Out of reach the eyes just sleep.
        hour = prefs.hidden
        idle = if (quiet != Hide.None || hour) "hide" else "pill"
        if (opened === write && (dark || quiet == Hide.Locked || writeFor?.let { it === panel || it.live() } != true)) opened = null
        // Prompts and finished turns come first; the panel steps aside
        if ((opened === panel || (opened === write && writeFor === panel)) && (dark || quiet != Hide.None || hour || (ask.live() && ask.card()) || doneScene.live())) {
            if (opened === write) writeFor = null
            opened = null
        }
        pick(opened, null)
        kind = picked
        primary = first
        under = below()
    }

    private var hour = false

    private fun passes(priority: Int) = when (quiet) {
        Hide.None -> !hour || priority >= URGENT_HOUR
        Hide.Locked -> false
        Hide.Fullscreen -> priority >= URGENT
    }

    // What a panel shrinks back to
    private var under: Scene? = null
    private fun below(): Scene? {
        var top: Scene? = null
        for (s in scenes) {
            if (!s.live() || s.card() || !passes(s.priority)) continue
            if (top == null || s.priority > top.priority) top = s
        }
        return top
    }

    // Highest priority wins; equals keep their order
    private var picked = Kind.Hidden
    private var first: Scene? = null
    private fun pick(open: Scene?, skip: Scene?) {
        first = open
        if (open != null) { picked = Kind.Panel; return }
        for (s in scenes) {
            if (s === skip || !s.live() || !passes(s.priority)) continue
            val a = first
            if (a == null || s.priority > a.priority) first = s
        }
        val a = first
        picked = when { a == null -> Kind.Hidden; a.card() -> Kind.Panel; else -> Kind.Compact }
    }

    // Open bouncy, close settled
    private fun tune(open: Boolean, across: Boolean): Tune = when {
        still() -> SNAP
        minimal -> MIN
        !open -> CLOSE
        across -> OPEN_WIDE
        else -> OPEN_TALL
    }

    // Battery saver
    private val minimal get() = Power.low()

    // Animations off in system settings
    private fun still() = !ValueAnimator.areAnimatorsEnabled()

    // No motion wanted: pages switch at once
    private fun calm() = minimal || still()

    // Room left by bars, cutouts, and margins
    private val widest get() = min(scr.panelRight() - scr.panelLeft(), when {
        scr.big -> ui.dp(BIG_WIDE_DP)
        scr.landscape -> ui.dp(WIDE_DP)
        else -> ui.panelMax
    })

    private fun compactWidth(s: Scene?) = (if (scr.lens) scr.pill.width() else ui.s12) + max(s?.wing() ?: 0f, scr.wingBase) * 2

    private fun aim(k: Kind, s: Scene?, out: Aim) {
        val pill = scr.pill
        val hole = scr.hole
        val cx = hole.centerX()
        out.rt = pill.height() / 2
        out.rb = out.rt
        when (k) {
            Kind.Hidden -> {
                if (idle == "pill") { out.box.set(scr.rest); out.neck = scr.rest.width(); out.split = scr.rest.top }
                else { out.box.set(hole); out.neck = hole.width(); out.split = hole.top; out.rt = hole.height() / 2; out.rb = out.rt }
                return
            }
            Kind.Compact -> {
                val w = compactWidth(s)
                out.neck = w
                out.box.set(cx - w / 2, pill.top, cx + w / 2, pill.bottom)
                out.split = pill.top
            }
            Kind.Panel -> {
                val frame = scr.statusBottom + ui.s16 + ui.pad
                roomPx = max(ui.dp(60f), scr.panelBottom() - frame)
                val w = s?.panelWidth(widest) ?: widest
                val h = min(s?.panelHeight(w - ui.pad * 2) ?: 0f, room)
                out.box.set(cx - w / 2, pill.top, cx + w / 2, frame + h)
                // The neck stays still between cards
                out.neck = min(compactWidth(under), w)
                out.split = scr.statusBottom; out.rb = ui.radiusPanel
            }
        }
        // Inside the screen, still on the camera
        var lo = if (k == Kind.Panel) scr.panelLeft() else ui.edge
        var hi = if (k == Kind.Panel) scr.panelRight() else scr.w - ui.edge
        if (scr.lens) { lo = min(lo, pill.left); hi = max(hi, pill.right) }
        if (out.box.left < lo) out.box.offset(lo - out.box.left, 0f)
        if (out.box.right > hi) out.box.offset(hi - out.box.right, 0f)
    }

    private fun snap(a: Aim) {
        l.snap(a.box.left); t.snap(a.box.top); r.snap(a.box.right); b.snap(a.box.bottom)
        neck.snap(a.neck); split.snap(a.split); rad.snap(a.rt); radB.snap(a.rb)
    }

    private fun read(a: Aim) {
        a.box.set(l.value, t.value, r.value, b.value)
        a.neck = neck.value; a.split = split.value; a.rt = rad.value; a.rb = radB.value
    }

    private var busy = false
    private var redo = 0

    // The finger leads; changes wait
    private fun led() = pressed && !dark && drag != Drag.None && drag != Drag.Spent

    // Recompute the goal, start motion
    override fun refresh() {
        if (!attached || led()) return
        if (busy) { redo++; return }
        busy = true
        try {
            redo = 0
            do { val seen = redo; renew() } while (redo > seen && redo < 4)
        } finally { busy = false }
    }

    private fun renew() {
        choose()
        armAsk()
        aim(kind, primary, goal)
        if (kind == Kind.Panel) layout.set(goal.box)

        // Growing or shrinking decides the feel
        val open = goal.box.width() * goal.box.height() >= (r.target - l.target) * (b.target - t.target) - 1f
        val across = tune(open, true)
        val tall = tune(open, false)
        l.to(goal.box.left, across); r.to(goal.box.right, across); neck.to(goal.neck, across)
        rad.to(goal.rt, tall); radB.to(goal.rb, tall); split.to(goal.split, tall)
        lateTune = null
        if (open && drag == Drag.None && !minimal && tall !== SNAP && kind != Kind.Hidden) {
            // Width leads, height follows
            lateTune = tall
            lateAt = SystemClock.uptimeMillis() + LAG_MS
        } else { t.to(goal.box.top, tall); b.to(goal.box.bottom, tall) }
        if (tall === SNAP || snapNext) { snap(goal); lateTune = null; snapNext = false }

        wantedKey = "$kind:${primary?.id}"
        if (adopt) { adopt = false; take(); contentA.to(if (kind == Kind.Hidden) 0f else 1f, FADE_IN) }
        else if (wantedKey != shownKey) contentA.to(0f, FADE_OUT)
        else if (kind != Kind.Hidden && contentA.target != 0f) contentA.to(1f, FADE_IN)
        if (kind != Kind.Hidden || idle == "pill") bodyA.to(1f, FADE_IN)
        view.contentDescription = primary?.describe()?.ifEmpty { null } ?: ctx.getString(R.string.app_name)

        if (dark || quiet == Hide.Locked) { rest(); return }
        // Nothing moved and nothing to redraw
        if (!ticking && kind == Kind.Hidden && shownKind == Kind.Hidden && wantedKey == shownKey && there() && bodyA.value == bodyA.target) { settle(); return }
        // Grow first; shrink once settled
        box.set(goal.box)
        box.union(l.value, t.value, r.value, b.value)
        place(box, kind != Kind.Hidden || hotspot())
        kick()
    }

    private fun there(): Boolean {
        for (s in shaped) if (abs(s.value - s.target) >= 0.5f) return false
        return true
    }

    // Unseen: jump to the end
    private fun rest() {
        ticking = false
        lateTune = null
        Choreographer.getInstance().removeFrameCallback(frame)
        beat.stop()
        snap(goal)
        for (s in extras) s.snap(s.target)
        press.snap(1f)
        bodyA.snap(if (kind != Kind.Hidden || idle == "pill") 1f else 0f)
        take()
        contentA.snap(if (kind == Kind.Hidden) 0f else 1f)
        settle()
        view.invalidate()
    }

    private fun take() {
        shownKey = wantedKey
        shownScene = primary
        shownKind = kind
    }

    // Shape close enough to its target
    private fun grown(): Float {
        val w = r.value - l.value
        val h = b.value - t.value
        val tw = max(1f, goal.box.width())
        val th = max(1f, goal.box.height())
        return min(min(w, tw) / max(w, tw), min(h, th) / max(h, th))
    }

    // Tap on the idle capsule opens the app; silenced over games
    private fun hotspot() = quiet == Hide.None && idle == "pill"

    // Window covers the moving shape only
    private fun place(rect: RectF, touch: Boolean) {
        val grow = if (kind == Kind.Hidden && touch) ui.s8 else 0f
        val x = (rect.left - grow).toInt() - 2
        // Strip above the pill takes taps
        val y = if (touch && rect.top < ui.dp(16f)) 0 else max(0, (rect.top - grow).toInt() - 2)
        // Never below the shape: the app under it keeps its top bar
        window(x, y, max(1, (rect.right + grow).toInt() + 2 - x), max(1, rect.bottom.toInt() + 1 - y), touch)
    }

    // Android 12: untouchable overlays still block touches
    private fun park() = window(0, 0, 1, 1, false)

    // Each update calls into the system
    private fun window(x: Int, y: Int, w: Int, h: Int, touch: Boolean) {
        val f = baseFlags or if (touch) 0 else WindowManager.LayoutParams.FLAG_NOT_TOUCHABLE
        if (lp.x == x && lp.y == y && lp.width == w && lp.height == h && lp.flags == f) return
        lp.x = x; lp.y = y; lp.width = w; lp.height = h; lp.flags = f
        if (attached) try { wm.updateViewLayout(view, lp) } catch (_: Exception) { }
    }

    // Motion per frame, the rest by timer
    private var ticking = false
    private var lastNs = 0L
    private val frame = Choreographer.FrameCallback { ns -> tick(ns) }
    private val beat = Beat(main, { wait() }, { view.invalidate() })

    private fun wait(): Long {
        if (ticking || dark || !attached || kind == Kind.Hidden || quiet == Hide.Locked) return -1
        val s = primary ?: return -1
        return if (s.pace(kind == Kind.Panel) == Pace.Frame) s.gapMs else -1
    }

    private fun kick() {
        if (ticking || dark || !attached) return
        ticking = true
        lastNs = 0
        beat.stop()
        if (Build.VERSION.SDK_INT >= 35) view.requestedFrameRate = View.REQUESTED_FRAME_RATE_CATEGORY_HIGH
        Choreographer.getInstance().postFrameCallback(frame)
    }

    private fun tick(ns: Long) {
        if (dark || !attached) { ticking = false; return }
        val dt = if (lastNs == 0L) 1f / 60f else ((ns - lastNs) / 1e9f).coerceIn(0f, 1f / 20f)
        lastNs = ns
        var moving = false
        lateTune?.let { tu ->
            if (SystemClock.uptimeMillis() >= lateAt) { t.to(goal.box.top, tu); b.to(goal.box.bottom, tu); lateTune = null }
            moving = true
        }
        for (s in shaped) moving = s.step(dt) or moving
        for (s in extras) moving = s.step(dt) or moving
        // The panel's pages settle after a swipe
        moving = panel.step(dt) or moving
        if (contentA.value <= 0.05f && contentA.target == 0f && shownKey != wantedKey) {
            take()
            if (kind == Kind.Hidden) contentA.snap(0f)
        }
        // Content waits for the shape
        if (shownKey == wantedKey && kind != Kind.Hidden && contentA.target == 0f) {
            if (grown() > 0.6f) contentA.to(1f, FADE_IN)
            moving = true
        }
        // Hidden: fade out at lens size
        if (kind == Kind.Hidden && idle != "pill" && drag == Drag.None) bodyA.to(if (r.value - l.value < scr.hole.width() * 1.25f) 0f else 1f, FADE_LENS)
        moving = bodyA.step(dt) or moving
        view.invalidate()
        if (moving) { Choreographer.getInstance().postFrameCallback(frame); return }
        ticking = false
        if (Build.VERSION.SDK_INT >= 35) view.requestedFrameRate = View.REQUESTED_FRAME_RATE_CATEGORY_NO_PREFERENCE
        if (drag == Drag.None) settle()
        beat.arm()
    }

    private fun settle() {
        armBlink()
        if (kind == Kind.Hidden) when {
            quiet == Hide.Locked || dark -> park()
            idle == "pill" -> place(scr.rest, hotspot())
            else -> park()
        }
        else place(goal.box, true)
    }

    private fun paint(canvas: Canvas) {
        now.set(l.value, t.value, r.value, b.value)
        val alpha = bodyA.value.coerceIn(0f, 1f)
        if (kind == Kind.Hidden && shownKind == Kind.Hidden && !ticking && alpha < 0.01f) return
        if (quiet == Hide.Locked) return
        view.getLocationOnScreen(loc)
        canvas.save()
        canvas.translate(-loc[0].toFloat(), -loc[1].toFloat())
        // Pressed: the whole island gives a little
        val p = press.value
        if (p < 0.999f) canvas.scale(p, p, now.centerX(), scr.pill.centerY())
        reshape()
        val a = contentA.value.coerceIn(0f, 1f)
        val pulling = drag == Drag.Open || drag == Drag.Close
        if (alpha > 0.01f) {
            body.color = ui.surface
            body.alpha = (255 * alpha).toInt()
            canvas.drawPath(shape, body)
            // Visible edge where no camera hides it
            if (!scr.lens || scr.off) {
                rim.strokeWidth = ui.dp(1f)
                rim.color = ui.line
                rim.alpha = (Color.alpha(ui.line) * alpha).toInt()
                canvas.drawPath(shape, rim)
            }
        }
        val whole = canvas.save()
        trim(canvas)
        if (kind == Kind.Hidden && idle == "pill" && (drag == Drag.None || drag == Drag.Move)) {
            if (prefs.eyes) drawEyes(canvas, alpha) else drawOnline(canvas, alpha)
        }
        layer(canvas, shownScene, shownKind, if (pulling) a * leaving() else a)
        if (pulling) layer(canvas, dragged, draggedKind, entering())
        canvas.restoreToCount(whole)
        canvas.restore()
    }

    // Small green dot beside the lens: the laptop is in reach
    private fun drawOnline(c: Canvas, a: Float) {
        if (!pc.online || a < 0.01f) return
        val rest = scr.rest
        val hole = scr.hole
        val off = hole.width() / 2 + (rest.width() / 2 - hole.width() / 2) * 0.55f
        ui.dot(c, hole.centerX() + off, rest.centerY(), ui.dp(2.5f), ONLINE, a)
    }

    // Eyes beside the camera (as in Tepi); sleepy and dim while the laptop is away
    private fun drawEyes(c: Canvas, a: Float) {
        if (a < 0.01f) return
        val rest = scr.rest
        val hole = scr.hole
        val away = !pc.online
        val open = if (away) min(lid.value, SLEEPY) else lid.value
        val h = rest.height() * 0.42f * open.coerceIn(0.1f, 1f)
        val w = rest.height() * 0.22f
        val y = rest.centerY()
        val off = hole.width() / 2 + (rest.width() / 2 - hole.width() / 2) * 0.55f
        val look = gaze.value * w * 0.7f
        val tone = if (away) ui.faint else ui.ink
        for (i in -1..1 step 2) {
            val x = hole.centerX() + i * off + look
            eye.set(x - w / 2, y - h / 2, x + w / 2, y + h / 2)
            ui.fill(c, eye, w / 2, tone, a)
        }
    }
    private val eye = RectF()

    // Blink now and then while idle, sometimes a glance aside
    private var blinkArmed = false
    private val wake = Runnable { lid.to(1f, BLINK); kick() }
    private val glanceBack = Runnable { gaze.to(0f, GAZE); kick() }
    private val blink = Runnable {
        blinkArmed = false
        if (winking()) {
            val roll = Math.random()
            if (roll < 0.3) {
                gaze.to(if (Math.random() < 0.5) -1f else 1f, GAZE)
                main.removeCallbacks(glanceBack)
                main.postDelayed(glanceBack, 900L + (Math.random() * 700).toLong())
            } else {
                lid.to(0.12f, BLINK)
                main.postDelayed(wake, 110)
                // Now and then twice
                if (roll > 0.85) main.postDelayed({ if (winking()) { lid.to(0.12f, BLINK); main.postDelayed(wake, 110); kick() } }, 320)
            }
            kick()
        }
        armBlink()
    }

    private fun winking() = attached && !dark && kind == Kind.Hidden && idle == "pill" && prefs.eyes && !minimal && !still() && quiet == Hide.None

    private fun armBlink() {
        if (!winking()) { main.removeCallbacks(blink); blinkArmed = false; return }
        if (blinkArmed) return
        blinkArmed = true
        main.postDelayed(blink, 3500L + (Math.random() * 3500).toLong())
    }

    // Rounded boxes clip without a mask
    private val edge = Path()
    private val radii = FloatArray(8)
    private fun trim(c: Canvas) {
        val wide = now.width() - neck.value > 1f
        val low = min(if (wide) radB.value else rad.value, min(now.width(), now.height()) / 2)
        for (i in 0..7) radii[i] = if (wide && i < 4) 0f else low
        edge.rewind()
        edge.addRoundRect(now, radii, Path.Direction.CW)
        c.clipPath(edge)
    }

    private fun layer(c: Canvas, s: Scene?, k: Kind, a: Float) {
        // The field window fades along
        if (a <= 0.01f && s === write) input?.reveal(0f, now.bottom)
        if (a <= 0.01f || s == null || k == Kind.Hidden) return
        c.save()
        // Content settles in from slightly small
        if (!minimal) { val sc = 0.94f + 0.06f * a; c.scale(sc, sc, now.centerX(), now.top) }
        if (k == Kind.Compact) {
            wings()
            s.drawCompact(c, zoneL, zoneR, a)
        } else {
            frame(layout, content)
            s.drawPanel(c, content, a)
        }
        c.restore()
    }

    // Content area of a panel
    private fun frame(panel: RectF, out: RectF) =
        out.set(panel.left + ui.pad, scr.statusBottom + ui.s16, panel.right - ui.pad, panel.bottom - ui.pad)

    // Neck on the camera, inside the body
    private fun neckLeft(at: RectF, w: Float) = (scr.hole.centerX() - w / 2).coerceIn(at.left, max(at.left, at.right - w))

    // Both sides of the camera
    private fun zones(at: RectF, w: Float, outL: RectF, outR: RectF) {
        val pill = scr.pill
        val hole = scr.hole
        val left = neckLeft(at, w)
        // Keep content off the rounded ends
        val inset = max(ui.dp(7f), (pill.height() - ui.dp(22f)) / 2)
        val side = max(inset, pill.height() * 0.42f)
        val lo = left + side
        val hi = left + w - side
        val gapL = if (scr.lens) hole.left - ui.s12 else hole.centerX() - ui.s4
        val gapR = if (scr.lens) hole.right + ui.s12 else hole.centerX() + ui.s4
        val top = pill.top + inset
        val bottom = pill.bottom - inset
        val tight = ui.dp(16f)
        when {
            // Corner lens: both halves beside it
            gapL - lo < tight -> { val mid = (gapR + hi) / 2; outL.set(gapR, top, mid - ui.s4, bottom); outR.set(mid + ui.s4, top, hi, bottom) }
            hi - gapR < tight -> { val mid = (lo + gapL) / 2; outL.set(lo, top, mid - ui.s4, bottom); outR.set(mid + ui.s4, top, gapL, bottom) }
            else -> { outL.set(lo, top, gapL, bottom); outR.set(gapR, top, hi, bottom) }
        }
    }

    // Final wings ride the growing edges
    private fun wings() {
        val w = min(neck.value, now.width())
        if (kind != Kind.Compact || goal.neck <= w) { zones(now, w, zoneL, zoneR); return }
        zones(goal.box, goal.neck, zoneL, zoneR)
        val d = neckLeft(now, w) - neckLeft(goal.box, goal.neck)
        if (zoneL.left < scr.hole.right) zoneL.offset(d, 0f)
        if (zoneR.right > scr.hole.left) zoneR.offset(d + w - goal.neck, 0f)
    }

    // Still shapes reuse the last path
    private fun reshape() {
        var same = true
        for (i in shaped.indices) if (shapeKey[i] != shaped[i].value) { shapeKey[i] = shaped[i].value; same = false }
        if (same) return
        shape.rewind()
        val w = now.width()
        val nk = neck.value.coerceIn(0f, max(0f, w))
        val nl = neckLeft(now, nk)
        val rb = radB.value
        Contour.outline(pen, now.left, now.top, now.right, now.bottom, nl, nl + nk, split.value, rad.value, rb, ui.dp(12f), rb >= ui.dp(16f))
    }

    // Touch
    private var downX = 0f
    private var downY = 0f
    private var pressed = false
    private var acted = false
    private var speed: VelocityTracker? = null
    private var drag = Drag.None
    private var dragged: Scene? = null
    private var draggedKind = Kind.Hidden
    private var pull = 0f
    private var past = false

    // Screen off: no lift will come
    private fun let() {
        main.removeCallbacks(longPress)
        if (drag == Drag.Page) panel.halt()
        pressed = false
        drag = Drag.None
        dragged = null
        speed?.recycle()
        speed = null
    }

    // Long press: a card makes it small; the pill can then be moved
    private var movable = false
    private val longPress = Runnable {
        if (pressed && !acted && drag == Drag.None) {
            acted = true
            if (!locked) view.performHapticFeedback(HapticFeedbackConstants.LONG_PRESS)
            if (kind == Kind.Panel) { shut(); refresh() } else movable = true
        }
    }

    private fun inside(x: Float, y: Float): Boolean {
        if (kind == Kind.Hidden) {
            box.set(scr.rest)
            box.inset(-ui.s8, 0f)
            return hotspot() && x >= box.left && x <= box.right && y <= box.bottom
        }
        return x >= now.left && x <= now.right && y <= now.bottom
    }

    // A tap anywhere else: the panel closes, a card becomes its small pill
    private fun outside() {
        if (pressed || drag != Drag.None || opened === write || kind != Kind.Panel) return
        when {
            opened === panel -> opened = null
            opened != null -> return
            primary === ask || primary === doneScene -> primary?.dismiss()
            else -> return
        }
        refresh()
    }

    // A prompt card left alone turns into its pill
    private var askKey = ""
    private val shrinkAsk = Runnable {
        if (!pressed && opened == null && kind == Kind.Panel && primary === ask) { ask.dismiss(); refresh() }
    }

    private fun armAsk() {
        val k = if (kind == Kind.Panel && opened == null && primary === ask) ask.describe() else ""
        if (k == askKey) return
        askKey = k
        main.removeCallbacks(shrinkAsk)
        if (k.isNotEmpty()) main.postDelayed(shrinkAsk, ASK_MS)
    }

    // Screen positions: the window itself moves
    private fun track(e: MotionEvent) {
        val copy = MotionEvent.obtain(e)
        copy.setLocation(e.rawX, e.rawY)
        speed?.addMovement(copy)
        copy.recycle()
    }

    private fun touch(e: MotionEvent): Boolean {
        when (e.actionMasked) {
            MotionEvent.ACTION_OUTSIDE -> { outside(); return false }
            MotionEvent.ACTION_DOWN -> {
                if (!inside(e.rawX, e.rawY)) { outside(); return false }
                downX = e.rawX
                downY = e.rawY
                pressed = true
                acted = false
                movable = false
                speed?.recycle()
                speed = VelocityTracker.obtain()
                track(e)
                main.postDelayed(longPress, 500)
                primary?.touched()
                // Still in use: timers start again
                if (opened === panel) armClose()
                if (askKey.isNotEmpty()) { main.removeCallbacks(shrinkAsk); main.postDelayed(shrinkAsk, ASK_MS) }
                if (!minimal) { press.to(PRESSED, PRESS); kick() }
            }
            MotionEvent.ACTION_MOVE -> if (pressed) { track(e); move(e.rawX, e.rawY) }
            MotionEvent.ACTION_UP -> lift(e, true)
            MotionEvent.ACTION_CANCEL -> lift(e, false)
        }
        return true
    }

    private fun move(x: Float, y: Float) {
        val dx = x - downX
        val dy = y - downY
        if (drag == Drag.None) {
            if (hypot(dx, dy) < ui.s8 || (acted && !movable)) return
            main.removeCallbacks(longPress)
            release()
            drag = when {
                // The idle pill follows the finger; a working pill after a long press
                kind == Kind.Hidden || (movable && kind == Kind.Compact) -> startMove()
                abs(dy) > abs(dx) -> if (dy > 0) startOpen() else startClose()
                // Sideways on the agent panel: tabs, or back from a session
                kind == Kind.Panel && opened === panel && primary === panel -> { panel.grab(); Drag.Page }
                else -> Drag.Spent
            }
            // Start from here, without a jump
            if (drag == Drag.Open || drag == Drag.Close) downY = y
            if (drag == Drag.Move) { downX = x; downY = y }
            if (drag == Drag.Page) downX = x
            return
        }
        when (drag) {
            Drag.Open -> follow(dy)
            Drag.Close -> follow(-dy)
            Drag.Move -> moveTo(dx, dy)
            Drag.Page -> turn(dx)
            else -> Unit
        }
    }

    // The page follows the finger one to one; the body grows toward the neighbour's height
    private fun turn(dx: Float) {
        val instant = calm()
        panel.swipe(dx, instant)
        if (!instant) {
            aim(Kind.Panel, panel, goal)
            layout.set(goal.box)
            b.snap(goal.box.bottom)
            if (b.value + ui.s8 > lp.y + lp.height) {
                box.set(goal.box)
                box.union(l.value, t.value, r.value, b.value)
                place(box, true)
            }
        }
        view.invalidate()
    }

    private fun pageTick() {
        if (locked) return
        view.performHapticFeedback(if (Build.VERSION.SDK_INT >= 34) HapticFeedbackConstants.SEGMENT_TICK else HapticFeedbackConstants.CLOCK_TICK)
    }

    private fun lift(e: MotionEvent, done: Boolean) {
        main.removeCallbacks(longPress)
        release()
        if (!pressed) return
        pressed = false
        track(e)
        val v = speed
        v?.computeCurrentVelocity(1000, ui.dp(4000f))
        val vx = v?.xVelocity ?: 0f
        val vy = v?.yVelocity ?: 0f
        v?.recycle()
        speed = null
        when (drag) {
            Drag.Open -> drop(done && (pull > OPEN_AT || vy > ui.dp(FLING_DP)) && vy > -ui.dp(FLING_DP), vy)
            Drag.Close -> drop(done && (pull > OPEN_AT || -vy > ui.dp(FLING_DP)) && -vy > -ui.dp(FLING_DP), -vy)
            Drag.Move -> endMove()
            Drag.Page -> {
                drag = Drag.None
                if (panel.letGo(e.rawX - downX, if (done) vx else 0f, done, calm())) pageTick()
                refresh()
                kick()
            }
            Drag.Spent -> { drag = Drag.None; refresh() }
            Drag.None -> if (done && !acted) tap(e.rawX, e.rawY)
        }
    }

    private fun release() {
        if (press.target == 1f) return
        press.to(1f, OPEN_TALL)
        kick()
    }

    // Moving the notch: offsets from the camera, kept in the status band
    private var moveX = 0f
    private var moveY = 0f
    private var nearHome = true

    private fun startMove(): Drag {
        moveX = scr.shiftX
        moveY = scr.shiftY
        nearHome = hypot(moveX, moveY) < ui.dp(SNAP_DP)
        lateTune = null
        haptic()
        return Drag.Move
    }

    private fun moveTo(dx: Float, dy: Float) {
        scr.nudge(moveX + dx, moveY + dy)
        val near = hypot(scr.shiftX, scr.shiftY) < ui.dp(SNAP_DP)
        // A tick where letting go puts it back on the camera
        if (near != nearHome) { nearHome = near; if (near) buzz(false) }
        aim(kind, primary, goal)
        snap(goal)
        box.set(goal.box)
        place(box, true)
        view.invalidate()
    }

    private fun endMove() {
        drag = Drag.None
        if (hypot(scr.shiftX, scr.shiftY) < ui.dp(SNAP_DP)) scr.nudge(0f, 0f)
        val d = ui.dp(1f)
        prefs.notchAt(scr.landscape, scr.shiftX / d, scr.shiftY / d)
        refresh()
    }

    // Pulling down opens a small prompt into its card, or the working pill into the agent panel
    private fun startOpen(): Drag {
        val p = primary
        val s = when {
            kind != Kind.Compact || p == null -> null
            p.grows() -> p
            p === work -> panel
            else -> null
        } ?: return Drag.Spent
        if (minimal || still()) { buzz(true); if (s === panel) expand() else s.grow(); refresh(); return Drag.Spent }
        if (s === panel) panel.reset()
        dragged = s
        draggedKind = Kind.Panel
        aim(Kind.Panel, s, to)
        begin()
        layout.set(to.box)
        return Drag.Open
    }

    // Pulling up makes a card small, or puts a pill away
    private fun startClose(): Drag {
        val s = primary ?: return Drag.Spent
        if (kind == Kind.Hidden || opened === write || (kind == Kind.Compact && !s.dismissable())) return Drag.Spent
        if (minimal || still()) { buzz(false); shut(); refresh(); return Drag.Spent }
        if (kind == Kind.Panel && s.shrinks()) { dragged = s; draggedKind = Kind.Compact }
        else {
            pick(null, s)
            dragged = first
            draggedKind = picked
            // More cards waiting: leave into the lens
            if (draggedKind == Kind.Panel) { dragged = null; draggedKind = Kind.Hidden }
        }
        aim(draggedKind, dragged, to)
        begin()
        return Drag.Close
    }

    private fun begin() {
        lateTune = null
        read(from)
        pull = 0f
        past = false
        box.set(from.box)
        box.union(to.box)
        place(box, true)
        kick()
    }

    private fun shut() { if (opened != null) opened = null else primary?.dismiss() }

    private fun buzz(open: Boolean) {
        if (locked) return
        view.performHapticFeedback(when {
            open && Build.VERSION.SDK_INT >= 34 -> HapticFeedbackConstants.GESTURE_THRESHOLD_ACTIVATE
            open && Build.VERSION.SDK_INT >= 30 -> HapticFeedbackConstants.CONFIRM
            !open && Build.VERSION.SDK_INT >= 30 -> HapticFeedbackConstants.GESTURE_END
            else -> HapticFeedbackConstants.CONTEXT_CLICK
        })
    }

    // Finger distance to progress, eased at end
    private fun follow(d: Float) {
        val p = if (d <= 0f) 0f else 1f - exp(-d / ui.dp(PULL_DP))
        pull = p
        l.snap(mix(from.box.left, to.box.left, p)); t.snap(mix(from.box.top, to.box.top, p))
        r.snap(mix(from.box.right, to.box.right, p)); b.snap(mix(from.box.bottom, to.box.bottom, p))
        neck.snap(mix(from.neck, to.neck, p)); split.snap(mix(from.split, to.split, p))
        rad.snap(mix(from.rt, to.rt, p)); radB.snap(mix(from.rb, to.rb, p))
        if (p > OPEN_AT != past) {
            past = !past
            if (past) buzz(true) else if (Build.VERSION.SDK_INT >= 34 && !locked) view.performHapticFeedback(HapticFeedbackConstants.GESTURE_THRESHOLD_DEACTIVATE)
        }
        view.invalidate()
    }

    private fun leaving() = (1f - pull / OPEN_AT).coerceIn(0f, 1f)
    private fun entering() = ((pull - OPEN_AT) / (0.8f - OPEN_AT)).coerceIn(0f, 1f)

    private fun drop(go: Boolean, v: Float) {
        val was = drag
        val into = entering()
        val left = leaving() * contentA.value
        // Finger speed becomes spring speed
        val rate = ((1f - pull) / ui.dp(PULL_DP) * v).coerceIn(-14f, 14f)
        val back = if (go) rate else min(rate, 0f)
        if (go) {
            if (was == Drag.Open) { if (dragged === panel) opened = panel else dragged?.grow() }
            else { buzz(false); shut() }
            adopt = into > 0f
            contentA.snap(if (adopt) into else left)
        } else contentA.snap(if (shownKind == Kind.Hidden) 0f else left)
        refresh()
        drag = Drag.None
        dragged = null
        if (!go && shownKind != Kind.Hidden && shownKey == wantedKey) contentA.to(1f, FADE_IN)
        l.push((to.box.left - from.box.left) * back); r.push((to.box.right - from.box.right) * back)
        t.push((to.box.top - from.box.top) * back); b.push((to.box.bottom - from.box.bottom) * back)
        neck.push((to.neck - from.neck) * back)
        kick()
    }

    // Tap on the idle pill opens the panel; moved off the camera, a double tap brings it back
    private var lastTap = 0L
    private val single = Runnable { if (kind == Kind.Hidden && hotspot()) { haptic(); expand() } }

    private fun tap(x: Float, y: Float) {
        when (kind) {
            Kind.Hidden -> {
                if (!scr.off) { haptic(); expand(); return }
                val at = SystemClock.uptimeMillis()
                main.removeCallbacks(single)
                if (at - lastTap < DOUBLE_MS) { lastTap = 0L; goHome(); return }
                lastTap = at
                main.postDelayed(single, DOUBLE_MS)
            }
            Kind.Compact -> {
                val s = primary
                if (s != null && !s.tapCompact() && s.grows()) { haptic(); s.grow() }
            }
            Kind.Panel -> when {
                // Neck around the camera makes it small
                y < scr.statusBottom -> shut()
                else -> primary?.tap(x, y)
            }
        }
        refresh()
    }

    // Double tap with a screen reader
    private fun click() {
        if (kind != Kind.Panel) tap(now.centerX(), scr.pill.centerY())
    }

    @Suppress("DEPRECATION")
    private fun defaultDisplay(): Display = displays.getDisplay(Display.DEFAULT_DISPLAY) ?: wm.defaultDisplay

    // The window itself: draws the capsule, takes the touches
    @SuppressLint("ViewConstructor")
    private inner class Notch(c: Context) : View(c) {
        init {
            importantForAccessibility = IMPORTANT_FOR_ACCESSIBILITY_YES
            isClickable = true
        }

        override fun onDraw(canvas: Canvas) = paint(canvas)

        @SuppressLint("ClickableViewAccessibility")
        override fun onTouchEvent(event: MotionEvent) = touch(event)

        override fun performClick(): Boolean {
            super.performClick()
            click()
            return true
        }

        override fun onApplyWindowInsets(insets: WindowInsets): WindowInsets {
            onInsets(insets)
            return super.onApplyWindowInsets(insets)
        }

        override fun onConfigurationChanged(newConfig: Configuration?) {
            super.onConfigurationChanged(newConfig)
            configChanged()
        }
    }

    // Last: every property above is ready before the window goes up
    init {
        attach()
    }

    companion object {
        // No flash when bars slip mid-game
        private const val BACK_MS = 400L
        private const val LAG_MS = 24L
        private const val WIDE_DP = 640f
        private const val BIG_WIDE_DP = 640f
        private const val PULL_DP = 140f
        private const val FLING_DP = 600f
        private const val OPEN_AT = 0.35f
        private const val PRESSED = 0.965f
        // Prompts pass through fullscreen apps
        private const val URGENT = 95
        // Hidden for an hour: prompts and finished turns still come
        private const val URGENT_HOUR = 80
        private const val HOUR_MS = 60L * 60 * 1000
        // Panel left alone closes; a prompt card becomes its pill
        private const val CLOSE_MS = 30_000L
        private const val ASK_MS = 60_000L
        // Let go this near the camera and it snaps back
        private const val SNAP_DP = 28f
        private const val DOUBLE_MS = 280L
        // Lids while the laptop is away
        private const val SLEEPY = 0.3f
        private val BLINK = Tune(2200f, 90f)
        private val GAZE = Tune(260f, 26f)
        private val ONLINE = Color.rgb(52, 199, 89)
        private val OPEN_WIDE = Tune(340f, 29f)
        private val OPEN_TALL = Tune(300f, 29f)
        private val CLOSE = Tune(420f, 41f)
        private val MIN = Tune(1600f, 80f)
        private val SNAP = Tune(1600f, 80f)
        private val FADE_IN = Tune(420f, 41f)
        private val FADE_OUT = Tune(900f, 60f)
        private val FADE_LENS = Tune(700f, 53f)
        private val PRESS = Tune(1400f, 60f)

        private fun mix(a: Float, b: Float, k: Float) = a + (b - a) * k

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
