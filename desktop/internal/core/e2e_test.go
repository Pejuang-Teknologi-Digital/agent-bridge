package core

import (
	"io"
	"net/http"
	"net/http/httptest"
	"strconv"
	"strings"
	"sync"
	"testing"
	"time"

	"agentbridge/internal/ojson"
	"agentbridge/internal/phone"
)

type mem struct {
	k []byte
	d string
}

func (m *mem) Load() ([]byte, string, bool)  { return m.k, m.d, m.k != nil }
func (m *mem) Save(k []byte, d string) error { m.k, m.d = k, d; return nil }
func (m *mem) Delete()                       { m.k = nil }

type rig struct {
	t      *testing.T
	hub    *Hub
	mgr    *Manager
	link   *phone.Link
	phone  *phone.Client
	hookAt string
	clock  time.Time
	mu     sync.Mutex
	since  int
}

const token = "0123456789abcdef0123456789abcdef0123456789abcdef"

func newRig(t *testing.T, wait int) *rig {
	r := &rig{t: t, clock: time.Now(), since: -1}
	r.link = phone.NewLink(&mem{})
	r.link.PollWait = 2 * time.Second
	lan := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, q *http.Request) {
		body, _ := io.ReadAll(q.Body)
		h := map[string]string{}
		for k := range q.Header {
			h[strings.ToLower(k)] = q.Header.Get(k)
		}
		a := r.link.Handle(q.Method, q.URL.Path, h, body)
		if a.Status != 200 {
			w.WriteHeader(a.Status)
			return
		}
		w.Header().Set("X-Tepi-Mac", a.Mac)
		io.WriteString(w, a.Body)
	}))
	t.Cleanup(lan.Close)
	r.mgr = NewManager(r.link)
	r.mgr.now = func() time.Time { r.mu.Lock(); defer r.mu.Unlock(); return r.clock }
	r.hub = NewHub(token, wait)
	r.mgr.Attach(r.hub)
	r.link.OnDecide = r.mgr.PhoneDecide
	r.link.OnReply = r.mgr.PhoneReply
	r.link.OnDone = r.mgr.PhoneDone
	r.link.OnQueue = r.mgr.PhoneQueue
	r.link.OnQueueCancel = r.mgr.PhoneQueueCancel
	port, err := r.hub.Start(0)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(r.hub.Stop)
	r.hookAt = "http://127.0.0.1:" + strconv.Itoa(port)
	// Pair the fake phone with a fresh code
	code := r.link.NewCode()
	r.phone = &phone.Client{Key: phone.Derive(code), Base: lan.URL}
	if res, err := r.phone.Call("/phone/pair", ojson.New("device", "Test HP")); err != nil || !ojson.True(res, "ok") {
		t.Fatal("pair", err)
	}
	return r
}

func (r *rig) advance(d time.Duration) { r.mu.Lock(); r.clock = r.clock.Add(d); r.mu.Unlock() }

// hook posts one event and returns the hook body, async.
func (r *rig) hook(path, body string) <-chan string {
	out := make(chan string, 1)
	go func() {
		req, _ := http.NewRequest("POST", r.hookAt+path, strings.NewReader(body))
		req.Header.Set(TokenHeader, token)
		req.Header.Set("Content-Type", "application/json")
		resp, err := http.DefaultClient.Do(req)
		if err != nil {
			out <- "ERR " + err.Error()
			return
		}
		b, _ := io.ReadAll(resp.Body)
		resp.Body.Close()
		if resp.StatusCode != 200 {
			out <- "HTTP " + strconv.Itoa(resp.StatusCode)
			return
		}
		out <- string(b)
	}()
	return out
}

// poll long-polls until pick finds something in the state.
func (r *rig) poll(pick func(s *ojson.Object) any) any {
	deadline := time.Now().Add(5 * time.Second)
	for time.Now().Before(deadline) {
		res, err := r.phone.Call("/phone/events", ojson.New("since", r.since))
		if err != nil {
			r.t.Fatal(err)
		}
		r.since = int(ojson.Num(res, "v", -1))
		if v := pick(ojson.Obj(res, "s")); v != nil {
			return v
		}
	}
	r.t.Fatal("phone never saw it")
	return nil
}

