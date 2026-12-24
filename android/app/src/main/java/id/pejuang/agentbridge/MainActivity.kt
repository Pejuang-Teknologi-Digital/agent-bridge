package id.pejuang.agentbridge

import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.Gravity
import android.widget.LinearLayout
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

    private fun stamp() = pc.run { "$paired$online$relayed$name" + asks.joinToString { "${it.id}" } + runs.joinToString { "${it.handle}${it.state}${it.activity}${it.queue.size}" } + done.joinToString { "${it.id}${it.waiting}" } }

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
        hero(getString(R.string.setup_step, n, all.size), getString(when (step) {
            NOTIFY -> R.string.setup_notify
            OVERLAY -> R.string.setup_overlay
            else -> R.string.setup_battery
        }), getString(when (step) {
            NOTIFY -> R.string.setup_notify_why
            OVERLAY -> R.string.setup_overlay_why
            else -> R.string.setup_battery_why
        }))
        addButton(button(getString(R.string.grant), icon = Icon.Check) { ask(step) }, 24f)
        addButton(button(getString(R.string.skip), false) { prefs.set("ask.$step", true); rebuild() }, 8f)
    }

    private fun scan() {
        val scanner = Scan.available(this)
        hero(getString(R.string.app_name), getString(R.string.scan_title), getString(R.string.scan_why))
        if (failed) note(getString(R.string.pc_failed))
        if (scanner) {
            addButton(button(getString(R.string.scan_qr), icon = Icon.Scan) { openScanner() }, 24f)
            // Straight to the camera the first time
            if (!scanned && !failed) { scanned = true; col.post { openScanner() } }
        }
        if (scanner && !manual) addButton(button(getString(R.string.pc_type), false) { manual = true; rebuild() }, 8f)
        else typed()
    }

    private fun openScanner() = Scan.qr(this, { raw ->
        val got = pc.parseLink(raw)
        if (got == null) toast(getString(R.string.qr_bad)) else pair(got)
    })

    // Fallback: the link or the code typed by hand
    private fun typed() {
        label(getString(R.string.pc_type))
        val g = group()
        val host = field(getString(R.string.pc_address))
        val code = field(getString(R.string.pc_code))
        code.inputType = android.text.InputType.TYPE_CLASS_TEXT or android.text.InputType.TYPE_TEXT_FLAG_CAP_CHARACTERS
        val bad = problem()
        lateinit var go: TextView
        go = button(getString(R.string.pc_pair)) {
            val h = host.text.toString().trim()
            val c = code.text.toString().trim()
            // A whole agentbridge:// link pasted in either field
            (pc.parseLink(h) ?: pc.parseLink(c))?.let { pair(it); return@button }
            val web = h.startsWith("https://", ignoreCase = true)
            val okAddress = if (web) pc.relayOf(h) != null else pc.lanOf(h) != null
            if (!okAddress || c.replace("-", "").length != 12) { bad.say(getString(R.string.pc_bad)); return@button }
            bad.say(null)
            pair(PairLink(if (web) emptyList() else listOf(h), if (web) h else "", c))
        }
        code.enter { go.performClick() }
        form(g, named(getString(R.string.pc_address_name), host), named(getString(R.string.pc_code_name), code), bad, go)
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
        hero(getString(R.string.app_name), getString(R.string.pc_pairing) + "…", getString(R.string.pairing_why))
    }

    // Big title block, centred feel without a custom layout
    private fun hero(over: String, title: String, why: String) {
        setTitle(title)
        col.addView(text(over, 13f, sub).apply { setPadding(0, dpi(48f), 0, dpi(6f)) })
        col.addView(heading(text(title, 30f, ink, bold = true)).apply { letterSpacing = -0.01f })
        col.addView(text(why, 16f, sub).apply { setPadding(0, dpi(10f), 0, 0); setLineSpacing(0f, 1.15f) })
    }

    private fun home() {
        val name = pc.name.ifEmpty { pc.where }
        hero(getString(R.string.app_name), getString(if (pc.online) R.string.home_on else R.string.home_waiting), when {
            pc.online && pc.relayed -> getString(R.string.pc_online_relay, name)
            pc.online -> getString(R.string.pc_online, name)
            pc.relay.isNotEmpty() -> getString(R.string.pc_offline_relay, name)
            else -> getString(R.string.pc_offline, name)
        })
        if (pc.online && pc.asks.isEmpty() && pc.runs.isEmpty()) note(getString(R.string.home_idle))
        autostartHint()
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
                val detail = listOf(SessionPage.state(this, r.state), r.activity).filter { it.isNotEmpty() }.joinToString(" · ") +
                    if (r.queue.isNotEmpty()) " · " + resources.getQuantityString(R.plurals.queue_n, r.queue.size, r.queue.size) else ""
                row(g, listOf(r.agent, r.project).filter { it.isNotEmpty() }.joinToString(" · "), detail, icon = Icon.Code, key = "run.${r.handle}.${r.project}") {
                    startActivity(Intent(this, SessionPage::class.java).putExtra(SessionPage.HANDLE, r.handle).putExtra(SessionPage.PROJECT, r.project))
                }
            }
        }
        val fin = pc.done.take(5)
        if (fin.isNotEmpty()) {
            label(getString(R.string.home_done))
            val g = group()
            for (d in fin) row(g, Finished.title(this, d), listOf(d.project, if (d.waiting) getString(R.string.done_waiting) else "").filter { it.isNotEmpty() }.joinToString(" · "),
                icon = if (d.waiting) Icon.Reply else Icon.Check, key = "done.${d.id}") { startActivity(Finished.page(this, d.id)) }
        }
        label("")
        row(group(), getString(R.string.advanced), getString(R.string.advanced_sub), icon = Icon.Sliders, key = "advanced") {
            startActivity(Intent(this, Advanced::class.java))
        }
    }

    // HyperOS/MIUI and friends kill background apps unless autostart is on: one hint, once
    private fun autostartHint() {
        if (!Oem.hasAutostart || prefs.bool(AUTOSTART_SEEN, false)) return
        val g = group()
        row(g, getString(R.string.autostart, Oem.name), getString(R.string.autostart_why), icon = Icon.Power, key = "autostart")
        val acts = LinearLayout(this).apply { gravity = Gravity.CENTER_VERTICAL; setPadding(dpi(16f), 0, dpi(16f), dpi(14f)) }
        acts.addView(button(getString(R.string.open)) { prefs.set(AUTOSTART_SEEN, true); Oem.openAutostart(this) })
        acts.addView(button(getString(R.string.later), false) { prefs.set(AUTOSTART_SEEN, true); rebuild() },
            LinearLayout.LayoutParams(LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply { marginStart = dpi(8f) })
        g.addView(acts)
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
