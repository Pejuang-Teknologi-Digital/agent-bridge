package core

import (
	"strings"
	"testing"
	"time"

	"agentbridge/internal/ojson"
)

// session finds a session in the phone state by project.
func session(project string) func(s *ojson.Object) any {
	return func(s *ojson.Object) any {
		for _, x := range ojson.Arr(s, "sessions") {
			if ojson.Str(x, "project") == project {
				return x
			}
		}
		return nil
	}
}

// queued: the items still waiting (protocol 5 keeps sent ones listed with state "sent").
func queued(x any) []any {
	out := []any{}
	for _, q := range ojson.Arr(x, "queue") {
		if ojson.Str(q, "state") != "sent" {
			out = append(out, q)
		}
	}
	return out
}

func queueLen(project string, n int) func(s *ojson.Object) any {
	return func(s *ojson.Object) any {
		if x, ok := session(project)(s).(*ojson.Object); ok && len(queued(x)) == n {
			return x
		}
		return nil
	}
}

func TestE2ECommandQueue(t *testing.T) {
	r := newRig(t, 30)
	wait(t, r.hook("/hook", `{"hook_event_name":"UserPromptSubmit","session_id":"q1","cwd":"/p/api"}`))
	s := r.poll(session("api")).(*ojson.Object)
	if ojson.Str(s, "state") != "working" || !ojson.True(s, "commands") || ojson.Str(s, "agent") != "Claude" || ojson.Num(s, "id", 0) == 0 {
		t.Fatal(ojson.String(s))
	}
	sid := ojson.Num(s, "id", 0)
	// While it works: queued
	r.decide(ojson.New("queue", ojson.New("session", sid, "text", "jalankan lint")))
	r.decide(ojson.New("queue", ojson.New("session", sid, "text", "lalu commit")))
	s = r.poll(queueLen("api", 2)).(*ojson.Object)
	first := queued(s)[0]
	if ojson.Str(first, "text") != "jalankan lint" || ojson.Num(first, "at", 0) == 0 {
		t.Fatal(ojson.String(s))
	}
	// Cancel the first; the second goes out at the next Stop, reply-hold off
	r.decide(ojson.New("queue_cancel", ojson.Num(first, "id", 0)))
	r.poll(queueLen("api", 1))
	if got := wait(t, r.hook("/hook", `{"hook_event_name":"Stop","session_id":"q1","stop_hook_active":false}`)); got != `{"decision":"block","reason":"lalu commit"}` {
		t.Fatal(got)
	}
	s = r.poll(queueLen("api", 0)).(*ojson.Object)
	if ojson.Str(s, "state") != "working" || ojson.Str(s, "activity") != "Perintah dari HP" {
		t.Fatal(ojson.String(s))
	}
	// Empty queue with stop_hook_active: plain stop, never a loop
	if got := wait(t, r.hook("/hook", `{"hook_event_name":"Stop","session_id":"q1","stop_hook_active":true}`)); got != "" {
		t.Fatal(got)
	}
	// Queued while stop_hook_active is true: still delivered (an explicit command)
	r.decide(ojson.New("queue", ojson.New("session", sid, "text", "tes ulang")))
	r.poll(queueLen("api", 1))
	if got := wait(t, r.hook("/hook", `{"hook_event_name":"Stop","session_id":"q1","stop_hook_active":true}`)); !strings.Contains(got, "tes ulang") {
		t.Fatal(got)
	}
	// At most five; long text capped at 4000
	for i := 0; i < 7; i++ {
		r.decide(ojson.New("queue", ojson.New("session", sid, "text", strings.Repeat("x", 5000))))
	}
	s = r.poll(queueLen("api", 5)).(*ojson.Object)
	if len(ojson.Str(queued(s)[0], "text")) != ReplyMax {
		t.Fatal("cap")
	}
	// Expired after 30 minutes
	r.advance(31 * time.Minute)
	if got := wait(t, r.hook("/hook", `{"hook_event_name":"Stop","session_id":"q1"}`)); got != "" {
		t.Fatal("expired item delivered:", got)
	}
}

