package id.pejuang.agentbridge

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.Uri
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.util.Base64
import org.json.JSONArray
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.concurrent.Executors
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.SecretKeyFactory
import javax.crypto.spec.IvParameterSpec
import javax.crypto.spec.PBEKeySpec
import javax.crypto.spec.SecretKeySpec

// brief: key is whole; cut: detail isn't
// kind: permission, question (AskUserQuestion), plan (ExitPlanMode)
// similar: what "allow similar for 10 minutes" covers; empty when not offered
// risk: non-empty means never "always" or "similar"
class AgentAsk(val id: Int, val agent: String, val project: String, val tool: String, val key: String, val note: String, val detail: String, val flags: List<String>, val brief: Boolean, val cut: Boolean,
    val kind: String = "permission", val questions: List<AskQuestion> = emptyList(), val plan: String = "", val planCut: Boolean = false, val similar: String = "", val risk: String = "") {
    val question get() = kind == "question" && questions.isNotEmpty()
    val isPlan get() = kind == "plan"
    // "Always for this session" (agent-bridge extension): plain permissions without risk only
    val canAlways get() = !question && !isPlan && !cut && risk.isEmpty()
}
class AskOption(val label: String, val description: String)
class AskQuestion(val question: String, val header: String, val multi: Boolean, val options: List<AskOption>)
// Command for the session (protocol 4); sent: already handed to the agent at sentAt (protocol 5, kept a while)
class QueueItem(val id: Int, val text: String, val at: Long, val sent: Boolean = false, val sentAt: Long = 0L)
// handle: sessions[].id (protocol 4, 0 on older laptops); commands: the agent can take queued commands
// wait (protocol 5): "held" (Stop held for a phone reply until waitUntil ms), "idle" (nothing holds it), "" while it works
// model, ctx (protocol 6, optional): model id and context window use
class AgentRun(val handle: Int, val agent: String, val project: String, val state: String, val activity: String,
    val similar: List<Pair<String, Long>> = emptyList(), val commands: Boolean = false, val queue: List<QueueItem> = emptyList(),
    val wait: String = "", val waitUntil: Long = 0L, val model: String = "", val ctx: CtxUse? = null) {
    // Still waiting to go in (sent ones are listed too)
    val waiting get() = queue.filter { !it.sent }
}
// Context window of a session (protocol 6): tokens used of size, pct 0..100
class CtxUse(val used: Long, val size: Long, val pct: Int)
// Agent kind the laptop has hooks for (protocol 6): claude, codex, gemini, wsl:<distro>, ...
class AgentLink(val kind: String, val linked: Boolean) {
    // For display: "Claude", "Codex", "WSL Ubuntu"
    val name get() = when {
        kind.startsWith("wsl:") -> "WSL " + kind.substringAfter(':')
        kind.isEmpty() -> "?"
        else -> kind.replaceFirstChar { it.uppercase() }
    }
}
// Plan limit window (protocol 6): pct 0..100 used, resetsAt ms (0 unknown)
class Usage(val pct: Int, val resetsAt: Long)
class Quota(val fiveHour: Usage?, val sevenDay: Usage?)

private val MODEL_VER = Regex("^[-_ ]?(\\d+)(?:[-._](\\d{1,2}))?(?!\\d)")

// "claude-opus-4-5-20251101" -> "Opus 4.5"; other ids shortened
fun shortModel(raw: String): String {
    val m = raw.trim()
    if (m.isEmpty()) return ""
    val low = m.lowercase()
    for (fam in listOf("opus", "sonnet", "haiku", "fable")) {
        val at = low.indexOf(fam)
        if (at < 0) continue
        // Version digits after the family name: 4-5, 4.5, 4
        val ver = MODEL_VER.find(low.substring(at + fam.length))
        val v = ver?.let { r -> r.groupValues[1] + r.groupValues[2].let { d -> if (d.isEmpty()) "" else ".$d" } }
        return fam.replaceFirstChar { it.uppercase() } + if (v != null) " $v" else ""
    }
    val cut = m.removePrefix("claude-").removePrefix("models/")
    return if (cut.length > 14) cut.take(13) + "\u2026" else cut
}

// 84000 -> "84k", 1200000 -> "1.2M"
fun shortTokens(n: Long): String = when {
    n >= 10_000_000L -> "${n / 1_000_000L}M"
    n >= 1_000_000L -> String.format(java.util.Locale.ROOT, "%.1fM", n / 1_000_000.0)
    n >= 1000L -> "${(n + 500L) / 1000L}k"
    else -> n.toString()
}

