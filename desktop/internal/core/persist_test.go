package core

import (
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"agentbridge/internal/ojson"
)

func hev(name, sid, agent, extra string) *HookEvent {
	body := `{"hook_event_name":"` + name + `","session_id":"` + sid + `","cwd":"C:\\proj\\demo"` + extra + `}`
	return &HookEvent{Agent: agent, Name: name, SessionID: sid, Data: ojson.ParseObject([]byte(body))}
}

func tline(cwd, sid string) string {
	c, _ := json.Marshal(cwd)
	return `{"type":"assistant","cwd":` + string(c) + `,"sessionId":"` + sid + `","message":{"content":"rahasia"}}` + "\n"
}

func writeAt(t *testing.T, file, text string, mtime time.Time) {
	t.Helper()
	if err := os.MkdirAll(filepath.Dir(file), 0o700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(file, []byte(text), 0o600); err != nil {
		t.Fatal(err)
	}
	if err := os.Chtimes(file, mtime, mtime); err != nil {
		t.Fatal(err)
	}
}

func findSession(m *Manager, id string) *Session {
	m.mu.Lock()
	defer m.mu.Unlock()
	return m.sessions[id]
}

func phoneSession(t *testing.T, m *Manager, project string) *ojson.Object {
	t.Helper()
	st := ojson.ParseObject([]byte(m.StateJSON()))
	for _, x := range ojson.Arr(st, "sessions") {
		if ojson.Str(x, "project") == project {
			return x.(*ojson.Object)
		}
	}
	return nil
}

func TestPersistRestore(t *testing.T) {
	dir := t.TempDir()
	store := filepath.Join(dir, "app", StoreFile)
	prof := filepath.Join(dir, "home", ".claude")
	t1 := filepath.Join(prof, "projects", "C--proj-demo", "s1.jsonl")
	writeAt(t, t1, tline(`C:\proj\demo`, "s1"), time.Now())
	tj, _ := json.Marshal(t1)

	m1 := NewManager(nil)
	m1.StorePath = store
	m1.OnHook(hev("UserPromptSubmit", "s1", "claude", `,"transcript_path":`+string(tj)))
	m1.OnHook(hev("PreToolUse", "s1", "claude", `,"tool_name":"Bash","tool_input":{"command":"git status"}`))
	m1.OnHook(hev("SessionStart", "s2", "claude", ""))
	m1.OnHook(hev("SessionEnd", "s2", "claude", ""))
	m1.OnHook(hev("UserPromptSubmit", "c1", "codex", ""))
	s1 := findSession(m1, "s1")
	m1.PhoneQueue(s1.Handle, "perintah rahasia")
	if _, err := os.Stat(store); err == nil {
		t.Fatal("written at once, want debounced")
	}
	time.Sleep(1500 * time.Millisecond)
	b, err := os.ReadFile(store)
	if err != nil {
		t.Fatal("not written after ~1 s:", err)
	}
	text := string(b)
	var f storeFile
	if json.Unmarshal(b, &f) != nil || f.V != 1 {
		t.Fatal(text)
	}
	got := map[string]Record{}
	for _, r := range f.Sessions {
		got[r.ID] = r
	}
	if _, ok := got["s2"]; ok || len(got) != 2 {
		t.Fatal("want s1,c1 only:", text)
	}
	if len(f.Ended) != 1 || f.Ended[0].ID != "s2" {
		t.Fatal("ended tombstone:", text)
	}
	r := got["s1"]
	if r.Transcript != t1 || r.Project != "demo" || r.Cwd != `C:\proj\demo` || r.Handle != s1.Handle || r.Last == 0 || r.Started == 0 || r.Agent != "claude" || r.Activity != "Bash" {
		t.Fatalf("%+v", r)
	}
	for _, bad := range []string{"perintah rahasia", "hookToken", "approval", "queue"} {
		if strings.Contains(text, bad) {
			t.Fatal("stored", bad)
		}
	}
	// Exit save: same snapshot, file untouched
	m1.SaveNow()
	if b2, _ := os.ReadFile(store); string(b2) != text {
		t.Fatal("exit save changed the file")
	}

	// Restart: idle, same handle, queue empty, commands allowed
	m2 := NewManager(nil)
	m2.StorePath = store
	m2.Restore(false)
	r2 := findSession(m2, "s1")
	if r2 == nil || !r2.Idle() || r2.Handle != s1.Handle || r2.Transcript != t1 || len(r2.Queue) != 0 {
		t.Fatalf("%+v", r2)
	}
	if findSession(m2, "s2") != nil {
		t.Fatal("ended restored")
	}
	var ps *ojson.Object
	for _, x := range ojson.Arr(ojson.ParseObject([]byte(m2.StateJSON())), "sessions") {
		if int(ojson.Num(x, "id", 0)) == r2.Handle {
			ps = x.(*ojson.Object)
		}
	}
	if ps == nil || ojson.Str(ps, "state") != "idle" || ojson.Str(ps, "activity") != IdleNote || !ojson.True(ps, "commands") {
		t.Fatal(ojson.String(ps))
	}
	m2.PhoneQueue(r2.Handle, "lanjutkan")
	if got := m2.TakeQueued("s1"); got != "lanjutkan" {
		t.Fatal("queued to restored session:", got)
	}
	m2.OnHook(hev("SessionStart", "s3", "claude", ""))
	if findSession(m2, "s3").Handle <= s1.Handle {
		t.Fatal("new handle not above restored")
	}
	m2.OnHook(hev("UserPromptSubmit", "s1", "claude", ""))
	if r2.Dormant || r2.State != Working {
		t.Fatal("hook did not wake it")
	}
}

func TestPersistLivenessExpiry(t *testing.T) {
	dir := t.TempDir()
	store := filepath.Join(dir, StoreFile)
	t1 := filepath.Join(dir, "home", ".claude", "projects", "C--p", "l1.jsonl")
	writeAt(t, t1, tline(`C:\p`, "l1"), time.Now().Add(-time.Minute))
	now := time.Now()
	recs := []Record{
		{Agent: "claude", ID: "l1", Cwd: `C:\p`, Project: "p", Transcript: t1, Last: msOf(now.Add(-90 * time.Minute)), Started: msOf(now.Add(-2 * time.Hour)), Handle: 4},
		{Agent: "claude", ID: "c1", Project: "web", Last: msOf(now.Add(-100 * time.Minute)), Handle: 5},
		{Agent: "claude", ID: "old", Project: "old", Last: msOf(now.Add(-3 * time.Hour)), Handle: 6},
		{Agent: "claude", ID: "bad/id", Last: msOf(now)},
		{Agent: "claude", ID: "unc", Transcript: `\\srv\s\a.jsonl`, Last: msOf(now)},
	}
	if err := SaveStore(store, EncodeStore(recs, map[string]time.Time{"gone": now.Add(-3 * time.Hour)})); err != nil {
		t.Fatal(err)
	}
	m := NewManager(nil)
	m.StorePath = store
	m.Restore(false)
	if findSession(m, "old") != nil || findSession(m, "bad/id") != nil {
		t.Fatal("old or bad restored")
	}
	if u := findSession(m, "unc"); u == nil || u.Transcript != "" {
		t.Fatal("share path kept")
	}
	// Transcript written: last seen moves
	m.Tick()
	l := findSession(m, "l1")
	if l == nil || time.Since(l.Last) > 2*time.Minute {
		t.Fatal("liveness bump", l)
	}
	// Transcript deleted: dropped
	os.Remove(t1)
	m.Tick()
	if findSession(m, "l1") != nil {
		t.Fatal("deleted transcript kept")
	}
	// Idle past 2 h: dropped (clock moves)
	base := time.Now()
	m.now = func() time.Time { return base.Add(25 * time.Minute) }
	m.Tick()
	if findSession(m, "c1") != nil {
		t.Fatal("idle over 2 h kept")
	}
	// Old tombstones fall out of the file
	m.SaveNow()
	b, _ := os.ReadFile(store)
	if strings.Contains(string(b), `"gone"`) {
		t.Fatal(string(b))
	}
}

func TestDiscover(t *testing.T) {
	dir := t.TempDir()
	now := time.Now()
	p1, p2 := filepath.Join(dir, ".claude"), filepath.Join(dir, ".claude-kerja")
	d1 := filepath.Join(p1, "projects", "D--Proyek-api")
	writeAt(t, filepath.Join(d1, "s-fresh.jsonl"), tline(`D:\Proyek\api`, "s-fresh")+tline(`D:\Proyek\api`, "s-fresh"), now.Add(-3*time.Minute))
	writeAt(t, filepath.Join(d1, "s-old.jsonl"), tline(`D:\Proyek\api`, "s-old"), now.Add(-45*time.Minute))
	writeAt(t, filepath.Join(d1, "agent-1.jsonl"), tline(`D:\x`, "a"), now)
	writeAt(t, filepath.Join(d1, "s-fresh", "subagents", "agent-2.jsonl"), tline(`D:\x`, "a"), now)
	writeAt(t, filepath.Join(d1, "s-big.jsonl"), tline(`D:\Proyek\big`, "s-big")+`{"type":"user","x":"`+strings.Repeat("a", 20000)+`"}`+"\n", now.Add(-time.Minute))
	writeAt(t, filepath.Join(p2, "projects", "C--Users-me-tool", "s-nocwd.jsonl"), `{"type":"summary"}`+"\n", now.Add(-2*time.Minute))
	writeAt(t, filepath.Join(p2, "projects", "C--x", "s-junk.jsonl"), "hello\n", now)
	writeAt(t, filepath.Join(p2, "projects", "C--x", "s-known.jsonl"), tline(`C:\x`, "s-known"), now)
	writeAt(t, filepath.Join(p2, "projects", "C--y", "s-partial.jsonl"), tline(`C:\y`, "s-partial")+`{"type":"assist`, now)
	writeAt(t, filepath.Join(p2, "projects", "C--y", "s-ended.jsonl"), tline(`C:\y`, "s-ended"), now)

	found := Discover([]string{p1, p2, filepath.Join(dir, "missing")}, now, map[string]bool{"s-known": true})
	by := map[string]Record{}
	for _, r := range found {
		by[r.ID] = r
		if strings.Contains(r.Activity, "rahasia") {
			t.Fatal("content kept")
		}
	}
	if r, ok := by["s-fresh"]; !ok || r.Project != "api" || r.Cwd != `D:\Proyek\api` || r.Profile != "" || r.Agent != "claude" || !strings.HasSuffix(r.Transcript, "s-fresh.jsonl") {
		t.Fatalf("fresh %+v", r)
	}
	if d := now.Add(-3 * time.Minute).Sub(fromMs(by["s-fresh"].Last)); d > 2*time.Second || d < -2*time.Second {
		t.Fatal("last != mtime")
	}
	for _, no := range []string{"s-old", "agent-1", "agent-2", "s-junk", "s-known"} {
		if _, ok := by[no]; ok {
			t.Fatal("should skip", no)
		}
	}
	if by["s-big"].Project != "big" {
		t.Fatal("big last line", by["s-big"])
	}
	if r := by["s-nocwd"]; r.Project != "tool" || r.Profile != "kerja" {
		t.Fatalf("nocwd %+v", r)
	}
	if by["s-partial"].Project != "y" {
		t.Fatal("partial", by["s-partial"])
	}
	if len(found) < 2 || found[0].Last < found[len(found)-1].Last {
		t.Fatal("order")
	}

	// Through the manager: idle sessions, ended ones not found again
	m := NewManager(nil)
	m.Profiles = func() []string { return []string{p1, p2} }
	m.ended["s-ended"] = now
	m.Discover()
	if s := findSession(m, "s-fresh"); s == nil || !s.Idle() || s.Project != "api" {
		t.Fatal("manager discover", s)
	}
	if findSession(m, "s-ended") != nil {
		t.Fatal("ended found again")
	}
	if ps := phoneSession(t, m, "api"); ps == nil || ojson.Str(ps, "state") != "idle" {
		t.Fatal("phone state")
	}
}
