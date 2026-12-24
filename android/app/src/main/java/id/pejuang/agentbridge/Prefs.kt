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

    // No flourishes when the system turned animations off
    val calm get() = !android.animation.ValueAnimator.areAnimatorsEnabled()
}
