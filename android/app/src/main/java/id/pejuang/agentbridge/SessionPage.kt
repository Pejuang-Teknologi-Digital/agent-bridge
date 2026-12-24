package id.pejuang.agentbridge

import android.content.Context
import android.content.Intent
import android.text.Editable
import android.text.InputType
import android.text.TextWatcher

// One agent session: what it does, and "Kirim perintah": commands queued for its next Stop (protocol 4)
class SessionPage : Page() {
    private val pc get() = Hub.pc(this)
    private val handle get() = intent.getIntExtra(HANDLE, 0)
    private val project get() = intent.getStringExtra(PROJECT).orEmpty()
    private val watcher: () -> Unit = { if (stamp() != seen) rebuild() }
    private var seen = ""
    // Survives rebuilds
    private var typed = ""
    private var sent = false

    private fun run(): AgentRun? = pc.runs.firstOrNull { if (handle > 0) it.handle == handle else it.project == project }

    private fun stamp() = run()?.let { r -> "${r.state}${r.activity}${pc.queueOn}${pc.online}" + r.queue.joinToString { "${it.id}" } }.orEmpty()

    override fun onResume() {
        super.onResume()
        // Back from the device check: the command went out
        if (sent) { sent = false; typed = "" }
        Hub.watch(watcher)
        rebuild()
    }

    override fun onPause() {
        Hub.unwatch(watcher)
        super.onPause()
    }

    override fun build() {
        seen = stamp()
        val r = run()
        if (r == null) {
            header(project.ifEmpty { getString(R.string.laptop) })
            note(getString(R.string.session_gone))
            return
        }
        header(r.project.ifEmpty { r.agent })
        note(listOf(r.agent, state(this, r.state), r.activity).filter { it.isNotEmpty() }.joinToString(" · "))
        val now = System.currentTimeMillis()
        val rules = r.similar.filter { it.second > now }
        if (rules.isNotEmpty()) {
            label(getString(R.string.session_similar))
            val g = group()
            for ((what, until) in rules) row(g, what, getString(R.string.similar_left, ((until - now + 59_999) / 60_000).toInt()), key = "sim.$what")
        }
        label(getString(R.string.queue_title))
        when {
            handle <= 0 -> { note(getString(R.string.queue_old)); return }
            !r.commands -> { note(getString(R.string.queue_claude_only)); return }
            !pc.queueOn -> { note(getString(R.string.queue_off)); return }
        }
        val g = group()
        val box = field(getString(R.string.queue_hint), value = typed).apply {
            tag = "queue.text"
            setSingleLine(false)
            ellipsize = null
            maxLines = 6
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_MULTI_LINE or InputType.TYPE_TEXT_FLAG_CAP_SENTENCES
        }
        box.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) {}
            override fun onTextChanged(s: CharSequence?, a: Int, b: Int, c: Int) {}
            override fun afterTextChanged(s: Editable?) { typed = s?.toString().orEmpty() }
        })
        val full = r.queue.size >= QUEUE_MAX
        val send = button(getString(R.string.queue_send), icon = Icon.Send) {
            val text = typed.trim()
            if (text.isEmpty()) { toast(getString(R.string.done_reply_empty)); return@button }
            if (full) { toast(getString(R.string.queue_full)); return@button }
            // Makes the agent act: fingerprint or screen lock first
            sent = true
            startActivity(Intent(this, Confirm::class.java).putExtra(Confirm.ID, r.handle).putExtra(Confirm.QUEUE, text).putExtra(Confirm.WHAT, text))
        }
        form(g, box, send)
        note(getString(R.string.queue_note))
        if (r.queue.isNotEmpty()) {
            label(getString(R.string.queue_waiting))
            val q = group()
            for (item in r.queue) row(q, item.text, Words.time(item.at, this), button(getString(R.string.cancel), false) { pc.cancelQueued(item.id) }, key = "q.${item.id}", drop = true)
        }
    }

    companion object {
        const val HANDLE = "handle"
        const val PROJECT = "project"
        // Same cap as the desktop
        private const val QUEUE_MAX = 5

        fun state(c: Context, s: String) = when (s) {
            "working" -> c.getString(R.string.state_working)
            "waiting" -> c.getString(R.string.state_waiting)
            "done" -> c.getString(R.string.state_done)
            "ready" -> c.getString(R.string.state_ready)
            else -> s
        }
    }
}
