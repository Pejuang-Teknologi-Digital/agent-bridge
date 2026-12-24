package id.pejuang.agentbridge

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

// Back after a reboot or an app update. LOCKED_BOOT_COMPLETED is not used: the pairing key lives in
// credential-protected storage (Keystore + app prefs) that only opens after the first unlock.
class Boot : BroadcastReceiver() {
    override fun onReceive(c: Context, i: Intent) {
        if (i.action != Intent.ACTION_BOOT_COMPLETED && i.action != Intent.ACTION_MY_PACKAGE_REPLACED) return
        if (!Prefs(c).boot) return
        Link.start(c)
    }
}

// Notification buttons that need no device check
class Act : BroadcastReceiver() {
    override fun onReceive(c: Context, i: Intent) {
        val id = i.getIntExtra(ID, -1)
        if (id < 0) return
        val pc = Hub.pc(c)
        when (i.action) {
            DENY -> pc.decide(id, "deny")
            TERMINAL -> pc.terminal(id)
        }
        Alerts.cancel(c, id)
    }

    companion object {
        const val ID = "id"
        const val DENY = "id.pejuang.agentbridge.DENY"
        const val TERMINAL = "id.pejuang.agentbridge.TERMINAL"
    }
}
