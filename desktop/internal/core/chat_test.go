package core

import (
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"testing"
	"time"

	"agentbridge/internal/ojson"
)

func jUser(text, extra string) string {
	return `{"type":"user","timestamp":"2026-12-24T12:10:47.278Z"` + extra + `,"message":{"role":"user","content":` + ojson.String(text) + "}}\n"
}

func jBlocks(blocks, extra string) string {
	return `{"type":"assistant","timestamp":"2026-12-24T12:10:48.000Z"` + extra + `,"message":{"role":"assistant","content":[` + blocks + "]}}\n"
}

const longCommand = "git status && echo 0123456789012345678901234567890123456789012345678901234567890123456789 TOKEN=rahasia"

// fakeTranscript: the same lines as the Windows harness (ChatTranscript).
func fakeTranscript() string {
	var b strings.Builder
	b.WriteString(jUser("halo agen", ""))
	b.WriteString(jBlocks(`{"type":"thinking","thinking":"rahasia pikiran","signature":"abc"}`, ""))
	b.WriteString(jBlocks(`{"type":"text","text":"Siap, saya cek."}`, ""))
	b.WriteString(jBlocks(`{"type":"tool_use","id":"t1","name":"Bash","input":{"command":`+ojson.String(longCommand)+`}}`, ""))
	b.WriteString(`{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","content":"isi hasil"}]}}` + "\n")
	b.WriteString("{bad json line\n")
	b.WriteString("not json at all\n")
	b.WriteString(jBlocks(`{"type":"text","text":`+ojson.String(strings.Repeat("x", 5000))+`}`, ""))
	b.WriteString(jUser("Stop hook feedback:\nlanjutkan dari HP", `,"isMeta":true,"hookFeedback":{"event":"Stop"}`))
	b.WriteString(jUser("Stop hook feedback:\n[curl -s -m 630 http://127.0.0.1:1/hook]: perintah lama", ""))
	b.WriteString(jUser("<command-name>/clear</command-name>", ""))
	b.WriteString(jUser("info meta", `,"isMeta":true`))
	b.WriteString(jBlocks(`{"type":"text","text":"subagent"}`, `,"isSidechain":true`))
	b.WriteString(`{"type":"system","content":"sistem"}` + "\n")
	b.WriteString(jBlocks(`{"type":"text","text":"Dua blok"},{"type":"tool_use","id":"t2","name":"Read","input":{"file_path":"C:\\proj\\chat\\app.cs"}}`, ""))
	return b.String()
}

func roles(items []ChatItem) string {
	var r []string
	for _, x := range items {
		r = append(r, x.Role)
	}
	return strings.Join(r, ",")
}

func TestChatMapping(t *testing.T) {
	items := ParseChat([]byte(fakeTranscript()), 0)
	if got := roles(items); got != "user,assistant,tool,assistant,phone,phone,assistant,tool" {
		t.Fatal(got)
	}
	want := []string{"halo agen", "Siap, saya cek.", "Bash · " + longCommand[:60] + "…", "", "lanjutkan dari HP", "perintah lama", "Dua blok", "Read · app.cs"}
	for i, w := range want {
		if w != "" && items[i].Text != w {
			t.Fatalf("item %d: %q", i, items[i].Text)
		}
	}
	if strings.Contains(items[2].Text, "rahasia") {
		t.Fatal("command tail sent")
	}
	if n := len([]rune(items[3].Text)); n != 4001 || !strings.HasSuffix(items[3].Text, "…") {
		t.Fatal("long text", n)
	}
	if items[0].At != time.Date(2026, 12, 24, 12, 10, 47, 278e6, time.UTC).UnixMilli() {
		t.Fatal("at", items[0].At)
	}
	for i := 1; i < len(items); i++ {
		if items[i].Seq <= items[i-1].Seq {
			t.Fatal("seq not rising")
		}
	}
	if items[0].Seq != 0 || items[7].Seq != items[6].Seq+1 {
		t.Fatal("seq", items[0].Seq, items[6].Seq, items[7].Seq)
	}
	all := ""
	for _, x := range items {
		all += x.Text + "\n"
	}
	for _, no := range []string{"rahasia pikiran", "isi hasil", "subagent", "/clear", "info meta", "sistem"} {
		if strings.Contains(all, no) {
			t.Fatal("shown:", no)
		}
	}
	// Cut first piece is skipped when the tail starts mid-file
	if got := ParseChat([]byte(`ial","content":"x"}}`+"\n"+jUser("kedua", "")), 100); len(got) != 1 || got[0].Text != "kedua" {
		t.Fatal("cut tail", got)
	}
	if ToolLine("mcp__github__create_issue", nil) != "github · create_issue" || ToolLine("Read", nil) != "Read" {
		t.Fatal(ToolLine("mcp__github__create_issue", nil), ToolLine("Read", nil))
	}
}

