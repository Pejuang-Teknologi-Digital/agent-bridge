package id.pejuang.agentbridge

import android.content.Intent
import android.net.Uri
import android.os.Build
import android.provider.Settings

// Everything nobody needs to touch: behind "Lanjutan"
class Advanced : Page() {
    private val pc get() = Hub.pc(this)

    override fun onResume() {
        super.onResume()
        Link.refresh()
        rebuild()
    }

    override fun build() {
        header(getString(R.string.advanced))
        label(getString(R.string.adv_behaviour))
        val g = group()
        toggle(g, getString(R.string.adv_enabled), getString(R.string.adv_enabled_sub), prefs.enabled, key = "enabled") {
            prefs.enabled = it
            if (it) Link.start(this) else Link.stop(this)
        }
        toggle(g, getString(R.string.adv_island), getString(R.string.adv_island_sub), prefs.island, key = "island") {
            prefs.island = it
            if (it && !Settings.canDrawOverlays(this)) overlay() else Link.refresh()
        }
        toggle(g, getString(R.string.adv_eyes), getString(R.string.adv_eyes_sub), prefs.eyes, key = "eyes") {
            prefs.eyes = it
            Link.look()
        }
        if (prefs.notchMoved) row(g, getString(R.string.adv_notch_home), getString(R.string.adv_notch_home_sub),
            button(getString(R.string.adv_notch_home_go), false) { prefs.notchHome(); Link.look(); rebuild() }, key = "notch.home")
        if (prefs.hidden) row(g, getString(R.string.adv_notch_hidden, Words.time(prefs.hideUntil, this)), null,
            button(getString(R.string.adv_notch_show), false) { prefs.hideUntil = 0L; Link.look(); rebuild() }, key = "notch.hidden")
        toggle(g, getString(R.string.adv_done),getString(R.string.adv_done_sub), prefs.doneNotify, key = "done") { prefs.doneNotify = it }
        toggle(g, getString(R.string.adv_boot), getString(R.string.adv_boot_sub), prefs.boot, key = "boot") { prefs.boot = it }

        label(getString(R.string.adv_permissions))
        val p = group()
        val notes = Alerts.canNotify(this)
        row(p, getString(R.string.setup_notify), getString(if (notes) R.string.adv_granted else R.string.setup_notify_why),
            if (notes) null else button(getString(R.string.grant), false) { notifications() }, Icon.Bell, key = "perm.notify")
        val over = Settings.canDrawOverlays(this)
        row(p, getString(R.string.setup_overlay), getString(if (over) R.string.adv_granted else R.string.setup_overlay_why),
            if (over) null else button(getString(R.string.grant), false) { overlay() }, Icon.Layers, key = "perm.overlay")
        val free = Oem.batteryFree(this)
        row(p, getString(R.string.setup_battery), getString(if (free) R.string.adv_granted else R.string.setup_battery_why),
            if (free) null else button(getString(R.string.grant), false) { Oem.askBattery(this) }, Icon.Battery, key = "perm.battery")
        if (Oem.hasAutostart) row(p, getString(R.string.autostart, Oem.name), getString(R.string.autostart_why),
            button(getString(R.string.open), false) { prefs.set(MainActivity.AUTOSTART_SEEN, true); Oem.openAutostart(this) }, Icon.Power, key = "perm.autostart")
        note(getString(R.string.restricted))

        if (pc.paired) {
            label(getString(R.string.laptop))
            val l = group()
            row(l, pc.name.ifEmpty { pc.where }, listOf(pc.host, pc.relayHost).filter { it.isNotEmpty() }.joinToString(" · "), lamp(pc.online), Icon.Laptop, key = "pc")
            addButton(button(getString(R.string.disconnect), false) {
                confirm(getString(R.string.pc_forget, pc.name.ifEmpty { pc.where }), getString(R.string.pc_forget_sub), getString(R.string.disconnect)) {
                    Link.stop(this)
                    pc.forget()
                    finish()
                }
            }, 20f)
        }
        note(getString(R.string.about, BuildConfig.VERSION_NAME))
        // Maker's site, under the version line
        note("pejuangteknologi.id")
        (col.getChildAt(col.childCount - 1) as? android.widget.TextView)?.apply {
            setPadding(paddingLeft, dpi(2f), paddingRight, paddingBottom)
            paintFlags = paintFlags or android.graphics.Paint.UNDERLINE_TEXT_FLAG
            setOnClickListener {
                try { startActivity(Intent(Intent.ACTION_VIEW, Uri.parse("https://pejuangteknologi.id/"))) } catch (_: Exception) { }
            }
        }
    }

    private fun overlay() {
        try { startActivity(Intent(Settings.ACTION_MANAGE_OVERLAY_PERMISSION, Uri.parse("package:$packageName"))) } catch (_: Exception) { Oem.appInfo(this) }
    }

    private fun notifications() {
        if (Build.VERSION.SDK_INT >= 33 && !prefs.bool("ask.notify.again", false)) {
            prefs.set("ask.notify.again", true)
            requestPermissions(arrayOf(android.Manifest.permission.POST_NOTIFICATIONS), 1)
        } else try {
            startActivity(Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS).putExtra(Settings.EXTRA_APP_PACKAGE, packageName))
        } catch (_: Exception) { Oem.appInfo(this) }
    }

    override fun onRequestPermissionsResult(code: Int, names: Array<out String>, got: IntArray) {
        super.onRequestPermissionsResult(code, names, got)
        rebuild()
    }
}
