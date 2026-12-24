package core

import (
	"math"
	"sort"
	"time"

	"agentbridge/internal/ojson"
)

// Usage from the Claude Code statusLine ("agent-bridge --ab-statusline", hook event "Usage"):
// per session model, context window and cost; account plan quota (protocol 6).

const usageMax = 64

// SessionUsage is the last statusLine numbers of one session; -1 / "" = unknown.
type SessionUsage struct {
	Model            string
	CtxUsed, CtxSize int64
	CtxPct           int
	Cost             float64
	HasCost          bool
	At               time.Time
}

// QuotaWindow is one plan window; ResetsAt zero = unknown.
type QuotaWindow struct {
	Pct      int       `json:"pct"`
	ResetsAt time.Time `json:"-"`
	Reset    int64     `json:"resetsAt,omitempty"`
}

// Quota: five_hour / seven_day; nil window = unknown.
type Quota struct {
	FiveHour, SevenDay *QuotaWindow
	At                 time.Time
}

// AgentLink is one agent kind on this PC for the phone (protocol 6 "agents").
type AgentLink struct {
	Kind   string `json:"kind"`
	Linked bool   `json:"linked"`
}

func int64Of(o *ojson.Object, key string) (int64, bool) {
	v, ok := o.Get(key)
	if !ok || v == nil {
		return 0, false
	}
	if _, s := v.(string); s {
		return 0, false
	}
	f := ojson.Num(o, key, math.NaN())
	if math.IsNaN(f) || math.IsInf(f, 0) {
		return 0, false
	}
	return int64(math.Round(f)), true
}

func quotaWindow(o *ojson.Object) *QuotaWindow {
	p, ok := int64Of(o, "pct")
	if o == nil || !ok {
		return nil
	}
	w := &QuotaWindow{Pct: int(max(0, min(100, p)))}
	if at, ok := int64Of(o, "resetsAt"); ok && at > 0 {
		w.ResetsAt = time.UnixMilli(at)
	}
	return w
}

// onUsage (under mu): true when something the phone shows changed.
func (m *Manager) onUsage(ev *HookEvent) bool {
	if ev.Agent != "claude" {
		return false
	}
	now := m.now()
	changed := false
	if ev.SessionID != "" {
		u := SessionUsage{Model: textOf(ojson.Str(ev.Data, "model"), 40), CtxUsed: -1, CtxSize: -1, CtxPct: -1, At: now}
		if c := ojson.Obj(ev.Data, "ctx"); c != nil {
			if p, ok := int64Of(c, "pct"); ok {
				u.CtxPct = int(max(0, min(100, p)))
				if v, ok := int64Of(c, "used"); ok && v >= 0 {
					u.CtxUsed = v
				}
				if v, ok := int64Of(c, "size"); ok && v > 0 {
					u.CtxSize = v
				}
			}
		}
		if v, ok := ev.Data.Get("cost"); ok && v != nil {
			if _, s := v.(string); !s {
				if c := ojson.Num(ev.Data, "cost", -1); c >= 0 && !math.IsInf(c, 0) {
					u.Cost, u.HasCost = c, true
				}
			}
		}
		old, had := m.usage[ev.SessionID]
		if !had && len(m.usage) >= usageMax {
			oldest := ""
			for id, x := range m.usage {
				if oldest == "" || x.At.Before(m.usage[oldest].At) {
					oldest = id
				}
			}
			delete(m.usage, oldest)
		}
		m.usage[ev.SessionID] = u
		u.At, old.At = time.Time{}, time.Time{}
		changed = !had || old != u
	}
	fh, sd := quotaWindow(ojson.Obj(ev.Data, "five_hour")), quotaWindow(ojson.Obj(ev.Data, "seven_day"))
	if fh != nil || sd != nil {
		q := &Quota{FiveHour: fh, SevenDay: sd, At: now}
		if !sameQuota(m.quota, q) {
			changed = true
		}
		m.quota = q
	}
	return changed
}

func sameWindow(a, b *QuotaWindow) bool {
	if a == nil || b == nil {
		return a == b
	}
	return a.Pct == b.Pct && a.ResetsAt.Equal(b.ResetsAt)
}

func sameQuota(a, b *Quota) bool {
	if a == nil || b == nil {
		return a == b
	}
	return sameWindow(a.FiveHour, b.FiveHour) && sameWindow(a.SevenDay, b.SevenDay)
}

func textOf(s string, n int) string {
	r := []rune(s)
	out := make([]rune, 0, len(r))
	for _, c := range r {
		if c >= 0x20 && c != 0x7f {
			out = append(out, c)
		}
		if len(out) >= n {
			break
		}
	}
	return string(out)
}