func TestChatIncrementalAndTail(t *testing.T) {
	dir := t.TempDir()
	file := filepath.Join(dir, "c1.jsonl")
	os.WriteFile(file, []byte(fakeTranscript()), 0o600)
	items, more := ReadChat(file, -1)
	if len(items) != 8 || more {
		t.Fatal(len(items), more)
	}
	last := items[len(items)-1].Seq
	if got, _ := ReadChat(file, last); len(got) != 0 {
		t.Fatal("after last", got)
	}
	f, _ := os.OpenFile(file, os.O_APPEND|os.O_WRONLY, 0o600)
	f.WriteString(jBlocks(`{"type":"text","text":"Selesai."}`, ""))
	f.Close()
	next, _ := ReadChat(file, last)
	if len(next) != 1 || next[0].Text != "Selesai." || next[0].Seq <= last {
		t.Fatal(next)
	}
	// A line still being written: not yet
	f, _ = os.OpenFile(file, os.O_APPEND|os.O_WRONLY, 0o600)
	f.WriteString(`{"type":"user","message":{"content":"setengah`)
	f.Close()
	if got, _ := ReadChat(file, last); len(got) != 1 {
		t.Fatal("partial", got)
	}

	big := filepath.Join(dir, "big.jsonl")
	var b strings.Builder
	for i := 0; i < 400; i++ {
		b.WriteString(jUser("pesan "+strconv.Itoa(i)+" "+strings.Repeat("y", 900), ""))
	}
	os.WriteFile(big, []byte(b.String()), 0o600)
	tail, more := ReadChat(big, -1)
	if len(tail) != ChatMaxItems || !more || !strings.HasPrefix(tail[len(tail)-1].Text, "pesan 399 ") {
		t.Fatal(len(tail), more)
	}
	if got, more := ReadChat(big, tail[len(tail)-3].Seq); len(got) != 2 || more {
		t.Fatal("incremental big", len(got), more)
	}
	if got, _ := ReadChat(filepath.Join(dir, "none.jsonl"), -1); len(got) != 0 {
		t.Fatal("missing file")
	}
	// Shorter or replaced transcript: reset, from the start
	if got, _, reset := ReadChatReset(file, 1<<40); !reset || len(got) == 0 {
		t.Fatal("reset", len(got), reset)
	}
	if _, _, reset := ReadChatReset(file, last); reset {
		t.Fatal("reset on a normal read")
	}
	// Few long lines: a first look reads 1 MB once
	wide := filepath.Join(dir, "wide.jsonl")
	b.Reset()
	for i := 0; i < 30; i++ {
		b.WriteString(jUser("panjang "+strconv.Itoa(i), `,"pad":"`+strings.Repeat("z", 20000)+`"`))
	}
	os.WriteFile(wide, []byte(b.String()), 0o600)
	if got, _ := ReadChat(wide, -1); len(got) != 30 || got[0].Text != "panjang 0" {
		t.Fatal("1 MB first look", len(got))
	}
}

