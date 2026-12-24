package id.pejuang.agentbridge

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.os.Build
import android.os.PowerManager

// Screen and battery saver, for poll pacing and the island
object Power {
    @Volatile private var saver = false
    @Volatile var screenOn = true
        private set

    fun low() = saver

    private var listening = false
    private var changed: (() -> Unit)? = null

    private val watch = object : BroadcastReceiver() {
        override fun onReceive(c: Context, i: Intent) {
            when (i.action) {
                Intent.ACTION_SCREEN_ON -> screenOn = true
                Intent.ACTION_SCREEN_OFF -> { screenOn = false; Confirm.locked() }
                PowerManager.ACTION_POWER_SAVE_MODE_CHANGED -> saver = c.getSystemService(PowerManager::class.java).isPowerSaveMode
            }
            changed?.invoke()
        }
    }

    fun start(c: Context, onChange: () -> Unit) {
        val app = c.applicationContext
        val pm = app.getSystemService(PowerManager::class.java)
        saver = pm.isPowerSaveMode
        screenOn = pm.isInteractive
        changed = onChange
        if (listening) return
        val f = IntentFilter().apply {
            addAction(Intent.ACTION_SCREEN_ON)
            addAction(Intent.ACTION_SCREEN_OFF)
            addAction(Intent.ACTION_USER_PRESENT)
            addAction(PowerManager.ACTION_POWER_SAVE_MODE_CHANGED)
        }
        try {
            if (Build.VERSION.SDK_INT >= 33) app.registerReceiver(watch, f, Context.RECEIVER_NOT_EXPORTED) else app.registerReceiver(watch, f)
            listening = true
        } catch (_: Exception) { }
    }

    fun stop(c: Context) {
        changed = null
        if (!listening) return
        try { c.applicationContext.unregisterReceiver(watch) } catch (_: Exception) { }
        listening = false
    }
}
