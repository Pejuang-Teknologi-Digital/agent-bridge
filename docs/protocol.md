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
| `/phone/decide` | see below | `{"ok":true}` (`{"ok":true,"chat":{…}}` for `chat`, pv 5) |
| `/phone/push` | anything (battery, clip…) | `{"ok":true}` (ignored) |
| `/phone/put`, `/phone/get` | — | `{"ok":false}` (no file transfer) |

Body caps: 64 KB (`/phone/push` 256 KB, `/phone/put` 1 MB). Unknown path: 404.

### State `s` (protocol `pv: 6`)

```json
{"pv":6,"queueOn":true,"replyOn":false,"chatOn":true,
 "approvals":[{"id":7,"agent":"Claude|Codex|Gemini","project":"web","tool":"Bash","key":"npm test",
   "note":"Run tests","detail":"npm test","flags":["jalan di latar"],"truncated":false,"cut":false,"risk":"",
   "kind":"permission|question|plan",
   "questions":[{"question":"…","header":"…","multiSelect":true,"options":[{"label":"…","description":"…"}]}],
   "plan":"…","planCut":false,
   "similar":"Bash: npm test …"}],
 "sessions":[{"project":"web","state":"ready|working|waiting|done","activity":"…","similar":[{"label":"…","until":<ms>}],
   "id":12,"agent":"Claude","commands":true,"wait":"held|idle","waitUntil":<ms>,
   "queue":[{"id":5,"text":"jalankan lint","at":<ms>,"state":"queued|sent","sentAt":<ms>}],
   "model":"Opus 4.7","ctx":{"used":84000,"size":200000,"pct":42},"cost":0.1235}],
 "finished":[{"id":3,"agent":"Claude","project":"web","summary":"…","secs":45,"failed":false,"at":<ms>,"hold":true,"until":<ms>}],
 "quota":{"five_hour":{"pct":31,"resetsAt":<ms>},"seven_day":{"pct":12,"resetsAt":<ms>}},
 "agents":[{"kind":"claude","linked":true},{"kind":"codex","linked":false},{"kind":"wsl:Ubuntu","linked":true}]}
```

`questions` only for `kind:"question"`, `plan`/`planCut` only for `kind:"plan"`, `similar` only when
"allow similar" is offered. Questions always come with `truncated`/`cut` = true (old-phone safety).
`detail` is capped at 1500 chars (+ `…`). `risk` non-empty = never "always"/"similar".
Protocol 4 adds `sessions[].id` (opaque int handle, stable for the session, not the agent's session id),
`agent`, `commands` (true = this session takes commands: Claude Code only) and `queue` (oldest first),
plus top-level `queueOn` (laptop setting "Terima perintah dari HP"). Phones on pv 3 ignore the new fields.

Protocol 5 adds (older phones ignore them; a pv 5 phone hides the chat against a pv 4 laptop):

- `sessions[].wait`: `"held"` = its Stop hook is held waiting for a phone reply until `waitUntil` (unix ms);
  `"idle"` = done/ready/restored, nothing holds it: a queued command goes in only when the terminal is used
  again (instant only with "Tunggu balasan dari HP" on). Absent while working or waiting for a permission.
- `queue[].state`: `"queued"` or `"sent"` (handed to the agent, `sentAt` ms). Sent items stay listed 30 min after
  `sentAt`, at most 10 per session; only queued ones count toward the limit of 5 and can be cancelled. A command
  taken by a held Stop shows as sent at once. (A pv 4 phone shows sent items like queued ones.)
- Top-level `replyOn` (Stop hold for phone replies; missing = false) and `chatOn` (conversation on the phone;
  missing = true).

Protocol 6 adds (all optional, older phones ignore them; numbers come from the Claude Code status line, see
"Status line" below, so they appear only for Claude Code sessions once its status line has run):

- `sessions[].model`: model display name (`"Opus 4.7"`), ≤ 40 chars. Absent when unknown.
- `sessions[].ctx`: context window `{"used":<tokens>,"size":<tokens>,"pct":<0-100 int>}`. Present only when `pct`
  is known; `used` (input + cache creation + cache read tokens of the last request) and `size` (window size) only
  when known.
- `sessions[].cost`: session cost in USD (`total_cost_usd`, 4 decimals). Absent when unknown.
- Top-level `quota`: account plan usage `{"five_hour":{"pct":<int>,"resetsAt":<unix ms>},"seven_day":{…}}` from the
  latest status line that carried rate limits (any session, any profile). `resetsAt` may be missing; a window whose
  `resetsAt` has passed is left out; `quota` is left out when no window is left or the data is older than 7 days.
- Top-level `agents`: `[{"kind":"claude"|"codex"|"gemini"|…|"wsl:<distro>","linked":bool}]`, the agents found
  (present or linked) on this PC; `wsl:<distro>` for every distro hooks were installed in (always `linked:true`).
  Always present, maybe `[]`. Refreshed at start, after Hubungkan/Lepas and every ~2 minutes.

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
| `{"chat":{"session":12,"after":-1}}` | pv 5: the session's conversation; answered in the reply, changes nothing. See below. |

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
- Mid-turn (Claude Code only, both builds): at the session's next `PostToolUse` hook the laptop takes
  **every** live item at once (marked sent, state published) and answers immediately (no hold; the hook
  has a 5 s timeout) with
  `{"hookSpecificOutput":{"hookEventName":"PostToolUse","additionalContext":"Pesan dari HP pengguna (dikirim saat kamu bekerja), perlakukan seperti pesan pengguna:\n<text 1>\n\n<text 2>"}}`.
  Without live items `PostToolUse` answers empty as before. Stop delivery stays the fallback for a turn
  with no tool step left; a held Stop still takes a new item at once. Codex and Gemini are untouched.
- Item ids and session handles are positive ints, unique per laptop run.
- The phone should confirm on the device (biometric/PIN, like approvals) before sending `queue`.
- Every decide reply is `{"ok":true}` even when ignored; read the next state to see the result (except `chat`).

### Session chat (pv 5)

`{"chat":{"session":<handle>,"after":<seq or -1>}}` →
`{"ok":true,"chat":{"session":<handle>,"items":[{"seq":n,"role":"user|assistant|tool|phone","text":"…","at":<ms>}],"more":false[,"reset":true][,"off":true]}}`

- Read-only from the session's Claude Code transcript (jsonl) on the laptop: the last 256 KB (a first look,
  `after` -1, with fewer than 20 items reads the last 1 MB once). Items with `seq > after`, newest 40, oldest first,
  at most ~64 000 characters in all. `seq` = byte offset of the line + block index within the line (stable while the
  file grows). The phone starts with `after:-1`, then sends its newest `seq`.