// usageFields (under mu): protocol 6 fields of one session.
func (m *Manager) usageFields(id string, o *ojson.Object) {
	u, ok := m.usage[id]
	if !ok {
		return
	}
	if u.Model != "" {
		o.Set("model", u.Model)
	}
	if u.CtxPct >= 0 {
		c := ojson.New()
		if u.CtxUsed >= 0 {
			c.Set("used", u.CtxUsed)
		}
		if u.CtxSize > 0 {
			c.Set("size", u.CtxSize)
		}
		c.Set("pct", u.CtxPct)
		o.Set("ctx", c)
	}
	if u.HasCost {
		o.Set("cost", u.Cost)
	}
}

// liveQuota (under mu): windows still current, nil when none.
func (m *Manager) liveQuota() *Quota {
	q := m.quota
	now := m.now()
	if q == nil || now.Sub(q.At) > 7*24*time.Hour {
		return nil
	}
	live := func(w *QuotaWindow) *QuotaWindow {
		if w == nil || (!w.ResetsAt.IsZero() && !w.ResetsAt.After(now)) {
			return nil
		}
		c := *w
		if !c.ResetsAt.IsZero() {
			c.Reset = c.ResetsAt.UnixMilli()
		}
		return &c
	}
	out := &Quota{FiveHour: live(q.FiveHour), SevenDay: live(q.SevenDay), At: q.At}
	if out.FiveHour == nil && out.SevenDay == nil {
		return nil
	}
	return out
}

func windowJSON(w *QuotaWindow) *ojson.Object {
	o := ojson.New("pct", w.Pct)
	if w.Reset > 0 {
		o.Set("resetsAt", w.Reset)
	}
	return o
}

// quotaJSON (under mu): top-level "quota", nil to omit.
func (m *Manager) quotaJSON() *ojson.Object {
	q := m.liveQuota()
	if q == nil {
		return nil
	}
	o := ojson.New()
	if q.FiveHour != nil {
		o.Set("five_hour", windowJSON(q.FiveHour))
	}
	if q.SevenDay != nil {
		o.Set("seven_day", windowJSON(q.SevenDay))
	}
	return o
}

// SetAgents: agents on this PC for the phone; publishes when changed.
func (m *Manager) SetAgents(list []AgentLink) {
	m.mu.Lock()
	same := len(list) == len(m.agentLinks)
	for i := 0; same && i < len(list); i++ {
		same = list[i] == m.agentLinks[i]
	}
	if same && m.agentsSet {
		m.mu.Unlock()
		return
	}
	m.agentLinks = append([]AgentLink(nil), list...)
	m.agentsSet = true
	m.publish()
	m.mu.Unlock()
	m.changed()
}

// LiveUsage is one live session for the settings page.
type LiveUsage struct {
	Project string `json:"project"`
	Agent   string `json:"agent"`
	State   string `json:"state"`
	Model   string `json:"model,omitempty"`
	CtxPct  int    `json:"ctxPct"`
	CtxUsed int64  `json:"ctxUsed"`
	CtxSize int64  `json:"ctxSize"`
}

// QuotaView is the plan quota for the settings page.
type QuotaView struct {
	FiveHour *QuotaWindow `json:"five_hour,omitempty"`
	SevenDay *QuotaWindow `json:"seven_day,omitempty"`
}

// Usage: live sessions with model/context, and the quota (nil when unknown).
func (m *Manager) Usage() ([]LiveUsage, *QuotaView) {
	m.mu.Lock()
	defer m.mu.Unlock()
	list := []LiveUsage{}
	for id, s := range m.sessions {
		if s.State == Ended {
			continue
		}
		state := s.State.String()
		if s.Idle() {
			state = "idle"
		}
		l := LiveUsage{Project: s.Project, Agent: s.Agent, State: state, CtxPct: -1, CtxUsed: -1, CtxSize: -1}
		if u, ok := m.usage[id]; ok {
			l.Model, l.CtxPct, l.CtxUsed, l.CtxSize = u.Model, u.CtxPct, u.CtxUsed, u.CtxSize
		}
		list = append(list, l)
	}
	sort.Slice(list, func(i, j int) bool { return list[i].Project < list[j].Project })
	var qv *QuotaView
	if q := m.liveQuota(); q != nil {
		qv = &QuotaView{FiveHour: q.FiveHour, SevenDay: q.SevenDay}
	}
	return list, qv
}