func TestE2EQueueIntoHold(t *testing.T) {
	r := newRig(t, 30)
	r.hub.ReplyOn.Store(true)
	r.mgr.ReplyOn = func() bool { return true }
	r.phone.Call("/phone/events", ojson.New("since", -2))
	wait(t, r.hook("/hook", `{"hook_event_name":"UserPromptSubmit","session_id":"q2","cwd":"/p/app"}`))
	r.advance(40 * time.Second)
	h := r.hook("/hook", `{"hook_event_name":"Stop","session_id":"q2","stop_hook_active":false}`)
	s := r.poll(func(st *ojson.Object) any {
		if f := ojson.Arr(st, "finished"); len(f) > 0 && ojson.True(f[0], "hold") {
			return session("app")(st)
		}
		return nil
	}).(*ojson.Object)
	// Idle at a held Stop: delivered at once
	r.decide(ojson.New("queue", ojson.New("session", ojson.Num(s, "id", 0), "text", "buat README")))
	if got := wait(t, h); got != `{"decision":"block","reason":"buat README"}` {
		t.Fatal(got)
	}
}

func TestQueueOffAndOtherAgents(t *testing.T) {
	r := newRig(t, 30)
	wait(t, r.hook("/hook/codex", `{"hook_event_name":"UserPromptSubmit","session_id":"c9","cwd":"/p/cx"}`))
	s := r.poll(session("cx")).(*ojson.Object)
	if ojson.True(s, "commands") {
		t.Fatal("codex cannot take commands")
	}
	r.decide(ojson.New("queue", ojson.New("session", ojson.Num(s, "id", 0), "text", "x")))
	if r.mgr.TakeQueued("c9") != "" {
		t.Fatal("codex queued")
	}
	r.mgr.QueueOn = func() bool { return false }
	wait(t, r.hook("/hook", `{"hook_event_name":"UserPromptSubmit","session_id":"q3","cwd":"/p/off"}`))
	s = r.poll(session("off")).(*ojson.Object)
	r.decide(ojson.New("queue", ojson.New("session", ojson.Num(s, "id", 0), "text", "x")))
	if got := wait(t, r.hook("/hook", `{"hook_event_name":"Stop","session_id":"q3"}`)); got != "" {
		t.Fatal(got)
	}
}

func TestE2EQueueMidTurn(t *testing.T) {
	r := newRig(t, 30)
	tool := `,"tool_name":"Bash","tool_input":{"command":"ls"}`
	wait(t, r.hook("/hook", `{"hook_event_name":"UserPromptSubmit","session_id":"m1","cwd":"/p/mid"}`))
	s := r.poll(session("mid")).(*ojson.Object)
	sid := ojson.Num(s, "id", 0)
	if got := wait(t, r.hook("/hook", `{"hook_event_name":"PostToolUse","session_id":"m1"`+tool+`}`)); got != "" {
		t.Fatal("no queue, post tool answered:", got)
	}
	r.decide(ojson.New("queue", ojson.New("session", sid, "text", "cek juga README")))
	r.decide(ojson.New("queue", ojson.New("session", sid, "text", "lalu jalankan tes")))
	r.poll(queueLen("mid", 2))
	got := wait(t, r.hook("/hook", `{"hook_event_name":"PostToolUse","session_id":"m1"`+tool+`}`))
	hso := ojson.Obj(ojson.ParseObject([]byte(got)), "hookSpecificOutput")
	if ojson.Str(hso, "hookEventName") != "PostToolUse" || ojson.Str(hso, "additionalContext") != MidTurnLead+"cek juga README\n\nlalu jalankan tes" {
		t.Fatal(got)
	}
	// Both marked sent at once; nothing left for the next step or the Stop
	s = r.poll(queueLen("mid", 0)).(*ojson.Object)
	sent := 0
	for _, q := range ojson.Arr(s, "queue") {
		if ojson.Str(q, "state") == "sent" {
			sent++
		}
	}
	if sent != 2 {
		t.Fatal(ojson.String(s))
	}
	if got := wait(t, r.hook("/hook", `{"hook_event_name":"PostToolUse","session_id":"m1"`+tool+`}`)); got != "" {
		t.Fatal("delivered twice:", got)
	}
	if got := wait(t, r.hook("/hook", `{"hook_event_name":"Stop","session_id":"m1"}`)); got != "" {
		t.Fatal("stop blocked after mid-turn delivery:", got)
	}
	// Codex: PostToolUse untouched
	wait(t, r.hook("/hook/codex", `{"hook_event_name":"UserPromptSubmit","session_id":"c7","cwd":"/p/cx7"}`))
	if got := wait(t, r.hook("/hook/codex", `{"hook_event_name":"PostToolUse","session_id":"c7"`+tool+`}`)); got != "" {
		t.Fatal("codex post tool:", got)
	}
}