- `more`: older items exist that are not listed (tail cut, or more than 40 new: the phone replaces its list).
  `reset`: `after` is past the end (transcript shorter or replaced): items are from the start again.
  `off`: setting "Tampilkan percakapan di HP" is off (items `[]`). `session` is echoed; ignore a mismatch.
- Mapping: user text → `user`; assistant text blocks → `assistant` (4000 chars + `…`); `tool_use` → `tool`, one line
  like `Bash · <first 60 chars of the command>…`, `Read · Main.cs`, `github · create_issue` (mcp); user lines that start
  with `Stop hook feedback:` (queued commands and phone replies, `isMeta`) → `phone`, prefix removed. Skipped:
  thinking, tool results, other meta lines, sidechains (subagents), compact summaries, slash-command/notice lines,
  API error lines, malformed lines, the unfinished last line.
- Codex/Gemini/unknown sessions, and transcripts not readable on the laptop (WSL/SSH): items `[]`.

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

### Team invite code (`ab1-`)

One string that carries the relay address and the team code, pasted once on each laptop (Windows island,
Go build). Phones never see it: they get the relay address from the pairing QR as before.

```
ab1-<base64url, no padding, of compact UTF-8 JSON>
{"r":"https://relay.example.com","t":"<team code>"}             required
{"r":"https://relay.example.com/sub","t":"<team code>","n":"Tim Inti"}   with the optional team name
```

- Keys in this order, no spaces; strings escape only `"`, `\` and control characters (both builds write the same
  bytes). Readers ignore unknown keys and key order.
- `r`: same rule as the relay address setting: absolute `https://` URL without a query (`http://` only for
  `localhost` / `127.0.0.1`); a trailing `/` is dropped. A path is allowed (relay behind a reverse-proxy path).
- `t`: the relay's `X-Relay-Team` rule, 8–128 characters, printable ASCII without spaces (`0x21`–`0x7E`).
- `n`: optional display name, control characters dropped, ≤ 64 characters.
- Reading: whitespace and new lines are trimmed and the first `ab1-[A-Za-z0-9_-]+` run inside any pasted text is
  taken (so a chat message with the code in it works); stray `=` padding is accepted. Anything else is refused
  with an Indonesian reason (no `ab1-`, broken base64/JSON, non-string fields, bad relay, bad team code).
- Applying: relay address → `config.json` (`relayUrl`, `relayOn: true`, `teamName`), team code → the secret store
  (`relay.team`: DPAPI on Windows, mode 0600 file on macOS), relay restarted. `lanOn` becomes `false` unless
  `lanChosen` is `true` (the Wi-Fi switch was set by hand), so a relay-joined install opens no LAN port.
