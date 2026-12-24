package id.pejuang.agentbridge

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.text.Editable
import android.text.InputType
import android.text.TextWatcher
import android.view.Gravity
import android.widget.LinearLayout

// Finished agent turns: system notifications
object Finished {
    private const val TAG_DONE = "agent.done"

    fun title(c: Context, d: AgentDone) = c.getString(if (d.failed) R.string.done_failed_title else R.string.done_title, d.agent)

    // loud: the island card did not show it
    fun post(c: Context, d: AgentDone, loud: Boolean) {
        if (!Alerts.canNotify(c)) return
        val nm = c.getSystemService(NotificationManager::class.java) ?: return
        val ch = channel(nm, c, loud)
        val open = PendingIntent.getActivity(c, d.id, page(c, d.id), PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
        val body = listOf(d.project, Words.duration(c, d.secs)).filter { it.isNotEmpty() }.joinToString(" · ") + if (d.summary.isEmpty()) "" else "\n" + d.summary
        val b = Notification.Builder(c, ch).setSmallIcon(R.drawable.ic_stat).setContentTitle(title(c, d))
            .setContentText(body.lineSequence().first()).setStyle(Notification.BigTextStyle().bigText(body))
            .setContentIntent(open).setAutoCancel(true).setTimeoutAfter(if (d.waiting) d.until - System.currentTimeMillis() else 30 * 60_000L)
            .setVisibility(Notification.VISIBILITY_PRIVATE)
            .setPublicVersion(Notification.Builder(c, ch).setSmallIcon(R.drawable.ic_stat).setContentTitle(c.getString(R.string.done_public)).build())
        if (d.waiting) b.addAction(Notification.Action.Builder(null, c.getString(R.string.done_reply), open).build())
        try { nm.notify(TAG_DONE, d.id, b.build()) } catch (_: Exception) { }
    }

    fun cancel(c: Context, id: Int) {
        try { c.getSystemService(NotificationManager::class.java)?.cancel(TAG_DONE, id) } catch (_: Exception) { }
    }

    fun page(c: Context, id: Int): Intent = Intent(c, DonePage::class.java).putExtra(DonePage.ID, id).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)

    private fun channel(nm: NotificationManager, c: Context, loud: Boolean): String {
        val ch = if (loud) NotificationChannel("agent_done", c.getString(R.string.done_channel), NotificationManager.IMPORTANCE_DEFAULT)
        else NotificationChannel("agent_done_quiet", c.getString(R.string.done_channel_quiet), NotificationManager.IMPORTANCE_LOW)
        nm.createNotificationChannel(ch)
        return ch.id
    }
}

// A finished agent turn; a reply box while the laptop holds its Stop hook
class DonePage : Page() {
    private val id get() = intent.getIntExtra(ID, -1)
    private val pc get() = Hub.pc(this)
    private var open = false
    private var waiting = false
    private var sent = false
    // Survives rebuilds
    private var typed = ""

    private fun item() = pc.done.firstOrNull { it.id == id }

    // The hold can end on the laptop: timeout, or someone at the terminal
    private val poll = object : Runnable {
        override fun run() {
            if (open && (item()?.waiting == true) != waiting) rebuild()
            if (open) col.postDelayed(this, 1000)
        }
    }

    override fun onResume() {
        super.onResume()
        if (sent && item() == null) { finish(); return }
        open = true
        col.removeCallbacks(poll)
        poll.run()
    }

    override fun onPause() {
        open = false
        col.removeCallbacks(poll)
        super.onPause()
    }

    override fun build() {
        val d = item()
        waiting = d?.waiting == true
        if (d == null) {
            header(getString(R.string.laptop))
            note(getString(R.string.done_gone))
            return
        }
        Finished.cancel(this, d.id)
        header(Finished.title(this, d))
        note(listOf(d.project, Words.duration(this, d.secs)).filter { it.isNotEmpty() }.joinToString(" · "))
        if (d.summary.isNotEmpty()) {
            val g = group()
            g.addView(text(d.summary, 15f, ink).apply {
                setTextIsSelectable(true)
                setPadding(dpi(16f), dpi(14f), dpi(16f), dpi(14f))
            })
        }
        if (!d.waiting) { note(getString(R.string.done_not_waiting)); return }
        label(getString(R.string.done_reply_label, d.agent))
        val g = group()
        val box = field(getString(R.string.done_reply_hint), value = typed).apply {
            tag = "done.reply"
            setSingleLine(false)
            ellipsize = null
            maxLines = 8
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_MULTI_LINE or InputType.TYPE_TEXT_FLAG_CAP_SENTENCES
        }
        box.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) {}
            override fun onTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) {}
            override fun afterTextChanged(s: Editable?) { typed = s?.toString().orEmpty() }
        })
        form(g, box)
        note(getString(R.string.done_reply_note, Words.time(d.until, this)))
        val acts = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL; gravity = Gravity.CENTER_VERTICAL }
        col.addView(acts, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply { topMargin = dpi(16f) })
        acts.addView(button(getString(R.string.done_stop), false, Icon.Close) {
            pc.dismissDone(id)
            finish()
        })
        acts.addView(button(getString(R.string.done_send), icon = Icon.Send) {
            val text = typed.trim()
            if (text.isEmpty()) { toast(getString(R.string.done_reply_empty)); return@button }
            // Makes the agent act: fingerprint or screen lock first
            sent = true
            startActivity(Intent(this, Confirm::class.java).putExtra(Confirm.ID, id).putExtra(Confirm.REPLY, text).putExtra(Confirm.WHAT, text))
        }, LinearLayout.LayoutParams(LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply { marginStart = dpi(8f) })
    }

    companion object {
        const val ID = "done"
    }
}
