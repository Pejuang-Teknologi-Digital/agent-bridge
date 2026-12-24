package id.pejuang.agentbridge

import android.content.Context

// One link to the laptop per process, shared by the service, the island and every page
object Hub {
    private var made: Pc? = null
    private val watchers = LinkedHashSet<() -> Unit>()

    fun pc(c: Context): Pc {
        made?.let { return it }
        val app = c.applicationContext
        return Pc(app, Vault(app), Prefs(app)) { fire() }.also { made = it }
    }

    // On the main thread
    fun watch(w: () -> Unit) { watchers.add(w) }
    fun unwatch(w: () -> Unit) { watchers.remove(w) }

    private fun fire() { for (w in watchers.toList()) w() }
}