func firstApproval(s *ojson.Object) any {
	if a := ojson.Arr(s, "approvals"); len(a) > 0 {
		return a[0]
	}
	return nil
}

func (r *rig) decide(body *ojson.Object) {
	if res, err := r.phone.Call("/phone/decide", body); err != nil || !ojson.True(res, "ok") {
		r.t.Fatal("decide", err)
	}
}

func wait(t *testing.T, c <-chan string) string {
	select {
	case s := <-c:
		return s
	case <-time.After(5 * time.Second):
		t.Fatal("hook never answered")
		return ""
	}
}

const bashPerm = `{"hook_event_name":"PermissionRequest","session_id":"s1","cwd":"/home/u/proj","tool_name":"Bash","tool_input":{"command":"npm test","description":"Run tests"}}`

func TestE2EPermissionAllowDeny(t *testing.T) {
	r := newRig(t, 30)
	h := r.hook("/hook", bashPerm)
	a := r.poll(firstApproval).(*ojson.Object)
	if ojson.Str(a, "kind") != "permission" || ojson.Str(a, "tool") != "Bash" || ojson.Str(a, "project") != "proj" || ojson.Str(a, "agent") != "Claude" ||
		ojson.Str(a, "key") != "npm test" || ojson.Str(a, "note") != "Run tests" || ojson.Str(a, "similar") != "Bash: npm test …" || ojson.True(a, "cut") {
		t.Fatalf("approval %s", ojson.String(a))
	}
	r.decide(ojson.New("id", ojson.Num(a, "id", 0), "decision", "allow"))
	if got := wait(t, h); got != `{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":"allow"}}}` {
		t.Fatal(got)
	}
	// Codex through the relay command path, denied
	h = r.hook("/hook/codex", strings.Replace(bashPerm, `"s1"`, `"c1"`, 1))
	a = r.poll(firstApproval).(*ojson.Object)
	if ojson.Str(a, "agent") != "Codex" {
		t.Fatal("codex label")
	}
	r.decide(ojson.New("id", ojson.Num(a, "id", 0), "decision", "deny"))
	if got := wait(t, h); got != `{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":"deny","message":"Ditolak dari HP."}}}` {
		t.Fatal(got)
	}
	// Terminal from the phone: empty body
	h = r.hook("/hook", bashPerm)
	a = r.poll(firstApproval).(*ojson.Object)
	r.decide(ojson.New("id", ojson.Num(a, "id", 0), "terminal", true))
	if got := wait(t, h); got != "" {
		t.Fatal("terminal:", got)
	}
}

func TestE2ESimilarAndAlways(t *testing.T) {
	r := newRig(t, 30)
	h := r.hook("/hook", bashPerm)
	a := r.poll(firstApproval).(*ojson.Object)
	r.decide(ojson.New("id", ojson.Num(a, "id", 0), "decision", "allow", "similar", true))
	if got := wait(t, h); !strings.Contains(got, `"allow"`) {
		t.Fatal(got)
	}
	// Similar request: allowed without the phone
	same := strings.Replace(bashPerm, `"npm test"`, `"npm test -- --coverage"`, 1)
	if got := wait(t, r.hook("/hook", same)); !strings.Contains(got, `"allow"`) {
		t.Fatal("similar not auto-allowed:", got)
	}
	r.poll(func(s *ojson.Object) any {
		for _, x := range ojson.Arr(s, "sessions") {
			if len(ojson.Arr(x, "similar")) > 0 {
				return x
			}
		}
		return nil
	})
	// Ten minutes later it asks again
	r.advance(11 * time.Minute)
	h = r.hook("/hook", same)
	a = r.poll(firstApproval).(*ojson.Object)
	// "always" (agent-bridge extension): exact same request passes from now on
	r.decide(ojson.New("id", ojson.Num(a, "id", 0), "decision", "always"))
	wait(t, h)
	if got := wait(t, r.hook("/hook", same)); !strings.Contains(got, `"allow"`) {
		t.Fatal("always not remembered:", got)
	}
	// Risky never auto-allowed, never similar
	risky := `{"hook_event_name":"PermissionRequest","session_id":"s1","tool_name":"Bash","tool_input":{"command":"rm -rf build"}}`
	h = r.hook("/hook", risky)
	a = r.poll(firstApproval).(*ojson.Object)
	if ojson.Str(a, "risk") != "hapus massal" || a.Has("similar") {
		t.Fatal(ojson.String(a))
	}
	r.decide(ojson.New("id", ojson.Num(a, "id", 0), "decision", "deny"))
	wait(t, h)
}