// One line of a session's conversation (protocol 5); role: user, assistant, tool, phone
class ChatLine(val seq: Long, val role: String, val text: String, val at: Long)
// more: older lines exist on the laptop; off: the laptop does not show the conversation;
// reset: its transcript got shorter or was replaced (start over)
class ChatPage(val session: Int, val items: List<ChatLine>, val more: Boolean, val off: Boolean, val reset: Boolean)
// Finished turn; hold: the agent waits for a reply until `until` (ms)
class AgentDone(val id: Int, val agent: String, val project: String, val summary: String, val secs: Int, val failed: Boolean, val at: Long, val hold: Boolean, val until: Long) {
    val waiting get() = hold && until > System.currentTimeMillis()
}
// Pairing QR: LAN addresses, relay base, or both
class PairLink(val hosts: List<String>, val relay: String, val code: String)

// The agent-bridge desktop app, over Wi-Fi or through the team relay (Tepi's wire format)
class Pc(private val context: Context, private val vault: Vault, private val prefs: Prefs, private val changed: () -> Unit) {
    private val main = Handler(Looper.getMainLooper())
    private val rng = SecureRandom()
    // Guards the poll thread and its state
    @Suppress("PLATFORM_CLASS_MAPPED_TO_KOTLIN")
    private val gate = Object()
    @Volatile private var on = false
    @Volatile private var epoch = 0
    private var thread: Thread? = null
    private var poll: HttpURLConnection? = null
    private var lit = false
    // One sender: answers keep their order
    private val out = Executors.newSingleThreadExecutor()
    // Chat reads: apart, so a slow read never holds an answer back
    private val reads = Executors.newSingleThreadExecutor()

    @Volatile var asks: List<AgentAsk> = emptyList()
        private set
    @Volatile var runs: List<AgentRun> = emptyList()
        private set
    // Finished turns, newest first
    @Volatile var done: List<AgentDone> = emptyList()
        private set
    @Volatile var online = false
        private set
    // Agent kinds on the laptop and their hooks (protocol 6; empty on older laptops)
    @Volatile var agents: List<AgentLink> = emptyList()
        private set
    // Plan limits (protocol 6; null when the laptop does not know)
    @Volatile var quota: Quota? = null
        private set
    // Command queue switched on in the desktop settings (protocol 4)
    @Volatile var queueOn = false
        private set
    // Laptop's protocol version (pv); 5 brings the chat page
    @Volatile var pv = 0
        private set
    // Protocol 5 laptop settings: conversation on the phone (missing = on), Stop held for a reply (missing = off)
    @Volatile var chatOn = true
        private set
    @Volatile var replyOn = false
        private set

    // New finished turns, on main
    var onDone: ((List<AgentDone>) -> Unit)? = null

    // LAN ip:port, may be empty
    val host get() = prefs.str("pc.host", "")
    // https relay base, may be empty
    val relay get() = prefs.str("pc.relay", "")
    // For display: LAN address, else the relay's domain
    val where get() = host.ifEmpty { relayHost }
    val relayHost get() = relayName(relay)
    val name get() = prefs.str("pc.name", "")
    val paired get() = vault.has("pc.key") && (host.isNotEmpty() || relay.isNotEmpty())
    // Last answer came through the relay
    @Volatile var relayed = false
        private set
    // While on the relay: next time to try Wi-Fi again
    @Volatile private var lanAt = 0L
    private var watch: ConnectivityManager.NetworkCallback? = null
    val linked get() = on && paired

    private fun key() = vault.get("pc.key")?.let { Base64.decode(it, Base64.NO_WRAP) }

    // Same derivation as the laptop
    private fun derive(code: String): ByteArray {
        val spec = PBEKeySpec(code.replace("-", "").uppercase().toCharArray(), "tepi.phone.v1".toByteArray(), 60000, 256)
        return SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256").generateSecret(spec).encoded
    }

    private fun sub(k: ByteArray, label: String): ByteArray {
        val m = Mac.getInstance("HmacSHA256")
        m.init(SecretKeySpec(k, "HmacSHA256"))
        return m.doFinal(label.toByteArray())
    }

    private fun mac(k: ByteArray, text: String): String {
        val m = Mac.getInstance("HmacSHA256")
        m.init(SecretKeySpec(sub(k, "mac"), "HmacSHA256"))
        return m.doFinal(text.toByteArray()).joinToString("") { "%02x".format(it) }
    }