- Making one: only when the relay address and team code are both set; built from the saved values.
- CLI (scripted installs; the app must not be running): `AgentBridge.exe --join <code>` /
  `agent-bridge join <code>` (or `--join`), prints the result, exit 0 joined / 1 refused.
- Test vector (both builds): relay `https://relay.example.com`, team `tim-pejuang-01`, no name →
  `ab1-eyJyIjoiaHR0cHM6Ly9yZWxheS5leGFtcGxlLmNvbSIsInQiOiJ0aW0tcGVqdWFuZy0wMSJ9`.

The code is a secret: whoever has it can link a laptop to the team relay (it does not open anyone's phone or
sessions, which stay sealed with each laptop↔phone pair key). Rotate by changing the code in `RELAY_TEAMS`.

## Hook side (agents → laptop, local only)

`http://127.0.0.1:<hook port>/hook` (Claude Code http hooks) and `/hook/<agent>` (the
`agent-bridge --ab-relay <agent>` command used by Codex, Gemini, WSL and SSH), header
`X-Bridge-Token: <token>`. Hook stdout rules are those of Tepi (`desktop/internal/core/ask.go`,
tests in `ask_test.go` / `e2e_test.go`); empty body always means "ask in the terminal".

### Status line (local, protocol 6)

"Hubungkan" for Claude Code also sets `statusLine` in every profile (`~/.claude`, `~/.claude-*`) to

```
"C:/…/AgentBridge.exe" --ab-statusline      (Windows island; forward slashes, double quotes)
"C:/…/agent-bridge.exe" --ab-statusline     (Go build on Windows)
'/…/agent-bridge' --ab-statusline           (Go build on macOS/Linux)
```

`AgentBridge.exe --statusline` and `agent-bridge statusline` are accepted too. A statusLine whose `command` ends
with ` --ab-statusline` is ours (either build); Tepi's `"…Tepi.exe" --statusline` is not. `padding` and
`refreshInterval` of the user's old line are copied into ours.

The command reads Claude Code's statusLine JSON from stdin (≤ 1 MB) and:

1. If the app runs (Windows: its mutex), posts one event to `/hook` with `X-Bridge-Token`, 250 ms at most
   (Claude Code never waits on it):
   ```json
   {"hook_event_name":"Usage","session_id":"…","model":"Opus 4.7","ctx":{"used":84000,"size":200000,"pct":42},
    "cost":0.1235,"five_hour":{"pct":31,"resetsAt":<unix ms>},"seven_day":{"pct":12,"resetsAt":<unix ms>}}
   ```
   Unknown fields are left out. From the input: `model.display_name`; `context_window.context_window_size`,
   `context_window.used_percentage` (else used×100/size), used = `current_usage.input_tokens +
   cache_creation_input_tokens + cache_read_input_tokens` (else pct×size/100); `cost.total_cost_usd`;
   `rate_limits.five_hour|seven_day.used_percentage` and `resets_at` (unix s → ms). Sent only with a session id or
   a quota window. The hub answers 200 at once; the manager never creates a session or changes its state for it,
   keeps the numbers per `session_id` (64 at most) and republishes only when a phone-visible value changed.
2. Runs the user's previous statusLine command (stored, see below) with the same stdin through the shell Claude Code
   uses (Git Bash on Windows, else PowerShell; `/bin/sh -c` elsewhere), env `AGENT_BRIDGE_STATUSLINE=1` (a chained
   copy of ours never chains again), timeout 4 s (killed), stdout capped at 16 KB, and prints its output as is.
   This also chains Tepi's status line when it was the previous one.
3. Without a previous line (or empty output) prints its own: `Opus 4.7 · ctx 42% · 5j 31% · 7h 12%`.
   Always exit 0; errors print nothing.

Profile of a run: `CLAUDE_CONFIG_DIR` folder name, else the `.claude*` segment of `transcript_path`, else `.claude`.

Store: `<config dir>/statusline.json` (`%APPDATA%\agent-bridge`, shared by both builds):
`{"<profile>":{"had":true,"value":<old statusLine, verbatim>}}` (`had:false` = there was none). Profile key =
folder name lower-cased, only `a-z 0-9 . _ -`, ≤ 40 chars. Written before settings.json changes, never overwritten
while ours is installed. "Lepas" puts `value` back (or removes `statusLine` when `had` is false) only if the
current line is still ours, then drops the record; the file is deleted when empty. Claude Code counts as linked
only when the hooks and our statusLine are both in every profile. When Tepi's hooks (`X-Tepi-Token`) or status
line are found in a Claude profile, the settings show a warning: both apps would answer the same permissions.
