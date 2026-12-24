package id.pejuang.agentbridge

import android.content.Context
import android.content.SharedPreferences

class Prefs(context: Context) {
    val sp: SharedPreferences = context.getSharedPreferences("agentbridge", Context.MODE_PRIVATE)

    // Hand-edited imports may hold other types
    private inline fun <T> read(def: T, get: () -> T): T = try { get() } catch (_: ClassCastException) { def }

    fun bool(key: String, def: Boolean) = read(def) { sp.getBoolean(key, def) }
    fun set(key: String, v: Boolean) = sp.edit().putBoolean(key, v).apply()
    fun str(key: String, def: String) = read(def) { sp.getString(key, def) ?: def }
    fun set(key: String, v: String) = sp.edit().putString(key, v).apply()

    // Connection on: the foreground service runs while paired
    var enabled: Boolean
        get() = bool("enabled", true)
        set(v) = set("enabled", v)

    // Floating island card for prompts (needs "display over other apps")
    var island: Boolean
        get() = bool("island", true)
        set(v) = set("island", v)

    // Notification when an agent finishes
    var doneNotify: Boolean
        get() = bool("done.notify", true)
        set(v) = set("done.notify", v)

    // Back after a reboot or an update
    var boot: Boolean
        get() = bool("boot", true)
        set(v) = set("boot", v)

    // First-run steps already walked through
    var setupDone: Boolean
        get() = bool("setup.done", false)
        set(v) = set("setup.done", v)

    fun float(key: String, def: Float) = read(def) { sp.getFloat(key, def) }
    fun set(key: String, v: Float) = sp.edit().putFloat(key, v).apply()
    fun long(key: String, def: Long) = read(def) { sp.getLong(key, def) }
    fun set(key: String, v: Long) = sp.edit().putLong(key, v).apply()

    // Eyes beside the camera while the notch is idle
    var eyes: Boolean
        get() = bool("notch.eyes", true)
        set(v) = set("notch.eyes", v)

    // Notch hidden until this time (ms); prompts still show
    var hideUntil: Long
        get() = long("notch.hide", 0L)
        set(v) = set("notch.hide", v)

    val hidden get() = hideUntil > System.currentTimeMillis()

    // Notch moved off the camera, dp; portrait and landscape apart
    fun notchAt(landscape: Boolean): Pair<Float, Float> {
        val s = if (landscape) ".l" else ""
        return float("notch.x$s", 0f) to float("notch.y$s", 0f)
    }

    fun notchAt(landscape: Boolean, x: Float, y: Float) {
        val s = if (landscape) ".l" else ""
        sp.edit().putFloat("notch.x$s", x).putFloat("notch.y$s", y).apply()
    }

    val notchMoved get() = listOf("notch.x", "notch.y", "notch.x.l", "notch.y.l").any { float(it, 0f) != 0f }

    // Back onto the camera
    fun notchHome() = sp.edit().remove("notch.x").remove("notch.y").remove("notch.x.l").remove("notch.y.l").apply()

    // No flourishes when the system turned animations off
    val calm get() = !android.animation.ValueAnimator.areAnimatorsEnabled()
}
