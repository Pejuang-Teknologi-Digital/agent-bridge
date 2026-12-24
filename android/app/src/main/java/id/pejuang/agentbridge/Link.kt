package id.pejuang.agentbridge

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.IBinder
import android.provider.Settings

// Keeps the long poll to the laptop alive while paired; hosts the island card.
// Type specialUse: dataSync may not start from BOOT_COMPLETED on Android 15 and is capped at 6 h a day,
// connectedDevice needs Bluetooth/USB/NFC-style permissions; specialUse has neither limit (sideloaded app).
class Link : Service() {
    private lateinit var pc: Pc
    private lateinit var prefs: Prefs
    private var island: Island? = null
    private val watcher: () -> Unit = { update() }
    private var shown = ""

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        instance = this
        prefs = Prefs(this)
        pc = Hub.pc(this)
        front()
        Power.start(this) { power() }
        pc.onDone = { list -> finished(list) }
        Hub.watch(watcher)
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        // Must be in front within seconds of startForegroundService, even when leaving at once
        front()
        if (!pc.paired || !prefs.enabled) { stopSelf(); return START_NOT_STICKY }
        pc.start()
        pc.wake()
        ensureIsland()
        update()
        return START_STICKY
    }

    override fun onDestroy() {
        Hub.unwatch(watcher)
        pc.onDone = null
        pc.stop()
        island?.detach()
        island = null
        Power.stop(this)
        Alerts.clearAsks(this)
        if (instance === this) instance = null
        super.onDestroy()
    }

    private fun power() {
        if (Power.screenOn) pc.wake()
        island?.refresh()
    }

    // Overlay access may come or go while running
    fun ensureIsland() {
        val want = prefs.island && Settings.canDrawOverlays(this)
        if (!want) { island?.detach(); island = null; return }
        if (island == null) island = try { Island(this, pc) } catch (_: Exception) { null }
        island?.refresh()
    }

    private fun update() {
        island?.refresh()
        Alerts.asks(this, pc.asks, island?.visible == true)
        val text = status()
        if (text != shown) { shown = text; front() }
    }

    private fun status(): String {
        val name = pc.name.ifEmpty { pc.where }
        return when {
            !pc.online -> getString(R.string.link_waiting, name)
            pc.asks.isNotEmpty() -> resources.getQuantityString(R.plurals.link_asks, pc.asks.size, pc.asks.size)
            pc.relayed -> getString(R.string.link_on_relay, name)
            else -> getString(R.string.link_on, name)
        }
    }

    private fun finished(list: List<AgentDone>) {
        if (!prefs.doneNotify) return
        for (d in list.take(3)) {
            island?.done(d)
            Finished.post(this, d, island?.visible != true || !Power.screenOn)
        }
    }

    private fun front() {
        val nm = getSystemService(NotificationManager::class.java)
        nm?.createNotificationChannel(NotificationChannel(CHANNEL, getString(R.string.link_channel), NotificationManager.IMPORTANCE_MIN).apply { setShowBadge(false) })
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK), PendingIntent.FLAG_IMMUTABLE)
        val n = Notification.Builder(this, CHANNEL).setSmallIcon(R.drawable.ic_stat).setContentTitle(getString(R.string.app_name))
            .setContentText(shown.ifEmpty { getString(R.string.link_starting) }).setContentIntent(open).setOngoing(true).setShowWhen(false).build()
        try {
            if (Build.VERSION.SDK_INT >= 34) startForeground(ID, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE)
            else startForeground(ID, n)
        } catch (_: Exception) { }
    }

    companion object {
        var instance: Link? = null
            private set
        private const val ID = 1
        private const val CHANNEL = "link"

        fun start(c: Context) {
            val p = Prefs(c)
            if (!p.enabled || !Hub.pc(c).paired) return
            try { c.startForegroundService(Intent(c, Link::class.java)) } catch (_: Exception) { }
        }

        fun stop(c: Context) {
            try { c.stopService(Intent(c, Link::class.java)) } catch (_: Exception) { }
        }

        // Settings or overlay access changed
        fun refresh() { instance?.ensureIsland() }

        // A full page opened or closed: the island steps aside
        fun poke() { instance?.island?.refresh() }

        // Eyes, position or hiding changed in the settings
        fun look() { instance?.island?.lookChanged() }
    }
}
