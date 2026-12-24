package core

import (
	"strings"
	"testing"
	"time"

	"agentbridge/internal/ojson"
)

type countPhone struct {
	n    int
	last string
}

func (p *countPhone) Publish(s string) { p.n++; p.last = s }
func (p *countPhone) IsPaired() bool   { return true }
func (p *countPhone) Online() bool     { return true }

func usageEv(body string) *HookEvent {
	d := ojson.ParseObject([]byte(body))
	return &HookEvent{Agent: "claude", Name: ojson.Str(d, "hook_event_name"), SessionID: ojson.Str(d, "session_id"), Data: d}
}

func TestUsageState(t *testing.T) {
	ph := &countPhone{}
	m := NewManager(ph)
	now := time.UnixMilli(1_800_000_000_000)
	m.now = func() time.Time { return now }
	m.OnHook(usageEv(`{"hook_event_name":"UserPromptSubmit","session_id":"s1","cwd":"C:\\p\\web"}`))
	future, past := now.Add(2*time.Hour).UnixMilli(), now.Add(-time.Minute).UnixMilli()
	before := ph.n
	m.OnHook(usageEv(`{"hook_event_name":"Usage","session_id":"s1","model":"Opus 4.7","ctx":{"used":84000,"size":200000,"pct":42},"cost":0.1235,` +
		`"five_hour":{"pct":31,"resetsAt":` + itoa64(future) + `},"seven_day":{"pct":12,"resetsAt":` + itoa64(past) + `}}`))
	if ph.n != before+1 {
		t.Fatal("usage must publish once")
	}
	st := ojson.ParseObject([]byte(ph.last))
	if ojson.Num(st, "pv", 0) != 6 {
		t.Fatal("pv 6")
	}
	s := ojson.Arr(st, "sessions")[0]
	c := ojson.Obj(s, "ctx")
	if ojson.Str(s, "model") != "Opus 4.7" || ojson.Num(c, "used", 0) != 84000 || ojson.Num(c, "size", 0) != 200000 || ojson.Num(c, "pct", 0) != 42 || ojson.Num(s, "cost", 0) != 0.1235 {
		t.Fatal(ojson.String(s))
	}
	if ojson.Str(s, "state") != "working" {
		t.Fatal("usage must not change the session state")
	}
	q := ojson.Obj(st, "quota")
	if ojson.Num(ojson.Obj(q, "five_hour"), "pct", 0) != 31 || int64(ojson.Num(ojson.Obj(q, "five_hour"), "resetsAt", 0)) != future || q.Has("seven_day") {
		t.Fatal("quota (past reset omitted):", ojson.String(q))
	}
	if a := ojson.Arr(st, "agents"); a == nil || len(a) != 0 {
		t.Fatal("agents always present:", ph.last)
	}
	// Same numbers again: no publish
	n := ph.n
	m.OnHook(usageEv(`{"hook_event_name":"Usage","session_id":"s1","model":"Opus 4.7","ctx":{"used":84000,"size":200000,"pct":42},"cost":0.1235,` +
		`"five_hour":{"pct":31,"resetsAt":` + itoa64(future) + `},"seven_day":{"pct":12,"resetsAt":` + itoa64(past) + `}}`))
	if ph.n != n {
		t.Fatal("unchanged usage must not publish")
	}
	// No windows: quota kept; unknown session: no session made
	m.OnHook(usageEv(`{"hook_event_name":"Usage","session_id":"other","model":"Haiku"}`))
	st = ojson.ParseObject([]byte(m.StateJSON()))
	if len(ojson.Arr(st, "sessions")) != 1 || !st.Has("quota") {
		t.Fatal(m.StateJSON())
	}
	// Agents setter: published when changed only
	n = ph.n
	m.SetAgents([]AgentLink{{"claude", true}, {"codex", false}, {"wsl:Ubuntu", true}})
	m.SetAgents([]AgentLink{{"claude", true}, {"codex", false}, {"wsl:Ubuntu", true}})
	if ph.n != n+1 || !strings.Contains(ph.last, `"agents":[{"kind":"claude","linked":true},{"kind":"codex","linked":false},{"kind":"wsl:Ubuntu","linked":true}]`) {
		t.Fatal(ph.n-n, ph.last)
	}
	// A week later the quota is gone; old session without usage has no model
	now = now.Add(8 * 24 * time.Hour)
	if st = ojson.ParseObject([]byte(m.StateJSON())); st.Has("quota") {
		t.Fatal("stale quota")
	}
	live, qv := m.Usage()
	if len(live) != 1 || live[0].Model != "Opus 4.7" || live[0].CtxPct != 42 || qv != nil {
		t.Fatalf("%+v %+v", live, qv)
	}
	// Cap on stored sessions
	for i := 0; i < 100; i++ {
		m.OnHook(usageEv(`{"hook_event_name":"Usage","session_id":"x` + itoa64(int64(i)) + `","model":"m"}`))
	}
	if len(m.usage) > usageMax {
		t.Fatal(len(m.usage))
	}
}

func itoa64(n int64) string { return strings.TrimSpace(ojson.String(n)) }
