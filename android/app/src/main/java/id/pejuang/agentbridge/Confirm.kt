package id.pejuang.agentbridge

import android.app.Activity
import android.hardware.biometrics.BiometricManager
import android.hardware.biometrics.BiometricPrompt
import android.os.Build
import android.os.Bundle
import android.os.CancellationSignal
import android.widget.Toast

// Fingerprint or screen lock before anything that makes an agent act:
// Allow (once, similar, always), a plan approval, a reply to a finished agent, a queued command
class Confirm : Activity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val id = intent.getIntExtra(ID, -1)
        val what = intent.getStringExtra(WHAT).orEmpty()
        if (id < 0) { finish(); return }
        if (savedInstanceState != null) return
        // Messages (queued command, reply) within a few minutes of a check, phone still unlocked: no new prompt
        if (message() && recent()) { go(id); finish(); return }
        if (Build.VERSION.SDK_INT < 29) { lockScreen(what); return }
        val b = BiometricPrompt.Builder(this)
            .setTitle(getString(title()))
            .setSubtitle(brief(what))
        if (Build.VERSION.SDK_INT >= 30) b.setAllowedAuthenticators(BiometricManager.Authenticators.BIOMETRIC_STRONG or BiometricManager.Authenticators.DEVICE_CREDENTIAL)
        else @Suppress("DEPRECATION") b.setDeviceCredentialAllowed(true)
        try {
            b.build().authenticate(CancellationSignal(), mainExecutor, object : BiometricPrompt.AuthenticationCallback() {
                override fun onAuthenticationSucceeded(result: BiometricPrompt.AuthenticationResult?) {
                    passed()
                    go(id)
                    finish()
                }
                override fun onAuthenticationError(code: Int, msg: CharSequence?) = finish()
            })
        } catch (_: Exception) {
            // No screen lock set: the system refuses; ask for one
            Toast.makeText(this, getString(R.string.confirm_no_lock), Toast.LENGTH_LONG).show()
            finish()
        }
    }

    private fun title() = when {
        intent.hasExtra(REPLY) -> R.string.done_reply_confirm
        intent.hasExtra(QUEUE) -> R.string.queue_confirm
        intent.getBooleanExtra(PLAN, false) -> R.string.plan_approve
        else -> R.string.allow_title
    }

    // What the check unlocks
    private fun go(id: Int) {
        val pc = Hub.pc(this)
        val app = applicationContext
        val reply = intent.getStringExtra(REPLY)
        val queued = intent.getStringExtra(QUEUE)
        when {
            reply != null -> pc.replyDone(id, reply) { ok -> if (!ok) Toast.makeText(app, app.getString(R.string.done_reply_failed), Toast.LENGTH_SHORT).show() }
            queued != null -> pc.queue(id, queued) { ok ->
                Toast.makeText(app, app.getString(if (ok) R.string.queue_sent else R.string.queue_failed), Toast.LENGTH_SHORT).show()
            }
            intent.getBooleanExtra(PLAN, false) -> pc.plan(id, true)
            intent.getBooleanExtra(ALWAYS, false) -> pc.decide(id, "always", intent.getBooleanExtra(SEEN, false))
            else -> pc.decide(id, "allow", intent.getBooleanExtra(SEEN, false), intent.getBooleanExtra(SIMILAR, false))
        }
        Alerts.cancel(this, id)
    }

    // Android 8 and 9: system lock screen
    @Suppress("DEPRECATION")
    private fun lockScreen(what: String) {
        val km = getSystemService(android.app.KeyguardManager::class.java)
        val i = km.createConfirmDeviceCredentialIntent(getString(title()), brief(what))
        if (i == null) {
            Toast.makeText(this, getString(R.string.confirm_no_lock), Toast.LENGTH_LONG).show()
            finish()
            return
        }
        startActivityForResult(i, 1)
    }

    @Deprecated("Activity result")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: android.content.Intent?) {
        @Suppress("DEPRECATION")
        super.onActivityResult(requestCode, resultCode, data)
        val id = intent.getIntExtra(ID, -1)
        if (requestCode == 1 && resultCode == RESULT_OK && id >= 0) { passed(); go(id) }
        finish()
    }

    private fun message() = intent.hasExtra(REPLY) || intent.hasExtra(QUEUE)

    private fun recent(): Boolean {
        val km = getSystemService(android.app.KeyguardManager::class.java)
        return lastOk > 0 && android.os.SystemClock.elapsedRealtime() - lastOk < GRACE_MS && km?.isKeyguardLocked == false
    }

    private fun passed() { lastOk = android.os.SystemClock.elapsedRealtime() }

    // System dialog fits two lines
    private fun brief(s: String) = if (s.length > 120) s.take(119) + "…" else s

    companion object {
        // Last successful check (process memory only; a locked screen or app restart asks again)
        @Volatile private var lastOk = 0L
        // Messages only; approvals always ask
        private const val GRACE_MS = 5 * 60 * 1000L
        // Screen locked since the last check: ask again
        fun locked() { lastOk = 0L }
        // Request id; finished turn id with REPLY; session handle with QUEUE
        const val ID = "id"
        const val WHAT = "what"
        const val SEEN = "seen"
        // Approve a plan instead of allowing a request
        const val PLAN = "plan"
        // Allow the same tool and pattern for 10 minutes too
        const val SIMILAR = "similar"
        // Allow the exact same request for the rest of the session
        const val ALWAYS = "always"
        // Reply to a finished agent
        const val REPLY = "reply"
        // Queue a command for a session
        const val QUEUE = "queue"
    }
}
