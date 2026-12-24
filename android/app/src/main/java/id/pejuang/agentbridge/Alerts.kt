package id.pejuang.agentbridge

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent

// A notification per waiting prompt: heads-up when the island is not on screen (locked, no overlay)
object Alerts {
    private const val TAG = "ask"
    private const val LOUD = "agent_ask"
    private const val QUIET = "agent_ask_quiet"
    private val posted = HashSet<Int>()

    fun canNotify(c: Context) = c.getSystemService(NotificationManager::class.java)?.areNotificationsEnabled() == true

    fun title(c: Context, a: AgentAsk) = when {
        a.question -> c.getString(R.string.agent_question, a.agent)
        a.isPlan -> c.getString(R.string.agent_plan, a.agent)
        else -> c.getString(R.string.agent_asks, a.agent, a.tool)
    }

    fun asks(c: Context, list: List<AgentAsk>, islandUp: Boolean) {
        val nm = c.getSystemService(NotificationManager::class.java) ?: return
        val live = list.map { it.id }.toSet()
        for (id in posted.filter { it !in live }) { try { nm.cancel(TAG, id) } catch (_: Exception) { }; posted.remove(id) }
        if (!canNotify(c)) return
        nm.createNotificationChannel(NotificationChannel(LOUD, c.getString(R.string.ask_channel), NotificationManager.IMPORTANCE_HIGH))
        nm.createNotificationChannel(NotificationChannel(QUIET, c.getString(R.string.ask_channel_quiet), NotificationManager.IMPORTANCE_LOW))
        for (a in list) {
            if (a.id in posted) continue
            posted.add(a.id)
            val ch = if (islandUp) QUIET else LOUD
            val page = PendingIntent.getActivity(c, a.id, Intent(c, Request::class.java).putExtra(Confirm.ID, a.id).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK),
                PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
            val deny = PendingIntent.getBroadcast(c, a.id, Intent(c, Act::class.java).setAction(Act.DENY).putExtra(Act.ID, a.id),
                PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
            val body = when {
                a.question -> a.questions.first().question
                a.isPlan -> a.plan.ifEmpty { a.detail }.lineSequence().firstOrNull().orEmpty()
                else -> a.key.ifEmpty { a.detail }
            }
            val meta = listOf(a.project, a.note).filter { it.isNotEmpty() }.joinToString(" · ")
            val b = Notification.Builder(c, ch).setSmallIcon(R.drawable.ic_stat).setContentTitle(title(c, a))
                .setContentText(body).setStyle(Notification.BigTextStyle().bigText(if (meta.isEmpty()) body else "$meta\n$body"))
                .setContentIntent(page).setAutoCancel(true).setOnlyAlertOnce(true).setCategory(Notification.CATEGORY_REMINDER)
                .setVisibility(Notification.VISIBILITY_PRIVATE)
                .setPublicVersion(Notification.Builder(c, ch).setSmallIcon(R.drawable.ic_stat).setContentTitle(c.getString(R.string.agent_locked)).build())
                .addAction(Notification.Action.Builder(null, c.getString(R.string.deny), deny).build())
                .addAction(Notification.Action.Builder(null, c.getString(if (a.question) R.string.ask_answer else R.string.request_read), page).build())
            try { nm.notify(TAG, a.id, b.build()) } catch (_: Exception) { }
        }
    }

    fun cancel(c: Context, id: Int) {
        posted.remove(id)
        try { c.getSystemService(NotificationManager::class.java)?.cancel(TAG, id) } catch (_: Exception) { }
    }

    fun clearAsks(c: Context) {
        val nm = c.getSystemService(NotificationManager::class.java) ?: return
        for (id in posted) try { nm.cancel(TAG, id) } catch (_: Exception) { }
        posted.clear()
    }
}