func TestE2EQuestion(t *testing.T) {
	r := newRig(t, 30)
	pre := `{"hook_event_name":"PreToolUse","session_id":"s2","cwd":"/p/app","tool_name":"AskUserQuestion","tool_input":` + askInput + `}`
	h := r.hook("/hook", pre)
	a := r.poll(firstApproval).(*ojson.Object)
	qs := ojson.Arr(a, "questions")
	if ojson.Str(a, "kind") != "question" || len(qs) != 2 || !ojson.True(qs[0], "multiSelect") || !ojson.True(a, "cut") || ojson.Str(a, "note") != "2 pertanyaan" {
		t.Fatalf("question %s", ojson.String(a))
	}
	// Old phone "allow" on a question: back to the terminal, never empty answers
	r.decide(ojson.New("id", ojson.Num(a, "id", 0), "decision", "allow"))
	if got := wait(t, h); got != "" {
		t.Fatal("old allow:", got)
	}
	// PermissionRequest for the same ask: settled at PreToolUse (terminal), answered at once
	perm := strings.Replace(pre, "PreToolUse", "PermissionRequest", 1)
	if got := wait(t, r.hook("/hook", perm)); got != "" {
		t.Fatal("settled:", got)
	}
	// Ask again, answer properly
	h = r.hook("/hook", pre)
	a = r.poll(firstApproval).(*ojson.Object)
	r.decide(ojson.New("id", ojson.Num(a, "id", 0), "answers", ojson.New("Bahasa?", "C#, TypeScript", "OS?", "Linux")))
	want := `{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"allow","updatedInput":` + askInput[:len(askInput)-1] + `,"answers":{"Bahasa?":"C#, TypeScript","OS?":"Linux"}}}}`
	if got := wait(t, h); got != want {
		t.Fatalf("answers:\n%s\n%s", got, want)
	}
	// Its PermissionRequest gets the same answers, PermissionRequest shape
	got := wait(t, r.hook("/hook", perm))
	if !strings.HasPrefix(got, `{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":"allow","updatedInput":`) || !strings.Contains(got, `"answers":{"Bahasa?":"C#, TypeScript","OS?":"Linux"}`) {
		t.Fatal(got)
	}
}

func TestE2EPlan(t *testing.T) {
	r := newRig(t, 30)
	pre := `{"hook_event_name":"PreToolUse","session_id":"s3","tool_name":"ExitPlanMode","tool_input":{"plan":"# Rencana\n1. a\n2. b"}}`
	h := r.hook("/hook", pre)
	a := r.poll(firstApproval).(*ojson.Object)
	if ojson.Str(a, "kind") != "plan" || ojson.Str(a, "plan") != "# Rencana\n1. a\n2. b" || ojson.True(a, "planCut") {
		t.Fatal(ojson.String(a))
	}
	r.decide(ojson.New("id", ojson.Num(a, "id", 0), "approve", false, "feedback", "tambah tes\nlagi"))
	if got := wait(t, h); got != `{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"Rencana belum disetujui. Masukan: tambah tes\nlagi"}}` {
		t.Fatal(got)
	}
	h = r.hook("/hook", strings.Replace(pre, "1. a", "1. a2", 1))
	a = r.poll(firstApproval).(*ojson.Object)
	r.decide(ojson.New("id", ojson.Num(a, "id", 0), "approve", true))
	if got := wait(t, h); got != `{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"allow","updatedInput":{"plan":"# Rencana\n1. a2\n2. b"}}}` {
		t.Fatal(got)
	}
}

