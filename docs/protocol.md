# agent-bridge wire protocol

Reference for the Android clone (stripped Tepi Android). **The wire format is Tepi's, unchanged**,
except the QR scheme. Source of truth: `desktop/internal/phone/` (`crypto.go`, `link.go`, `relay.go`,
`client.go` is a reference phone client) and `desktop/internal/core/manager.go` (state JSON).

## What the Android clone must change

| Item | Tepi Android | agent-bridge |
|---|---|---|
| QR / link scheme | `tepi://pair?...` | **`agentbridge://pair?...`** (same query params). `Pc.parseLink`: accept scheme `agentbridge` (optionally keep `tepi` too). Intent filter: `<data android:scheme="agentbridge" android:host="pair"/>`. |
| applicationId, name, branding | io.github.odlaver.tepi | your own |

Nothing else needs to change: salt, KDF, AES/HMAC, header names (`X-Tepi-*`), endpoints, JSON fields
and the relay path are identical, so `Pc.kt` works as is. Features the bridge does not serve
(files, clipboard, notifications) are answered harmlessly (see below), so you may simply delete them.

## Pairing link (QR)

```
agentbridge://pair?[a=<ip:port>[,<ip:port>...]&]c=<CODE>[&r=<urlencoded relay base>]
```

- `a`: up to 3 private IPv4 `ip:port` of the laptop's LAN listener (default-route address first).
  **Absent** when the laptop is relay-only (team builds default: no LAN listener, so no firewall
  prompt), e.g. `agentbridge://pair?c=ABCD-EFGH-JKMN&r=https%3A%2F%2Frelay.example.com%2Fx%2F<id>`.
  The phone must then pair and poll through `r` only. At least one of `a`/`r` is always present.
- `c`: `XXXX-XXXX-XXXX`, alphabet `ABCDEFGHJKMNPQRSTUVWXYZ23456789`, valid 5 minutes, burned after 5 wrong MACs.
- `r`: only when the relay is on: `https://<relay>/x/<32 hex id>` (url-encoded, `%3A%2F...`).

## Crypto (identical to Tepi; golden vectors in `desktop/internal/phone/crypto_test.go`, cross-checked with C#)

- Pairing key `K = PBKDF2-HMAC-SHA256(password = code without dashes, upper-case, UTF-8; salt = "tepi.phone.v1"; 60000 rounds; 32 bytes)`.
- Subkeys: `enc = HMAC-SHA256(K, "enc")`, `mac = HMAC-SHA256(K, "mac")`.
- Body = `base64( IV(16 random) || AES-256-CBC-PKCS7(enc, IV, UTF-8 JSON) )` (standard base64, no wrap).
- Request headers: `X-Tepi-Time` (unix ms, ±60 s), `X-Tepi-Nonce` (32 hex, single use for 2 min),
  `X-Tepi-Mac = hex(HMAC-SHA256(mac, "POST\n" + path + "\n" + time + "\n" + nonce + "\n" + body))`.
  `path` is always the `/phone/...` path, never the relay prefix.
- Response (200 only): body sealed the same way, header `X-Tepi-Mac = hex(HMAC(mac, "reply\n" + nonce + "\n" + body))`.
  Any other status has no body. Requests with an `Origin` header are refused (400).
- `/phone/pair` is MACed with the code key; every other path with the stored pairing key.

## Endpoints (all `POST`, sealed JSON in and out)

| Path | Request | Response |
|---|---|---|
| `/phone/pair` | `{"device":"Pixel 9"}` | `{"ok":true,"pc":"<hostname>"[,"r":"<relay base>"]}` |
| `/phone/events` | `{"since":<v or -1>}` long poll, up to 25 s | `{"v":<int>,"s":<state>,"o":[] [,"r":"<relay base>"]}` |
| `/phone/decide` | see below | `{"ok":true}` |
| `/phone/push` | anything (battery, clip…) | `{"ok":true}` (ignored) |
| `/phone/put`, `/phone/get` | — | `{"ok":false}` (no file transfer) |

Body caps: 64 KB (`/phone/push` 256 KB, `/phone/put` 1 MB). Unknown path: 404.

### State `s` (protocol `pv: 4`)

```json
{"pv":4,"queueOn":true,
 "approvals":[{"id":7,"agent":"Claude|Codex|Gemini","project":"web","tool":"Bash","key":"npm test",
   "note":"Run tests","detail":"npm test","flags":["jalan di latar"],"truncated":false,"cut":false,"risk":"",
   "kind":"permission|question|plan",
   "questions":[{"question":"…","header":"…","multiSelect":true,"options":[{"label":"…","description":"…"}]}],
   "plan":"…","planCut":false,
   "similar":"Bash: npm test …"}],
 "sessions":[{"project":"web","state":"ready|working|waiting|done","activity":"…","similar":[{"label":"…","until":<ms>}],
   "id":12,"agent":"Claude","commands":true,"queue":[{"id":5,"text":"jalankan lint","at":<ms>}]}],
 "finished":[{"id":3,"agent":"Claude","project":"web","summary":"…","secs":45,"failed":false,"at":<ms>,"hold":true,"until":<ms>}]}
```