func TestE2EChat(t *testing.T) {
	r := newRig(t, 30)
	on := true
	r.mgr.ChatOn = func() bool { return on }
	r.link.OnChat = r.mgr.Chat
	file := filepath.Join(t.TempDir(), "s1.jsonl")
	os.WriteFile(file, []byte(fakeTranscript()), 0o600)
	wait(t, r.hook("/hook", `{"hook_event_name":"UserPromptSubmit","session_id":"ch1","cwd":"/p/chat","transcript_path":`+ojson.String(file)+`}`))
	wait(t, r.hook("/hook/codex", `{"hook_event_name":"UserPromptSubmit","session_id":"cx1","cwd":"/p/cxchat"}`))
	sid := ojson.Num(r.poll(session("chat")), "id", 0)
	cx := ojson.Num(r.poll(session("cxchat")), "id", 0)
	res, err := r.phone.Call("/phone/decide", ojson.New("chat", ojson.New("session", sid, "after", -1)))
	if err != nil || !ojson.True(res, "ok") {
		t.Fatal(err)
	}
	c := ojson.Obj(res, "chat")
	items := ojson.Arr(c, "items")
	if ojson.Num(c, "session", 0) != sid || len(items) != 8 || ojson.True(c, "more") || c.Has("off") {
		t.Fatal(ojson.String(res))
	}
	if ojson.Str(items[4], "role") != "phone" || ojson.Str(items[4], "text") != "lanjutkan dari HP" || ojson.Num(items[0], "seq", -1) != 0 || ojson.Num(items[0], "at", 0) <= 0 {
		t.Fatal(ojson.String(items[4]))
	}
	lastSeq := ojson.Num(items[7], "seq", 0)
	if st := ojson.ParseObject([]byte(r.mgr.StateJSON())); !ojson.True(st, "chatOn") || !st.Has("replyOn") || ojson.True(st, "replyOn") {
		t.Fatal("top-level flags")
	}
	if res, _ := r.phone.Call("/phone/decide", ojson.New("chat", ojson.New("session", sid, "after", 1<<40))); !ojson.True(ojson.Obj(res, "chat"), "reset") {
		t.Fatal("reset flag", ojson.String(res))
	}
	res, _ = r.phone.Call("/phone/decide", ojson.New("chat", ojson.New("session", sid, "after", lastSeq)))
	if len(ojson.Arr(ojson.Obj(res, "chat"), "items")) != 0 {
		t.Fatal("incremental", ojson.String(res))
	}
	// Codex, unknown handle: nothing
	for _, h := range []float64{cx, 987654} {
		res, _ = r.phone.Call("/phone/decide", ojson.New("chat", ojson.New("session", h, "after", -1)))
		if !ojson.True(res, "ok") || len(ojson.Arr(ojson.Obj(res, "chat"), "items")) != 0 {
			t.Fatal(ojson.String(res))
		}
	}
	// Setting off
	on = false
	res, _ = r.phone.Call("/phone/decide", ojson.New("chat", ojson.New("session", sid, "after", -1)))
	if c := ojson.Obj(res, "chat"); len(ojson.Arr(c, "items")) != 0 || !ojson.True(c, "off") {
		t.Fatal(ojson.String(res))
	}
	// Plain decide reply unchanged
	if res, _ = r.phone.Call("/phone/decide", ojson.New("queue_cancel", 1)); ojson.String(res) != `{"ok":true}` {
		t.Fatal(ojson.String(res))
	}
}