func TestE2ETimeoutAndAuth(t *testing.T) {
	r := newRig(t, 1)
	start := time.Now()
	if got := wait(t, r.hook("/hook", bashPerm)); got != "" {
		t.Fatal("timeout must give empty body:", got)
	}
	if time.Since(start) < 900*time.Millisecond {
		t.Fatal("did not wait")
	}
	// Card gone from the phone after the timeout
	r.poll(func(s *ojson.Object) any {
		if len(ojson.Arr(s, "approvals")) == 0 {
			return true
		}
		return nil
	})
	// Wrong token
	req, _ := http.NewRequest("POST", r.hookAt+"/hook", strings.NewReader(bashPerm))
	req.Header.Set(TokenHeader, "nope")
	resp, _ := http.DefaultClient.Do(req)
	if resp.StatusCode != 403 {
		t.Fatal("token")
	}
	// Non-holding events answer at once with an empty body
	if got := wait(t, r.hook("/hook", `{"hook_event_name":"PreToolUse","session_id":"s9","tool_name":"Bash","tool_input":{"command":"ls"}}`)); got != "" {
		t.Fatal(got)
	}
}

func TestE2EStopReply(t *testing.T) {
	r := newRig(t, 30)
	r.hub.ReplyOn.Store(true)
	r.mgr.ReplyOn = func() bool { return true }
	// The phone must look online: one poll
	r.phone.Call("/phone/events", ojson.New("since", -2))
	wait(t, r.hook("/hook", `{"hook_event_name":"UserPromptSubmit","session_id":"s4","cwd":"/p/web"}`))
	r.advance(45 * time.Second)
	h := r.hook("/hook", `{"hook_event_name":"Stop","session_id":"s4","stop_hook_active":false,"last_assistant_message":"Selesai, tes hijau."}`)
	d := r.poll(func(s *ojson.Object) any {
		if f := ojson.Arr(s, "finished"); len(f) > 0 && ojson.True(f[0], "hold") {
			return f[0]
		}
		return nil
	}).(*ojson.Object)
	if ojson.Str(d, "summary") != "Selesai, tes hijau." || ojson.Str(d, "project") != "web" || ojson.Num(d, "secs", 0) < 45 || ojson.Num(d, "until", 0) == 0 {
		t.Fatal(ojson.String(d))
	}
	r.decide(ojson.New("done", ojson.Num(d, "id", 0), "reply", "Sekarang deploy ke staging"))
	if got := wait(t, h); got != `{"decision":"block","reason":"Sekarang deploy ke staging"}` {
		t.Fatal(got)
	}
	// Chained turn: a quick second Stop is held again (conversation from the phone); dismiss lets it stop
	r.advance(5 * time.Second)
	h = r.hook("/hook", `{"hook_event_name":"Stop","session_id":"s4","stop_hook_active":true,"last_assistant_message":"Sudah."}`)
	d = r.poll(func(s *ojson.Object) any {
		if f := ojson.Arr(s, "finished"); len(f) > 0 && ojson.True(f[0], "hold") {
			return f[0]
		}
		return nil
	}).(*ojson.Object)
	r.decide(ojson.New("done", ojson.Num(d, "id", 0), "dismiss", true))
	if got := wait(t, h); got != "" {
		t.Fatal(got)
	}
	// A short turn typed at the terminal is not held
	wait(t, r.hook("/hook", `{"hook_event_name":"UserPromptSubmit","session_id":"s4"}`))
	r.advance(3 * time.Second)
	if got := wait(t, r.hook("/hook", `{"hook_event_name":"Stop","session_id":"s4","stop_hook_active":false}`)); got != "" {
		t.Fatal(got)
	}
}