`questions` only for `kind:"question"`, `plan`/`planCut` only for `kind:"plan"`, `similar` only when
"allow similar" is offered. Questions always come with `truncated`/`cut` = true (old-phone safety).
`detail` is capped at 1500 chars (+ `…`). `risk` non-empty = never "always"/"similar".
Protocol 4 adds `sessions[].id` (opaque int handle, stable for the session, not the agent's session id),
`agent`, `commands` (true = this session takes commands: Claude Code only) and `queue` (oldest first),
plus top-level `queueOn` (laptop setting "Terima perintah dari HP"). Phones on pv 3 ignore the new fields.

### `/phone/decide`

| Body | Meaning |
|---|---|
| `{"id":7,"decision":"allow"\|"deny"[,"seen":"all"][,"similar":true]}` | Permission. `seen:"all"`: the whole request was on screen (needed when `truncated`). `similar`: also allow the same tool+pattern 10 min in this session. Allow on a `cut` request is ignored. Allow on a question goes back to the terminal. |
| `{"id":7,"decision":"always"}` | **agent-bridge extension**: allow and auto-allow the exact same request for the rest of the session. Tepi Android never sends it; optional. |
| `{"id":7,"answers":{"<question text>":"<answer>"}}` | Question. Every question must be answered, else ignored. Multi-select: labels joined `", "`, "Other" text appended last. |
| `{"id":7,"approve":true}` / `{"id":7,"approve":false,"feedback":"…"}` | Plan. Approve only if `planCut` is false. |
| `{"id":7,"terminal":true}` | Back to the terminal prompt (hook gets an empty body). |
| `{"done":3,"reply":"…"}` / `{"done":3,"dismiss":true}` | Finished turn with `hold:true`: continue the agent with the text (max 4000 chars), or let it stop. |
| `{"queue":{"session":12,"text":"…"}}` | Command for session handle 12 (pv 4). See below. |
| `{"queue_cancel":5}` | Remove queued item 5 before it is delivered. |

Booleans are JSON `true` (the strings `"True"`/`"true"` are also accepted).

### Command queue (pv 4)

Send a prompt to a running Claude Code session from the phone. It is never typed into the terminal
(no keystroke injection): it is the `reason` of the session's Stop hook, which makes Claude Code keep
going with that text as the next instruction.

- `{"queue":{"session":<sessions[].id>,"text":"…"}}`: text is trimmed, hidden characters removed, capped
  at 4000 chars; empty text is ignored. Ignored when `queueOn` is false, the session is unknown/ended,
  or `commands` is false (Codex, Gemini).
  - The session sits at a held Stop (`finished[]` entry with `hold:true` for it): delivered at once,
    exactly like `{"done":…,"reply":…}`.
  - Otherwise appended to that session's `queue`: max 5 items (more are dropped), each expires 30 min
    after `at`. Memory only: lost when the laptop app restarts.
- `{"queue_cancel":<queue[].id>}`: removes the item (any session). Unknown id: no-op.
- At the session's next `Stop` the laptop pops the oldest live item and answers the hook at once with
  `{"decision":"block","reason":"<text>"}`. No hold, works with the reply setting off, and also when
  `stop_hook_active` is true (each item is an explicit user command). An empty queue answers as before
  (held reply when enabled, else empty), so it never loops. The session goes back to `working` with
  activity `Perintah dari HP`; the next item waits for the following Stop.
- Item ids and session handles are positive ints, unique per laptop run.
- The phone should confirm on the device (biometric/PIN, like approvals) before sending `queue`.
- Every decide reply is `{"ok":true}` even when ignored; read the next state to see the result.

## Relay

Laptop: WebSocket to `<relay url with ws(s)://>/link?id=<id>` with headers

- `X-Tepi-Link: <secret>` — 32 random bytes, base64 (44 chars), kept on the laptop (DPAPI/0600 file).
- `X-Relay-Team: <team code>` — only when a team code is set; the relay accepts codes of 8–128 chars.
- `id` = first 32 hex chars of `sha256(UTF-8 secret)`.

Phone: `POST https://<relay>/x/<id>/phone/<name>` with the same sealed body and `X-Tepi-*` headers.

Frames (JSON text messages, max 4 MB):

```
relay  -> laptop {"t":"ping"}                          (every 25 s; also WS ping)
laptop -> relay  {"t":"pong"}
relay  -> laptop {"t":"req","rid":"1a","method":"POST","path":"/phone/events",
                  "headers":{"content-type":"…","x-tepi-mac":"…","x-tepi-time":"…","x-tepi-nonce":"…"},
                  "bodyBase64":"<base64 of the raw sealed body>"}
laptop -> relay  {"t":"res","rid":"1a","status":200,
                  "headers":{"content-type":"text/plain","x-tepi-mac":"…"},
                  "bodyBase64":"<base64 of the sealed reply>"}
```

`rid` ≤ 32 chars; at most 8 requests in flight (more get `status:503`); non-200 answers carry no
`x-tepi-mac` and an empty body. The laptop reconnects with backoff 2→60 s and drops the link after
80 s of silence. A 403 on the upgrade (wrong team code / not allowed) shows as "relay menolak (403)".

## Hook side (agents → laptop, local only)

`http://127.0.0.1:<hook port>/hook` (Claude Code http hooks) and `/hook/<agent>` (the
`agent-bridge --ab-relay <agent>` command used by Codex, Gemini, WSL and SSH), header
`X-Bridge-Token: <token>`. Hook stdout rules are those of Tepi (`desktop/internal/core/ask.go`,
tests in `ask_test.go` / `e2e_test.go`); empty body always means "ask in the terminal".
