package id.pejuang.agentbridge

import android.content.Intent
import android.content.pm.PackageManager
import android.content.res.ColorStateList
import android.graphics.Color
import android.graphics.drawable.GradientDrawable
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.text.TextUtils
import android.view.Gravity
import android.view.View
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.TextView

// First run: a few permissions, one at a time, then the QR scanner. After that: connected, done.
class MainActivity : Page() {
    private val pc get() = Hub.pc(this)
    private val watcher: () -> Unit = { if (stamp() != seen) rebuild() }
    private var seen = ""
    // A pairing runs right now
    private var pairing = false
    private var failed = false
    // The scanner opens by itself once per visit to the scan step
    private var scanned = false
    private var manual = false
    // agentbridge://pair link from the system camera or a browser, used once
    private var link: String? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        link = if (savedInstanceState == null) intent?.data?.toString() else null
        scanned = savedInstanceState?.getBoolean(SCANNED) ?: false
        super.onCreate(savedInstanceState)
    }

    override fun onSaveInstanceState(out: Bundle) {
        super.onSaveInstanceState(out)
        out.putBoolean(SCANNED, scanned)
    }

    override fun onNewIntent(i: Intent) {
        super.onNewIntent(i)
        i.data?.toString()?.let { link = it; rebuild() }
    }

    override fun onResume() {
        super.onResume()
        Hub.watch(watcher)
        Link.start(this)
        Link.refresh()
        rebuild()
    }

    override fun onPause() {
        Hub.unwatch(watcher)
        super.onPause()
    }

    override fun onRequestPermissionsResult(code: Int, names: Array<out String>, got: IntArray) {
        super.onRequestPermissionsResult(code, names, got)
        rebuild()
    }

    private fun stamp() = pc.run { "$paired$online$relayed$name" + asks.joinToString { "${it.id}" } + runs.joinToString { "${it.handle}${it.state}${it.activity}${it.waiting.size}${it.wait}${it.model}${it.ctx?.pct}" } + quota?.let { q -> "${q.fiveHour?.pct}${q.sevenDay?.pct}" }.orEmpty() + done.joinToString { "${it.id}${it.waiting}" } }

    override fun build() {
        seen = stamp()
        val raw = link
        if (raw != null) {
            link = null
            val got = pc.parseLink(raw)
            // Never rebuild from inside build: start right after it
            if (got != null) { scanned = true; pairing = true; col.post { pairing = false; pair(got) }; busyScreen(); return }
            toast(getString(R.string.qr_bad))
        }
        if (pairing) { busyScreen(); return }
        if (!pc.paired) {
            val step = nextStep()
            if (step != null) { permission(step); return }
            scan()
            return
        }
        home()
    }

    // Permissions worth asking for, in order; each asked once, skipping is fine
    private fun nextStep(): String? = STEPS.firstOrNull { !prefs.bool("ask.$it", false) && !granted(it) }

    private fun granted(step: String) = when (step) {
        NOTIFY -> Build.VERSION.SDK_INT < 33 || checkSelfPermission(android.Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED
        OVERLAY -> Settings.canDrawOverlays(this)
        BATTERY -> Oem.batteryFree(this)
        else -> true
    }

    private fun ask(step: String) {
        prefs.set("ask.$step", true)
        try {
            when (step) {
                NOTIFY -> if (Build.VERSION.SDK_INT >= 33) requestPermissions(arrayOf(android.Manifest.permission.POST_NOTIFICATIONS), 1) else rebuild()
                OVERLAY -> startActivity(Intent(Settings.ACTION_MANAGE_OVERLAY_PERMISSION, Uri.parse("package:$packageName")))
                BATTERY -> Oem.askBattery(this)
            }
        } catch (_: Exception) { rebuild() }
    }

    private fun permission(step: String) {
        val all = STEPS.filter { !granted(it) || prefs.bool("ask.$it", false) }
        val n = all.indexOf(step) + 1
        val (_, foot) = stage(when (step) {
            NOTIFY -> Icon.Bell
            OVERLAY -> Icon.Layers
            else -> Icon.Battery
        }, getString(R.string.setup_step, n, all.size), getString(when (step) {
            NOTIFY -> R.string.setup_notify
            OVERLAY -> R.string.setup_overlay
            else -> R.string.setup_battery
        }), getString(when (step) {
            NOTIFY -> R.string.setup_notify_why
            OVERLAY -> R.string.setup_overlay_why
            else -> R.string.setup_battery_why
        }), n - 1, all.size)
        foot.stack(cta(getString(R.string.grant), icon = Icon.Check) { ask(step) })
        foot.stack(cta(getString(R.string.skip), false) { prefs.set("ask.$step", true); rebuild() })
    }

    private fun scan() {
        val scanner = Scan.available(this)
        val typing = !scanner || manual
        val (body, foot) = stage(if (typing) Icon.Key else Icon.Scan, getString(R.string.app_name),
            getString(if (typing) R.string.pc_type else R.string.scan_title), getString(R.string.scan_why))
        if (failed) body.addView(small(getString(R.string.pc_failed)).apply {
            gravity = Gravity.CENTER
            setTextColor(ink)
            accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
            setPadding(dpi(16f), dpi(12f), dpi(16f), dpi(12f))
            background = GradientDrawable().apply { setColor(fill); cornerRadius = dp(14f) }
        }, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply { topMargin = dpi(20f) })
        if (typing) { typed(body, foot, scanner); return }
        foot.stack(cta(getString(R.string.scan_qr), icon = Icon.Scan) { openScanner() })
        // Straight to the camera the first time
        if (!scanned && !failed) { scanned = true; col.post { openScanner() } }
        foot.stack(cta(getString(R.string.pc_type), false) { manual = true; rebuild() })
    }

    private fun openScanner() = Scan.qr(this, { raw ->
        val got = pc.parseLink(raw)
        if (got == null) toast(getString(R.string.qr_bad)) else pair(got)
    })

    // Fallback: the link or the code typed by hand
    private fun typed(body: LinearLayout, foot: LinearLayout, scanner: Boolean) {
        val host = field(getString(R.string.pc_address))
        val code = field(getString(R.string.pc_code))
        code.inputType = android.text.InputType.TYPE_CLASS_TEXT or android.text.InputType.TYPE_TEXT_FLAG_CAP_CHARACTERS
        val bad = problem()
        lateinit var go: TextView
        go = cta(getString(R.string.pc_pair), icon = Icon.Link) {
            val h = host.text.toString().trim()
            val c = code.text.toString().trim()
            // A whole agentbridge:// link pasted in either field
            (pc.parseLink(h) ?: pc.parseLink(c))?.let { pair(it); return@cta }
            val web = h.startsWith("https://", ignoreCase = true)
            val okAddress = if (web) pc.relayOf(h) != null else pc.lanOf(h) != null
            if (!okAddress || c.replace("-", "").length != 12) { bad.say(getString(R.string.pc_bad)); return@cta }
            bad.say(null)
            pair(PairLink(if (web) emptyList() else listOf(h), if (web) h else "", c))
        }
        code.enter { go.performClick() }
        // Fields on one card in the middle; the button sits at the foot
        val box = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dpi(16f), dpi(16f), dpi(16f), dpi(16f))
            background = GradientDrawable().apply { setColor(card); cornerRadius = dp(20f) }
        }
        for (v in listOf(named(getString(R.string.pc_address_name), host), named(getString(R.string.pc_code_name), code), bad))
            box.addView(v, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply { if (box.childCount > 0) topMargin = dpi(12f) })
        body.addView(box, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply { topMargin = dpi(24f) })
        foot.stack(go)
        if (scanner) foot.stack(cta(getString(R.string.scan_qr), false, Icon.Scan) { openScanner() })
    }

    private fun pair(l: PairLink) {
        if (pairing) return
        pairing = true
        failed = false
        rebuild()
        work({ pc.pairAny(l.hosts, l.relay, l.code) }) { ok ->
            pairing = false
            failed = !ok
            if (ok) {
                prefs.setupDone = true
                prefs.enabled = true
                Link.start(this)
            }
            rebuild()
        }
    }

    private fun busyScreen() {
        val (body, _) = stage(Icon.Laptop, getString(R.string.app_name), getString(R.string.pc_pairing) + "…", getString(R.string.pairing_why))
        body.addView(ProgressBar(this).apply {
            isIndeterminate = true
            indeterminateTintList = ColorStateList.valueOf(ink)
            contentDescription = getString(R.string.pc_pairing)
        }, LinearLayout.LayoutParams(dpi(32f), dpi(32f)).apply { gravity = Gravity.CENTER_HORIZONTAL; topMargin = dpi(28f) })
    }

    private fun home() {
        val name = pc.name.ifEmpty { pc.where }
        setTitle(getString(R.string.app_name))
        col.addView(hero(name), LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply { topMargin = dpi(4f) })
        autostartHint()
        if (pc.online && pc.asks.isEmpty() && pc.runs.isEmpty()) {
            label(getString(R.string.home_sessions))
            empty(Icon.Check, getString(R.string.home_empty), getString(R.string.home_idle))
        }
        if (pc.asks.isNotEmpty()) {
            label(getString(R.string.home_asks))
            val g = group()
            for (a in pc.asks) row(g, Alerts.title(this, a), listOf(a.project, a.key).filter { it.isNotEmpty() }.joinToString(" · "), icon = Icon.Hand, key = "ask.${a.id}") {
                startActivity(Intent(this, Request::class.java).putExtra(Confirm.ID, a.id))
            }
        }
        if (pc.runs.isNotEmpty()) {
            label(getString(R.string.home_sessions))
            val g = group()
            for (r in pc.runs) {
                val title = r.project.ifEmpty { r.agent }
                val detail = listOf(if (r.project.isEmpty()) "" else r.agent, shortModel(r.model), r.ctx?.let { "ctx ${it.pct}%" }.orEmpty(), r.activity).filter { it.isNotEmpty() }.joinToString(" · ") +
                    if (r.waiting.isNotEmpty()) " · " + resources.getQuantityString(R.plurals.queue_n, r.waiting.size, r.waiting.size) else ""
                row(g, title, detail, chip(SessionPage.state(this, r.state), SessionPage.tone(r.state)), Icon.Code, key = "run.${r.handle}.${r.project}") {
                    SessionPage.open(this, r.handle, r.project)
                }
            }
        }
        val fin = pc.done.take(5)
        if (fin.isNotEmpty()) {
            label(getString(R.string.home_done))
            val g = group()
            for (d in fin) row(g, Finished.title(this, d), d.project.ifEmpty { null }, if (d.waiting) chip(getString(R.string.done_waiting), 2) else null,
                if (d.waiting) Icon.Reply else Icon.Check, key = "done.${d.id}") { startActivity(Finished.page(this, d.id)) }
        }
        label(getString(R.string.app_name))
        row(group(), getString(R.string.advanced), getString(R.string.advanced_sub), icon = Icon.Sliders, key = "advanced") {
            startActivity(Intent(this, Advanced::class.java))
        }
    }

    // Black like the island card (Tepi's home): laptop, route, state
    private fun hero(name: String) = LinearLayout(this).apply {
        orientation = LinearLayout.VERTICAL
        setPadding(dpi(20f), dpi(20f), dpi(20f), dpi(20f))
        background = GradientDrawable().apply { setColor(Color.BLACK); cornerRadius = dp(28f); setStroke(maxOf(1, dpi(1f)), withAlpha(Color.WHITE, 40)) }
        val white = Color.WHITE
        addView(LinearLayout(context).apply {
            gravity = Gravity.CENTER_VERTICAL
            addView(View(context).apply {
                background = IconDrawable(Icon.Laptop, white, dpi(44f), withAlpha(white, 28), dp(14f))
                importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
            }, LinearLayout.LayoutParams(dpi(44f), dpi(44f)))
            addView(View(context), LinearLayout.LayoutParams(0, 0, 1f))
            val route = getString(when {
                !pc.online -> R.string.route_off
                pc.relayed -> R.string.route_relay
                else -> R.string.route_lan
            })
            addView(text(route, 12f, if (pc.online) white else withAlpha(white, 170), bold = true).apply {
                maxLines = 1
                gravity = Gravity.CENTER
                minHeight = dpi(28f)
                setPadding(dpi(12f), dpi(4f), dpi(12f), dpi(4f))
                background = GradientDrawable().apply { setColor(withAlpha(white, 28)); cornerRadius = dp(14f) }
            })
        }, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT))
        addView(heading(text(name, 24f, white, bold = true)).apply {
            letterSpacing = -0.01f
            maxLines = 2
            ellipsize = TextUtils.TruncateAt.END
        }, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply { topMargin = dpi(16f) })
        addView(LinearLayout(context).apply {
            isBaselineAligned = false
            val said = text(getString(if (pc.online) R.string.home_on else R.string.home_waiting), 15f, withAlpha(white, 230), bold = true).apply { setPadding(dpi(8f), 0, 0, 0) }
            // Level with the first line of text
            val mid = said.paint.fontMetrics.run { -top - said.textSize * 0.34f }
            addView(lamp(pc.online, true), LinearLayout.LayoutParams(dpi(8f), dpi(8f)).apply { topMargin = (mid - dp(4f)).toInt().coerceAtLeast(0) })
            addView(said, LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f))
        }, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply { topMargin = dpi(4f) })
        addView(text(when {
            pc.online && pc.relayed -> getString(R.string.pc_online_relay, name)
            pc.online -> getString(R.string.pc_online, name)
            pc.relay.isNotEmpty() -> getString(R.string.pc_offline_relay, name)
            else -> getString(R.string.pc_offline, name)
        }, 13f, withAlpha(white, 170)).apply { setLineSpacing(0f, 1.1f) },
            LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply { topMargin = dpi(4f) })
        // Plan limits from the laptop (protocol 6)
        val q = pc.quota
        if (pc.online && q != null) {
            val parts = listOfNotNull(q.fiveHour?.let { getString(R.string.notch_quota_5h, it.pct) }, q.sevenDay?.let { getString(R.string.notch_quota_7d, it.pct) })
            val at = q.fiveHour?.resetsAt?.takeIf { it > System.currentTimeMillis() }
            val line = parts.joinToString(" · ") + if (at != null) " · " + getString(R.string.notch_resets, Words.time(at, this@MainActivity)) else ""
            addView(text(line, 13f, withAlpha(white, 200), bold = true),
                LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply { topMargin = dpi(10f) })
        }
    }

    // HyperOS/MIUI and friends kill background apps unless autostart is on: one hint, once
    private fun autostartHint() {
        if (!Oem.hasAutostart || prefs.bool(AUTOSTART_SEEN, false)) return
        val g = group()
        row(g, getString(R.string.autostart, Oem.name), getString(R.string.autostart_why), icon = Icon.Power, key = "autostart")
        val acts = LinearLayout(this).apply { gravity = Gravity.CENTER_VERTICAL; setPadding(dpi(16f), dpi(4f), dpi(16f), dpi(16f)) }
        acts.cell(button(getString(R.string.later), false) { prefs.set(AUTOSTART_SEEN, true); rebuild() })
        acts.cell(button(getString(R.string.open)) { prefs.set(AUTOSTART_SEEN, true); Oem.openAutostart(this) })
        g.addView(acts, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT))
    }

    companion object {
        private const val NOTIFY = "notify"
        private const val OVERLAY = "overlay"
        private const val BATTERY = "battery"
        private val STEPS = listOf(NOTIFY, OVERLAY, BATTERY)
        private const val SCANNED = "scanned"
        const val AUTOSTART_SEEN = "hint.autostart"
    }
}