    private fun seal(k: ByteArray, plain: String): String {
        val iv = ByteArray(16).also { rng.nextBytes(it) }
        val c = Cipher.getInstance("AES/CBC/PKCS5Padding")
        c.init(Cipher.ENCRYPT_MODE, SecretKeySpec(sub(k, "enc"), "AES"), IvParameterSpec(iv))
        return Base64.encodeToString(iv + c.doFinal(plain.toByteArray()), Base64.NO_WRAP)
    }

    private fun open(k: ByteArray, text: String): String {
        val all = Base64.decode(text, Base64.NO_WRAP)
        val c = Cipher.getInstance("AES/CBC/PKCS5Padding")
        c.init(Cipher.DECRYPT_MODE, SecretKeySpec(sub(k, "enc"), "AES"), IvParameterSpec(all, 0, 16))
        return String(c.doFinal(all, 16, all.size - 16))
    }

    // Signed, sealed POST to base + path; null on any failure (relay 502/503 too).
    // The MAC covers the /phone/... path only, never the relay prefix.
    // quick: LAN try with a relay behind it, give up fast
    private fun call(k: ByteArray, base: String, path: String, body: JSONObject, timeout: Int = 8000, gen: Int = 0, quick: Boolean = false): JSONObject? {
        return try {
            val text = seal(k, body.toString())
            val time = System.currentTimeMillis().toString()
            val nonce = ByteArray(16).also { rng.nextBytes(it) }.joinToString("") { "%02x".format(it) }
            val far = base.startsWith("https://")
            val c = URL(base + path).openConnection() as HttpURLConnection
            c.requestMethod = "POST"
            c.connectTimeout = if (far) 10_000 else if (quick) 1500 else 5000
            // Relay adds a hop; still well under Cloudflare's 100 s
            c.readTimeout = if (far) timeout + 10_000 else timeout
            c.doOutput = true
            c.setRequestProperty("X-Tepi-Time", time)
            c.setRequestProperty("X-Tepi-Nonce", nonce)
            c.setRequestProperty("X-Tepi-Mac", mac(k, "POST\n$path\n$time\n$nonce\n$text"))
            // Long poll only: stop() cuts it
            if (gen > 0) synchronized(gate) { if (gen != epoch) return null; poll = c }
            c.outputStream.use { it.write(text.toByteArray()) }
            try {
                // Stopped while connecting: nothing was cut
                if (gen > 0 && gen != epoch) return null
                if (c.responseCode != 200) return null
                val reply = c.inputStream.use { it.readBytes().toString(Charsets.US_ASCII) }
                val got = c.getHeaderField("X-Tepi-Mac") ?: return null
                if (!MessageDigest.isEqual(got.toByteArray(), mac(k, "reply\n$nonce\n$reply").toByteArray())) return null
                JSONObject(open(k, reply))
            } finally {
                c.disconnect()
            }
        } catch (_: Exception) { null }
    }

    // Routes in order: LAN first when it may be near, then the relay
    private fun routes(): List<String> {
        val lan = host.takeIf { it.isNotEmpty() }?.let { "http://$it" }
        val rel = relay.takeIf { it.isNotEmpty() }
        if (lan == null || rel == null) return listOfNotNull(lan, rel)
        if (!nearby()) return listOf(rel)
        // On the relay: Wi-Fi again now and then
        return if (!relayed || System.currentTimeMillis() >= lanAt) listOf(lan, rel) else listOf(rel)
    }

    // Any route that answers; remembers which one did
    private fun reach(k: ByteArray, path: String, body: JSONObject, timeout: Int = 8000, gen: Int = 0): JSONObject? {
        val both = host.isNotEmpty() && relay.isNotEmpty()
        for (base in routes()) {
            if (gen > 0 && gen != epoch) return null
            val far = base.startsWith("https://")
            val r = call(k, base, path, body, timeout, gen, quick = both && !far)
            if (r != null) { took(far); return r }
            if (!far && both) lanAt = System.currentTimeMillis() + LAN_RETRY
        }
        return null
    }

    private fun took(far: Boolean) {
        if (!far) lanAt = 0L
        if (relayed != far) { relayed = far; main.post { changed() } }
    }