func TestE2EWaitAndSent(t *testing.T) {
	r := newRig(t, 30)
	wait(t, r.hook("/hook", `{"hook_event_name":"UserPromptSubmit","session_id":"w1","cwd":"/p/wt"}`))
	s := r.poll(session("wt")).(*ojson.Object)
	if s.Has("wait") || s.Has("waitUntil") {
		t.Fatal("working has wait", ojson.String(s))
	}
	sid := ojson.Num(s, "id", 0)
	r.decide(ojson.New("queue", ojson.New("session", sid, "text", "jalankan tes")))
	s = r.poll(queueLen("wt", 1)).(*ojson.Object)
	q := ojson.Arr(s, "queue")[0]
	if ojson.Str(q, "state") != "queued" || q.(*ojson.Object).Has("sentAt") {
		t.Fatal(ojson.String(q))
	}
	if got := wait(t, r.hook("/hook", `{"hook_event_name":"Stop","session_id":"w1"}`)); !strings.Contains(got, "jalankan tes") {
		t.Fatal(got)
	}
	s = r.poll(func(st *ojson.Object) any {
		x, _ := session("wt")(st).(*ojson.Object)
		if x != nil && len(ojson.Arr(x, "queue")) == 1 && ojson.Str(ojson.Arr(x, "queue")[0], "state") == "sent" {
			return x
		}
		return nil
	}).(*ojson.Object)
	q = ojson.Arr(s, "queue")[0]
	if ojson.Num(q, "sentAt", 0) <= 0 || ojson.Str(q, "text") != "jalankan tes" || s.Has("wait") {
		t.Fatal(ojson.String(s))
	}
	if r.mgr.TakeQueued("w1") != "" || len(r.mgr.Waiting(int(sid))) != 0 {
		t.Fatal("sent item delivered again")
	}
	// Cancel of a sent item: no-op
	r.decide(ojson.New("queue_cancel", ojson.Num(q, "id", 0)))
	// Plain stop: idle
	wait(t, r.hook("/hook", `{"hook_event_name":"Stop","session_id":"w1","stop_hook_active":true}`))
	s = r.poll(func(st *ojson.Object) any {
		if x, _ := session("wt")(st).(*ojson.Object); x != nil && ojson.Str(x, "wait") == "idle" {
			return x
		}
		return nil
	}).(*ojson.Object)
	if s.Has("waitUntil") || len(ojson.Arr(s, "queue")) != 1 {
		t.Fatal(ojson.String(s))
	}
	// Five waiting besides the sent one; the sent one goes 30 min after it went out
	for i := 0; i < 7; i++ {
		r.decide(ojson.New("queue", ojson.New("session", sid, "text", "cmd "+strconv.Itoa(i))))
	}
	if n := len(r.mgr.Waiting(int(sid))); n != 5 {
		t.Fatal("sent counted against max", n)
	}
	r.advance(31 * time.Minute)
	r.mgr.Tick()
	r.poll(func(st *ojson.Object) any {
		if x, _ := session("wt")(st).(*ojson.Object); x != nil && len(ojson.Arr(x, "queue")) == 0 {
			return x
		}
		return nil
	})
}

func TestE2EWaitHeld(t *testing.T) {
	r := newRig(t, 30)
	r.hub.ReplyOn.Store(true)
	r.mgr.ReplyOn = func() bool { return true }
	r.phone.Call("/phone/events", ojson.New("since", -2))
	wait(t, r.hook("/hook", `{"hook_event_name":"UserPromptSubmit","session_id":"h1","cwd":"/p/held"}`))
	r.advance(40 * time.Second)
	h := r.hook("/hook", `{"hook_event_name":"Stop","session_id":"h1","stop_hook_active":false}`)
	s := r.poll(func(st *ojson.Object) any {
		if x, _ := session("held")(st).(*ojson.Object); x != nil && ojson.Str(x, "wait") == "held" {
			return x
		}
		return nil
	}).(*ojson.Object)
	if until := int64(ojson.Num(s, "waitUntil", 0)); until <= r.mgr.now().UnixMilli() {
		t.Fatal("waitUntil", ojson.String(s))
	}
	r.decide(ojson.New("queue", ojson.New("session", ojson.Num(s, "id", 0), "text", "buat README")))
	if got := wait(t, h); got != `{"decision":"block","reason":"buat README"}` {
		t.Fatal(got)
	}
	r.poll(func(st *ojson.Object) any {
		x, _ := session("held")(st).(*ojson.Object)
		if x != nil && !x.Has("wait") && len(ojson.Arr(x, "queue")) == 1 && ojson.Str(ojson.Arr(x, "queue")[0], "state") == "sent" {
			return x
		}
		return nil
	})
}
