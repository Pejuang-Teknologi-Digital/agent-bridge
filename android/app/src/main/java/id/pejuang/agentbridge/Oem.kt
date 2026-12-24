package id.pejuang.agentbridge

import android.annotation.SuppressLint
import android.app.Activity
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.PowerManager
import android.provider.Settings

// Brand-specific background limits: autostart pages and the battery exemption
object Oem {
    private val brand = (Build.MANUFACTURER + " " + Build.BRAND).lowercase()

    // Autostart pages are tried in order; a page that is not there throws and the next one is tried
    // (no <queries> needed, so no package-visibility permission)
    private val pages: List<ComponentName> = when {
        listOf("xiaomi", "redmi", "poco").any { it in brand } -> listOf(
            ComponentName("com.miui.securitycenter", "com.miui.permcenter.autostart.AutoStartManagementActivity"),
        )
        listOf("oppo", "realme", "oneplus").any { it in brand } -> listOf(
            ComponentName("com.coloros.safecenter", "com.coloros.safecenter.permission.startup.StartupAppListActivity"),
            ComponentName("com.coloros.safecenter", "com.coloros.safecenter.startupapp.StartupAppListActivity"),
            ComponentName("com.oplus.safecenter", "com.oplus.safecenter.permission.startup.StartupAppListActivity"),
        )
        listOf("vivo", "iqoo").any { it in brand } -> listOf(
            ComponentName("com.vivo.permissionmanager", "com.vivo.permissionmanager.activity.BgStartUpManagerActivity"),
            ComponentName("com.iqoo.secure", "com.iqoo.secure.ui.phoneoptimize.AddWhiteListActivity"),
        )
        listOf("huawei", "honor").any { it in brand } -> listOf(
            ComponentName("com.huawei.systemmanager", "com.huawei.systemmanager.startupmgr.ui.StartupNormalAppListActivity"),
            ComponentName("com.hihonor.systemmanager", "com.hihonor.systemmanager.startupmgr.ui.StartupNormalAppListActivity"),
        )
        else -> emptyList()
    }

    // This brand has its own autostart switch
    val hasAutostart get() = pages.isNotEmpty()

    val name: String get() = Build.MANUFACTURER.replaceFirstChar { it.uppercase() }

    // false when no page opened (then App info opens)
    fun openAutostart(a: Activity): Boolean {
        for (c in pages) {
            try { a.startActivity(Intent().setComponent(c)); return true } catch (_: Exception) { }
        }
        appInfo(a)
        return false
    }

    fun appInfo(a: Activity) {
        try { a.startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:${a.packageName}"))) } catch (_: Exception) { }
    }

    fun batteryFree(c: Context) = try {
        c.getSystemService(PowerManager::class.java).isIgnoringBatteryOptimizations(c.packageName)
    } catch (_: Exception) { true }

    // One system dialog (REQUEST_IGNORE_BATTERY_OPTIMIZATIONS); the list page when the dialog is missing
    @SuppressLint("BatteryLife")
    fun askBattery(a: Activity) {
        try {
            a.startActivity(Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS, Uri.parse("package:${a.packageName}")))
        } catch (_: Exception) {
            try { a.startActivity(Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS)) } catch (_: Exception) { }
        }
    }
}