    // Wi-Fi or cable could hold the laptop; unknown counts as yes
    private fun nearby(): Boolean {
        return try {
            val cm = context.getSystemService(ConnectivityManager::class.java) ?: return true
            val net = cm.activeNetwork ?: return false
            val caps = cm.getNetworkCapabilities(net) ?: return true
            caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) || caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) ||
                caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
        } catch (_: Exception) { true }
    }

    // Network changed: poll at once; a dead LAN poll is cut
    private fun watchNet(want: Boolean) {
        val cm = context.getSystemService(ConnectivityManager::class.java) ?: return
        try {
            if (!want) { watch?.let { cm.unregisterNetworkCallback(it) }; watch = null; return }
            if (watch != null) return
            val cb = object : ConnectivityManager.NetworkCallback() {
                override fun onAvailable(network: Network) { lanAt = 0L; wake() }
                override fun onLost(network: Network) {
                    lanAt = 0L
                    synchronized(gate) {
                        if (on && !relayed) poll?.let { c -> Thread({ c.disconnect() }, "cut").start() }
                        lit = true
                        gate.notifyAll()
                    }
                }
            }
            cm.registerDefaultNetworkCallback(cb)
            watch = cb
        } catch (_: Exception) { }
    }

    private fun pairAt(k: ByteArray, base: String, quick: Boolean): JSONObject? =
        call(k, base, "/phone/pair", JSONObject().put("device", Build.MODEL), quick = quick)?.takeIf { it.optBoolean("ok") }

    // LAN addresses first, then the relay; both kept. Off the main thread.
    fun pairAny(hosts: List<String>, relayBase: String, code: String): Boolean {
        val lans = hosts.mapNotNull { lanOf(it) }.take(3)
        val rel = if (relayBase.isEmpty()) "" else relayOf(relayBase) ?: return false
        if (lans.isEmpty() && rel.isEmpty()) return false
        val k = derive(code)
        var lan = ""
        var r: JSONObject? = null
        for (h in lans) {
            r = pairAt(k, "http://$h", rel.isNotEmpty())
            if (r != null) { lan = h; break }
        }
        var far = false
        if (r == null && rel.isNotEmpty()) {
            r = pairAt(k, rel, false)
            // LAN address kept unproven; Wi-Fi is tried again later
            if (r != null) { lan = lans.firstOrNull() ?: ""; far = true }
        }
        if (r == null) return false
        // The laptop may name its relay even when the QR had none
        val learned = r.optString("r").takeIf { it.isNotEmpty() }?.let { relayOf(it) }
        stop()
        vault.put("pc.key", Base64.encodeToString(k, Base64.NO_WRAP))
        prefs.set("pc.host", lan)
        prefs.set("pc.relay", if (rel.isNotEmpty()) rel else learned ?: "")
        prefs.set("pc.name", r.optString("pc"))
        relayed = far
        lanAt = if (far) System.currentTimeMillis() + LAN_RETRY else 0L
        return true
    }

    // agentbridge://pair?a=ip:port,ip:port&r=<https relay base>&c=CODE
    // a= private addresses only and optional (relay-only QR); r= optional; one of them must be there
    fun parseLink(raw: String?): PairLink? {
        if (raw == null) return null
        val uri = try { Uri.parse(raw.trim()) } catch (_: Exception) { return null }
        if (!SCHEME.equals(uri.scheme, ignoreCase = true) || uri.host != "pair") return null
        val code = uri.getQueryParameter("c")?.trim()?.uppercase() ?: return null
        if (!Regex("^[A-Z0-9]{4}-?[A-Z0-9]{4}-?[A-Z0-9]{4}$").matches(code)) return null
        val hosts = uri.getQueryParameter("a").orEmpty().split(',').filter { it.isNotBlank() }.mapNotNull { lanOf(it) }.take(3)
        val rel = uri.getQueryParameter("r")?.let { relayOf(it) } ?: ""
        return if (hosts.isEmpty() && rel.isEmpty()) null else PairLink(hosts, rel, code)
    }

    // ip:port on a private range, or null
    fun lanOf(raw: String): String? {
        val h = raw.trim()
        val port = h.substringAfter(':', "").toIntOrNull() ?: return null
        return if (isLan(h.substringBefore(':')) && port in 1..65535) h else null
    }

    // https://domain[:port]/.../x/<32 hex>, no credentials, query or fragment; normalized or null
    fun relayOf(raw: String): String? {
        val u = try { java.net.URI(raw.trim().trimEnd('/')) } catch (_: Exception) { return null }
        if (!"https".equals(u.scheme, ignoreCase = true)) return null
        if (u.rawUserInfo != null || u.rawQuery != null || u.rawFragment != null) return null
        val h = u.host?.lowercase() ?: return null
        if (!Regex("^[a-z0-9-]+([.][a-z0-9-]+)+$").matches(h)) return null
        val path = u.rawPath ?: return null
        if (!RELAY_PATH.matches(path)) return null
        val port = when (u.port) { -1 -> ""; in 1..65535 -> ":${u.port}"; else -> return null }
        return "https://$h$port$path"
    }

    private fun relayName(base: String): String =
        if (base.isEmpty()) "" else try { java.net.URI(base).host ?: "" } catch (_: Exception) { "" }

    fun forget() {
        stop()
        vault.put("pc.key", null)
        prefs.set("pc.host", "")
        prefs.set("pc.relay", "")
        prefs.set("pc.name", "")
        relayed = false
        lanAt = 0L
        main.post { changed() }
    }

    fun start() {
        if (!paired) return
        synchronized(gate) {
            if (on) return
            on = true
            epoch++
            // A thread still leaving takes over
            if (thread == null) thread = Thread({ serve() }, "pc").apply { isDaemon = true; start() }
        }
        watchNet(true)
    }

    fun stop() {
        synchronized(gate) {
            on = false
            epoch++
            online = false
            thread?.interrupt()
            // Closing a socket can block
            poll?.let { c -> Thread({ c.disconnect() }, "cut").start() }
            poll = null
        }
        watchNet(false)
        asks = emptyList()
        runs = emptyList()
        done = emptyList()
        agents = emptyList()
        quota = null
    }

    // Screen lit or network back: poll now, skip any pause
    fun wake() {
        synchronized(gate) { lit = true; gate.notifyAll() }
    }

    // The one poll thread, across quick restarts
    private fun serve() {
        while (true) {
            val gen = synchronized(gate) {
                if (!on) { thread = null; return }
                // Left over from the last stop
                Thread.interrupted()
                epoch
            }
            try { loop(gen) } catch (_: InterruptedException) { }
        }
    }

    // True on change; old epochs never write
    private fun mark(gen: Int, up: Boolean): Boolean = synchronized(gate) {
        if (gen != epoch || online == up) false else { online = up; true }
    }

    private fun objects(o: JSONObject, name: String): List<JSONObject> {
        val a = o.optJSONArray(name) ?: JSONArray()
        return (0 until a.length()).mapNotNull { a.optJSONObject(it) }
    }

    // 0..100 given as a percent or a fraction
    private fun pctOf(o: JSONObject, name: String): Int? {
        if (!o.has(name) || o.isNull(name)) return null
        val v = o.optDouble(name, Double.NaN)
        if (v.isNaN()) return null
        val p = if (v > 0.0 && v < 1.0) v * 100.0 else v
        return Math.round(p).toInt().coerceIn(0, 100)
    }

    // Epoch seconds, ms, or an ISO time; 0 unknown
    private fun timeOf(o: JSONObject, name: String): Long {
        val raw = o.opt(name) ?: return 0L
        val n = if (raw is Number) raw.toLong() else raw.toString().trim().toLongOrNull()
        if (n != null) return if (n in 1 until 100_000_000_000L) n * 1000L else n.coerceAtLeast(0L)
        val t = raw.toString().trim()
        return try { java.time.OffsetDateTime.parse(t).toInstant().toEpochMilli() } catch (_: Exception) {
            try { java.time.Instant.parse(t).toEpochMilli() } catch (_: Exception) { 0L }
        }
    }

    private fun usageOf(o: JSONObject?): Usage? {
        if (o == null) return null
        val p = pctOf(o, "pct") ?: return null
        return Usage(p, timeOf(o, "resetsAt"))
    }

    private fun ctxOf(o: JSONObject?): CtxUse? {
        if (o == null) return null
        val used = o.optLong("used", 0L).coerceAtLeast(0L)
        val size = o.optLong("size", 0L).coerceAtLeast(0L)
        val pct = pctOf(o, "pct") ?: if (size > 0L) ((used * 100L + size / 2) / size).toInt().coerceIn(0, 100) else return null
        return CtxUse(used, size, pct)
    }

    private fun loop(gen: Int) {
        var since = -1
        var fails = 0
        while (gen == epoch) {
            val k = key()
            if (k == null) {
                synchronized(gate) { if (gen == epoch) { on = false; online = false } }
                return
            }
            synchronized(gate) { lit = false }
            val r = reach(k, "/phone/events", JSONObject().put("since", since), 32000, gen)
            if (r == null) {
                fails++
                if (mark(gen, false)) main.post { changed() }
                // Laptop gone: its questions go too
                if (fails == 3) {
                    since = -1
                    main.post { if (gen == epoch && asks.isNotEmpty()) { asks = emptyList(); changed() } }
                }
                // Slower retries while nobody looks
                val pause = when { fails < 3 -> 3000L; Power.low() || !Power.screenOn -> 60_000L; else -> 15_000L }
                synchronized(gate) { if (gen == epoch && !lit) gate.wait(pause) }
                continue
            }
            if (gen != epoch) return
            if (mark(gen, true)) main.post { changed() }
            fails = 0
            since = r.optInt("v", since)
            // A phone paired on Wi-Fi learns the relay later
            r.optString("r").takeIf { it.isNotEmpty() }?.let { relayOf(it) }?.let { if (it != relay) prefs.set("pc.relay", it) }
            val s = r.optJSONObject("s") ?: JSONObject()
            val pv = s.optInt("pv", 1)
            val rich = pv >= 2
            val newer = pv >= 3
            val newAsks = objects(s, "approvals").map { o ->
                val fl = o.optJSONArray("flags")
                val long = o.optBoolean("truncated")
                val short = o.optString("key")
                val full = o.optString("detail")
                val brief = !long && (o.has("cut") || full.isEmpty() || full == short)
                val kind = if (rich) o.optString("kind", "permission") else "permission"
                val qs = objects(o, "questions").map { q ->
                    AskQuestion(q.optString("question"), q.optString("header"), q.optBoolean("multiSelect"),
                        objects(q, "options").map { op -> AskOption(op.optString("label"), op.optString("description")) })
                }.filter { it.question.isNotEmpty() }
                AgentAsk(o.optInt("id"), o.optString("agent"), o.optString("project"), o.optString("tool"), short, o.optString("note"),
                    full, if (fl == null) emptyList() else (0 until fl.length()).map { fl.optString(it) }, brief, o.optBoolean("cut", long),
                    kind, qs, o.optString("plan"), o.optBoolean("planCut"), if (newer) o.optString("similar") else "", o.optString("risk"))
            }
            val newRuns = objects(s, "sessions").map {
                AgentRun(it.optInt("id", 0), it.optString("agent"), it.optString("project"), it.optString("state"), it.optString("activity"),
                    objects(it, "similar").map { x -> x.optString("label") to x.optLong("until") },
                    it.optBoolean("commands", false),
                    objects(it, "queue").map { q -> QueueItem(q.optInt("id"), q.optString("text"), q.optLong("at"), q.optString("state") == "sent", q.optLong("sentAt")) },
                    it.optString("wait"), it.optLong("waitUntil"), it.optString("model"), ctxOf(it.optJSONObject("ctx")))
            }
            val newAgents = objects(s, "agents").map { AgentLink(it.optString("kind"), it.optBoolean("linked", false)) }.filter { it.kind.isNotEmpty() }
            val newQuota = s.optJSONObject("quota")?.let { q ->
                val a = usageOf(q.optJSONObject("five_hour"))
                val b = usageOf(q.optJSONObject("seven_day"))
                if (a == null && b == null) null else Quota(a, b)
            }
            val newDone = objects(s, "finished").map {
                AgentDone(it.optInt("id"), it.optString("agent"), it.optString("project"), it.optString("summary"), it.optInt("secs"),
                    it.optBoolean("failed"), it.optLong("at"), it.optBoolean("hold"), it.optLong("until"))
            }
            val qOn = s.optBoolean("queueOn", false)
            val cOn = s.optBoolean("chatOn", true)
            val rOn = s.optBoolean("replyOn", false)
            main.post {
                if (gen == epoch) {
                    asks = newAsks; runs = newRuns; done = newDone; agents = newAgents; quota = newQuota; queueOn = qOn; this.pv = pv; chatOn = cOn; replyOn = rOn
                    changed()
                    fresh(newDone)
                }
            }
        }
    }

    // Each finished turn once, even after a restart
    private fun fresh(list: List<AgentDone>) {
        val seen = prefs.sp.getLong(DONE_AT, 0L)
        val unseen = list.filter { it.at > seen }
        if (unseen.isEmpty()) return
        prefs.sp.edit().putLong(DONE_AT, unseen.maxOf { it.at }).apply()
        onDone?.invoke(unseen)
    }

    // seen: the whole request was on screen
    // similar: also the same tool and pattern for 10 minutes; decision "always": the exact request for the session
    fun decide(id: Int, decision: String, seen: Boolean = false, similar: Boolean = false) {
        val body = JSONObject().put("id", id).put("decision", decision)
        if (seen) body.put("seen", "all")
        if (similar && decision == "allow") body.put("similar", true)
        send(body)
        asks = asks.filterNot { it.id == id }
        changed()
    }

    // Answers by question text
    fun answer(id: Int, answers: Map<String, String>) = reply(id, JSONObject().put("answers", JSONObject().apply { for ((q, v) in answers) put(q, v) }))

    // Approve the plan, or keep planning with feedback
    fun plan(id: Int, approve: Boolean, feedback: String = "") = reply(id, JSONObject().put("approve", approve).apply { if (!approve) put("feedback", feedback) })

    // Leave it to the terminal prompt
    fun terminal(id: Int) = reply(id, JSONObject().put("terminal", true))

    private fun reply(id: Int, body: JSONObject) {
        body.put("id", id)
        send(body)
        asks = asks.filterNot { it.id == id }
        changed()
    }

    // The finished agent continues with this text (after the device check)
    fun replyDone(id: Int, text: String, sent: ((Boolean) -> Unit)? = null) {
        send(JSONObject().put("done", id).put("reply", text.take(REPLY_MAX)), sent)
        done = done.filterNot { it.id == id }
        changed()
    }

    // Let it stop now; the card goes
    fun dismissDone(id: Int) {
        send(JSONObject().put("done", id).put("dismiss", true))
        done = done.filterNot { it.id == id }
        changed()
    }

    // Protocol 4: a command for the session's next Stop (after the device check); the next state shows it
    fun queue(session: Int, text: String, sent: ((Boolean) -> Unit)? = null) =
        send(JSONObject().put("queue", JSONObject().put("session", session).put("text", text.take(REPLY_MAX))), sent)

    // Protocol 4: drop a queued command
    fun cancelQueued(item: Int) {
        send(JSONObject().put("queue_cancel", item))
        runs = runs.map { r ->
            if (r.queue.none { it.id == item }) r
            else AgentRun(r.handle, r.agent, r.project, r.state, r.activity, r.similar, r.commands, r.queue.filterNot { it.id == item }, r.wait, r.waitUntil, r.model, r.ctx)
        }
        changed()
    }

    // Protocol 5: the session's conversation after line `after` (-1: from the start), read on the laptop; null when it did not answer
    fun chat(session: Int, after: Long, got: (ChatPage?) -> Unit) {
        reads.execute {
            val r = key()?.let { reach(it, "/phone/decide", JSONObject().put("chat", JSONObject().put("session", session).put("after", after))) }
            val c = r?.optJSONObject("chat")
            val page = if (c == null) null else ChatPage(c.optInt("session", session), objects(c, "items").map { ChatLine(it.optLong("seq"), it.optString("role"), it.optString("text"), it.optLong("at")) },
                c.optBoolean("more"), c.optBoolean("off"), c.optBoolean("reset"))
            main.post { got(page) }
        }
    }

    private fun send(body: JSONObject, sent: ((Boolean) -> Unit)? = null) {
        out.execute {
            val ok = key()?.let { reach(it, "/phone/decide", body) } != null
            if (sent != null) main.post { sent(ok) }
        }
    }

    // Private ranges only; never the internet
    private fun isLan(ip: String): Boolean {
        val p = ip.split('.').mapNotNull { it.toIntOrNull() }
        if (p.size != 4 || p.any { it !in 0..255 }) return false
        return p[0] == 10 || (p[0] == 192 && p[1] == 168) || (p[0] == 172 && p[1] in 16..31)
    }

    companion object {
        const val SCHEME = "agentbridge"
        const val REPLY_MAX = 4000
        private const val DONE_AT = "pc.done.at"
        // How often Wi-Fi is tried again while on the relay
        private const val LAN_RETRY = 3L * 60 * 1000
        private val RELAY_PATH = Regex("^(/[A-Za-z0-9_~-][A-Za-z0-9._~-]*)*/x/[0-9a-f]{32}$")
    }
}
