package core

import (
	"sort"
	"strings"
	"sync"
	"time"

	"agentbridge/internal/agents"
	"agentbridge/internal/ojson"
	"agentbridge/internal/textfmt"
)

// Phone is what the manager needs from the phone link.
type Phone interface {
	Publish(state string)
	IsPaired() bool
	Online() bool
}

// Done is a finished agent turn shown on the phone (Tepi's AgentDone).
type DoneTurn struct {
	ID                                 int
	SessionID, Agent, Project, Summary string
	Seconds                            int
	Failed                             bool
	At                                 time.Time
	// Stop hook waiting for a reply; nil when it stopped
	Hold *StopHold
}

func (d *DoneTurn) Holding() bool { return d.Hold != nil && !d.Hold.Closed() }

// Manager is the agent state machine: Tepi's island logic minus the island.
// Everything runs under mu; hub goroutines call in and wait on the approval channel.
type Manager struct {
	mu        sync.Mutex
	sessions  map[string]*Session
	approvals []*Approval
	finished  []*DoneTurn
	doneIDs   int
	phone     Phone
	// Stop-hook reply from the phone is enabled (agent.reply)
	ReplyOn func() bool
	// Command queue from the phone is enabled
	QueueOn func() bool
	// Phone chat page (protocol 5) is enabled; nil = on
	ChatOn func() bool
	// Changed fires after state changes (tray refresh); outside the lock
	Changed func()
	now     func() time.Time

	// sessions.json path; "" = nothing stored
	StorePath string
	// Claude profile folders (~/.claude, ~/.claude-*) for discovery
	Profiles  func() []string
	ended     map[string]time.Time
	saveTimer *time.Timer
	saveMu    sync.Mutex
	stored    string
	// Protocol 6: statusLine usage by session id, plan quota, agents on this PC
	usage      map[string]SessionUsage
	quota      *Quota
	agentLinks []AgentLink
	agentsSet  bool
}

func NewManager(p Phone) *Manager {
	return &Manager{sessions: map[string]*Session{}, phone: p, ReplyOn: func() bool { return false }, QueueOn: func() bool { return true }, now: time.Now,
		Profiles: func() []string { return nil }, ended: map[string]time.Time{}, usage: map[string]SessionUsage{}}
}

// Attach wires a hub to this manager.
func (m *Manager) Attach(h *Hub) {
	h.OnEvent = m.OnHook
	h.OnExpired = m.DropApproval
	h.OnHoldEnded = m.HoldOver
	h.TakeQueued = m.TakeQueued
	h.TakeAllQueued = m.TakeAllQueued
}

func (m *Manager) changed() {
	if m.Changed != nil {
		go m.Changed()
	}
}

// Counts for the tray: waiting approvals, live sessions.
func (m *Manager) Counts() (pending, live int) {
	m.mu.Lock()
	defer m.mu.Unlock()
	for _, s := range m.sessions {
		if s.State != Ended {
			live++
		}
	}
	return len(m.approvals), live
}

func (m *Manager) sessionFor(ev *HookEvent) *Session {
	s, ok := m.sessions[ev.SessionID]
	if !ok {
		s = newSession(ev.SessionID)
		m.sessions[ev.SessionID] = s
	}
	if cwd := ojson.Str(ev.Data, "cwd"); cwd != "" {
		s.Cwd = cwd
		if name := LastPart(cwd); name != "" {
			s.Project = name
		} else {
			s.Project = cwd
		}
	}
	if t := ojson.Str(ev.Data, "transcript_path"); LocalTranscript(t) {
		s.Transcript = t
	}
	// A hook: live again
	s.Dormant = false
	s.Agent = ev.Agent
	s.Last = m.now()
	return s
}

// OnHook handles one hook event (hub goroutine).
func (m *Manager) OnHook(ev *HookEvent) {
	// statusLine numbers: never a session state change; published only when they moved
	if ev.Name == "Usage" {
		m.mu.Lock()
		changed := m.onUsage(ev)
		if changed {
			m.publish()
		}
		m.mu.Unlock()
		if changed {
			m.changed()
		}
		return
	}
	m.mu.Lock()
	func() {
		defer func() {
			if r := recover(); r != nil {
				if ev.Hold != nil {
					ev.Hold.Answer("")
				}
				if ev.Approval != nil {
					ev.Approval.Answer("", nil, "")
					m.removeApproval(ev.Approval)
				}
			}
		}()
		m.onHookCore(ev)
	}()
	m.publish()
	m.mu.Unlock()
	m.changed()
}

func (m *Manager) onHookCore(ev *HookEvent) {
	if (ev.Agent != "claude" && !agents.Normalize(ev.Agent, &ev.Name, &ev.SessionID, ev.Data)) || ev.SessionID == "" {
		if ev.Approval != nil {
			ev.Approval.Answer("", nil, "")
		}
		if ev.Hold != nil {
			ev.Hold.Answer("")
		}
		return
	}
	s := m.sessionFor(ev)
	input := ojson.Obj(ev.Data, "tool_input")
	tool := ojson.Str(ev.Data, "tool_name")
	now := m.now()
	switch ev.Name {
	case "SessionStart":
		s.State = Ready
		s.Activity = "Siap"
	case "UserPromptSubmit":
		m.settleApprovals(s.ID, "", "", false)
		// Typed at the terminal: no phone conversation now
		s.PhoneChain = false
		s.State = Working
		s.TurnStarted = now
		s.Tool = ""
		s.Activity = "Berpikir"
		s.Failed = false
		s.TurnFiles = map[string]bool{}
		s.TurnCommands, s.TurnFailed = 0, 0
	case "PreToolUse":
		s.State = Working
		s.Tool = tool
		s.Activity = Describe(tool, input)
		// Codex has no PostToolUse hook
		if agents.TallyPre(ev.Agent) {
			tally(s, tool, input)
		}
		// Question or plan held at PreToolUse
		if ev.Approval != nil {
			m.takeApproval(ev, s, tool, input)
		}
	case "PostToolUse", "PostToolUseFailure":
		if ev.Name == "PostToolUse" {
			tally(s, tool, input)
		} else if tool == "Bash" || tool == "PowerShell" {
			s.TurnFailed++
		}
		m.settleApprovals(s.ID, tool, Describe(tool, input), true)
		if s.State == Waiting {
			s.State = Working
			s.Activity = Describe(tool, input)
		}
	case "PermissionRequest":
		if ev.Approval != nil {
			m.takeApproval(ev, s, tool, input)
		}
	case "Notification":
		if ojson.Str(ev.Data, "notification_type") == "permission_prompt" && !m.hasApproval(s.ID) {
			s.State = Waiting
			s.Activity = "Menunggu izin di terminal"
		}
	case "Stop", "StopFailure":
		m.settleApprovals(s.ID, "", "", false)
		s.LastMessage = textfmt.OneLine(ojson.Str(ev.Data, "last_assistant_message"), 600)
		// A queued phone command was handed back at this Stop: the agent keeps going
		if ev.Delivered != "" {
			m.continueFromPhone(s, "Perintah dari HP")
			break
		}
		s.State = Done
		s.Failed = ev.Name == "StopFailure"
		m.agentFinished(ev, s)
	case "SessionEnd":
		m.settleApprovals(s.ID, "", "", false)
		m.releaseHolds(s.ID)
		s.Similar = map[string]time.Time{}
		s.Queue = nil
		s.State = Ended
		// Not stored, and never found again on disk
		m.ended[s.ID] = now
	}
	// Any hold or approval nobody took goes back to the agent
	if ev.Approval != nil && !m.isPending(ev.Approval) && !ev.Approval.Closed() {
		ev.Approval.Answer("", nil, "")
	}
	if ev.Hold != nil && !m.isHeld(ev.Hold) {
		ev.Hold.Answer("")
	}
}

func (m *Manager) isPending(a *Approval) bool {
	for _, x := range m.approvals {
		if x == a {
			return true
		}
	}
	return false
}

func (m *Manager) isHeld(h *StopHold) bool {
	for _, d := range m.finished {
		if d.Hold == h {
			return true
		}
	}
	return false
}

func tally(s *Session, tool string, input *ojson.Object) {
	switch tool {
	case "Bash", "PowerShell":
		s.Commands++
		s.TurnCommands++
	case "Edit", "Write", "MultiEdit", "NotebookEdit":
		f := ojson.Str(input, "file_path")
		if f == "" {
			f = ojson.Str(input, "notebook_path")
		}
		if f != "" {
			s.Files[strings.ToLower(f)] = true
			s.TurnFiles[strings.ToLower(f)] = true
		}
	}
}

func (m *Manager) takeApproval(ev *HookEvent, s *Session, tool string, input *ojson.Object) {
	a := ev.Approval
	a.Agent = agents.Tag(ev.Agent)
	a.Project = s.Project
	a.Profile = s.Profile
	a.Tool = tool
	if a.Rich() {
		fillAsk(a)
	} else {
		fillApproval(a, tool, input)
	}
	a.Key = Describe(tool, input)
	// Questions and plans are never trusted ahead
	if !a.Rich() && !a.Truncated && a.Risk == "" && (s.Trusted[a.Trust] || SimilarLive(s.Similar, a.Similar, m.now())) {
		a.Answer("allow", nil, "")
		s.State = Working
		s.Tool = tool
		s.Activity = a.Key
		return
	}
	m.approvals = append(m.approvals, a)
	s.State = Waiting
	s.Tool = tool
	s.Activity = a.Key
}

// fillAsk: questions get a summary for old phones; plans the plan to read.
func fillAsk(a *Approval) {
	a.Flags = nil
	a.Risk = ""
	if a.Kind == "question" {
		n := len(a.Questions)
		a.Note = ""
		if n > 1 {
			a.Note = itoa(n) + " pertanyaan"
		}
		a.Detail = textfmt.Visible(Summary(a))
		a.Truncated = false
		a.Line = textfmt.OneLine(a.Questions[0].Question, 300)
		return
	}
	plan := strings.TrimSpace(a.Plan)
	a.Note = itoa(lineCount(plan)) + " baris"
	a.Truncated = len(plan) > planMax
	if a.Truncated {
		a.Detail = textfmt.Visible(truncBytes(plan, planMax) + "…")
	} else {
		a.Detail = textfmt.Visible(plan)
	}
	a.Line = textfmt.OneLine(strings.TrimLeft(strings.Split(plan, "\n")[0], "# "), 300)
}

// fillApproval: shown text, flags, and the "Always" key.
func fillApproval(a *Approval, tool string, input *ojson.Object) {
	a.Note = textfmt.Visible(textfmt.OneLine(ojson.Str(input, "description"), 160))
	if a.Note == "" {
		a.Note = changeSummary(tool, input)
	}
	a.Trust = sha(tool + "\n" + ojson.Canonical(input))
	a.Similar = SimilarPattern(tool, input)
	a.Risk = RiskOf(tool, input)
	a.Flags = nil
	if input != nil && (tool == "Bash" || tool == "PowerShell") {
		for _, k := range input.Keys() {
			if k == "command" || k == "description" {
				continue
			}
			v, _ := input.Get(k)
			text := ojson.Text(v)
			switch k {
			case "run_in_background":
				if text == "True" {
					a.Flags = append(a.Flags, "jalan di latar")
				}
			case "dangerouslyDisableSandbox":
				if text == "True" {
					a.Flags = append(a.Flags, "tanpa sandbox")
				}
			case "timeout":
				a.Flags = append(a.Flags, "batas "+duration(time.Duration(ojson.Num(input, "timeout", 0))*time.Millisecond))
			default:
				a.Flags = append(a.Flags, k+": "+textfmt.Visible(textfmt.OneLine(text, 40)))
			}
		}
	}
	d := detail(tool, input)
	// Long plain text: the terminal shows it whole
	a.Truncated = textfmt.Len(d) > detailMax && !hasDiff(tool)
	if a.Truncated {
		a.Detail = textfmt.Visible(cutRunes(d, detailMax) + "…")
	} else {
		a.Detail = textfmt.Visible(d)
	}
	a.Line = phoneLine(tool, input, a.Detail)
}

func (m *Manager) hasApproval(session string) bool {
	for _, a := range m.approvals {
		if a.SessionID == session {
			return true
		}
	}
	return false
}

func (m *Manager) removeApproval(a *Approval) {
	for i, x := range m.approvals {
		if x == a {
			m.approvals = append(m.approvals[:i:i], m.approvals[i+1:]...)
			return
		}
	}
}

// settleApprovals: a later event means it was answered in the terminal.
func (m *Manager) settleApprovals(session, tool, described string, match bool) {
	kept := m.approvals[:0:0]
	for _, a := range m.approvals {
		if a.SessionID != session || (match && (a.Tool != tool || a.Key != described)) {
			kept = append(kept, a)
			continue
		}
		a.Answer("", nil, "")
	}
	m.approvals = kept
}

func (m *Manager) decide(a *Approval, decision string, answers *ojson.Object, feedback string) {
	a.Answer(decision, answers, feedback)
	m.removeApproval(a)
	if s, ok := m.sessions[a.SessionID]; ok && !m.hasApproval(s.ID) {
		if decision == "" {
			s.State = Waiting
			s.Activity = "Menunggu izin di terminal"
		} else {
			s.State = Working
		}
	}
}

// DropApproval: the hub gave up waiting (timeout or the agent went away).
func (m *Manager) DropApproval(a *Approval) {
	m.mu.Lock()
	m.removeApproval(a)
	m.publish()
	m.mu.Unlock()
	m.changed()
}

func (m *Manager) find(id int) *Approval {
	for _, a := range m.approvals {
		if a.ID == id {
			return a
		}
	}
	return nil
}

// PhoneDecide: /phone/decide {id, decision, seen, similar}. Cut requests are never allowed remotely.
// decision "always" is an agent-bridge extension (Tepi's phone has no Always button).
func (m *Manager) PhoneDecide(id int, decision string, whole, similar bool) {
	m.mu.Lock()
	defer func() { m.publish(); m.mu.Unlock(); m.changed() }()
	a := m.find(id)
	if a == nil {
		return
	}
	// Old phone "Allow" on a question: never an empty submit, the terminal asks
	if a.Kind == "question" && (decision == "allow" || decision == "always") {
		m.decide(a, "", nil, "")
		return
	}
	if (decision == "allow" || decision == "always") && phoneCut(a, whole) {
		return
	}
	switch {
	case decision == "allow" && similar && a.Similar != "":
		m.allowSimilar(a)
	case decision == "always":
		m.allowAlways(a)
	case decision == "allow" || decision == "deny":
		m.decide(a, decision, nil, "")
	}
}

// PhoneReply: protocol 2 answers, plan approval or feedback, back to terminal.
func (m *Manager) PhoneReply(id int, req *ojson.Object) {
	m.mu.Lock()
	defer func() { m.publish(); m.mu.Unlock(); m.changed() }()
	a := m.find(id)
	if a == nil {
		return
	}
	if ojson.True(req, "terminal") {
		m.decide(a, "", nil, "")
		return
	}
	switch a.Kind {
	case "question":
		if answers := FromPhone(a, ojson.Obj(req, "answers")); answers != nil {
			m.decide(a, "allow", answers, "")
		}
	case "plan":
		// Approve only what the phone could show whole
		if _, has := req.Get("approve"); has && ojson.True(req, "approve") {
			if !a.Truncated && len(a.Plan) <= PlanPhoneMax {
				m.decide(a, "allow", nil, "")
			}
		} else if has {
			m.decide(a, "deny", nil, CleanFeedback(ojson.Str(req, "feedback")))
		}
	}
}

func (m *Manager) allowAlways(a *Approval) {
	if a.Truncated || a.Risk != "" || a.Rich() {
		return
	}
	if s, ok := m.sessions[a.SessionID]; ok {
		s.Trusted[a.Trust] = true
	}
	m.decide(a, "allow", nil, "")
}

// allowSimilar: allow now, then the same tool and pattern for 10 minutes, this session only.
func (m *Manager) allowSimilar(a *Approval) {
	if a.Truncated || a.Risk != "" || a.Rich() || a.Similar == "" {
		return
	}
	s, ok := m.sessions[a.SessionID]
	if !ok {
		m.decide(a, "allow", nil, "")
		return
	}
	s.Similar[a.Similar] = m.now().Add(SimilarMinutes * time.Minute)
	m.decide(a, "allow", nil, "")
	// Same kind already waiting: through as well
	for _, b := range append([]*Approval(nil), m.approvals...) {
		if b.SessionID == a.SessionID && b.Similar == a.Similar && !b.Rich() && !b.Truncated && b.Risk == "" {
			m.decide(b, "allow", nil, "")
		}
	}
}

// Finished turns

func (m *Manager) agentFinished(ev *HookEvent, s *Session) {
	hold := ev.Hold
	start := s.TurnStarted
	if start.IsZero() {
		start = s.Started
	}
	secs := int(m.now().Sub(start).Seconds())
	if secs < 0 {
		secs = 0
	}
	chained := s.PhoneChain
	s.PhoneChain = false
	if m.phone == nil || !m.phone.IsPaired() || !ShouldNotify(secs, chained) {
		if hold != nil {
			hold.Answer("")
		}
		return
	}
	m.doneIDs++
	d := &DoneTurn{ID: m.doneIDs, SessionID: s.ID, Agent: agents.Tag(ev.Agent), Project: s.Project, Seconds: secs, Failed: s.Failed, Summary: doneSummary(s), At: m.now()}
	if hold != nil && !s.Failed && ShouldHold(m.ReplyOn(), m.phone.Online(), hold.Active, chained, secs) {
		d.Hold = hold
		s.Activity = "Menunggu balasan dari HP"
	} else if hold != nil {
		hold.Answer("")
	}
	// Newest per session
	kept := m.finished[:0:0]
	for _, old := range m.finished {
		if old.SessionID == s.ID {
			if old.Hold != nil {
				old.Hold.Answer("")
			}
			continue
		}
		kept = append(kept, old)
	}
	m.finished = append([]*DoneTurn{d}, kept...)
	m.trimFinished()
}

func turnRecap(s *Session) string {
	var parts []string
	if n := len(s.TurnFiles); n > 0 {
		parts = append(parts, itoa(n)+" berkas berubah")
	}
	if s.TurnCommands > 0 {
		parts = append(parts, itoa(s.TurnCommands)+" perintah")
	}
	if s.TurnFailed > 0 {
		parts = append(parts, itoa(s.TurnFailed)+" gagal")
	}
	return strings.Join(parts, " · ")
}

// doneSummary: last message, else what changed, else the activity.
func doneSummary(s *Session) string {
	if s.LastMessage != "" {
		return textfmt.OneLine(s.LastMessage, SummaryMax)
	}
	if r := turnRecap(s); r != "" {
		return r
	}
	return textfmt.OneLine(s.Activity, SummaryMax)
}

// trimFinished: four at most, a quarter of an hour, holds kept.
func (m *Manager) trimFinished() {
	cut := m.now().Add(-15 * time.Minute)
	kept := m.finished[:0:0]
	for _, d := range m.finished {
		if !d.Holding() && d.At.Before(cut) {
			continue
		}
		kept = append(kept, d)
	}
	for len(kept) > 4 {
		last := kept[len(kept)-1]
		if last.Hold != nil {
			last.Hold.Answer("")
		}
		kept = kept[:len(kept)-1]
	}
	m.finished = kept
}

// PhoneDone: /phone/decide {done, reply} or {done, dismiss}; dismiss when text is nil.
func (m *Manager) PhoneDone(id int, text *string) {
	m.mu.Lock()
	defer func() { m.publish(); m.mu.Unlock(); m.changed() }()
	idx := -1
	for i, d := range m.finished {
		if d.ID == id {
			idx = i
		}
	}
	if idx < 0 {
		return
	}
	d := m.finished[idx]
	drop := func() { m.finished = append(m.finished[:idx:idx], m.finished[idx+1:]...) }
	if text == nil {
		if d.Hold != nil {
			d.Hold.Answer("")
		}
		drop()
		return
	}
	r := ReplyClean(*text)
	// Only a held Stop can take it; nothing is ever typed
	if r == "" || d.Hold == nil || !d.Hold.Answer(r) {
		return
	}
	drop()
	if s, ok := m.sessions[d.SessionID]; ok {
		m.continueFromPhone(s, "Balasan dari HP")
	}
}

// continueFromPhone: a new turn that came from the phone (its Stop may be held again).
func (m *Manager) continueFromPhone(s *Session, activity string) {
	s.PhoneChain = true
	s.State = Working
	s.TurnStarted = m.now()
	s.Failed = false
	s.TurnFiles = map[string]bool{}
	s.TurnCommands, s.TurnFailed = 0, 0
	s.Tool = ""
	s.Activity = activity
}

// Command queue from the phone

const (
	QueueMax     = 5
	QueueExpires = 30 * time.Minute
	// Sent items kept for the phone, newest
	SentKeep = 10
)

// live: queued items 30 min after they were queued, sent ones 30 min after they went out.
func (m *Manager) queueLive(q QueueItem, cut time.Time) bool {
	if q.IsSent() {
		return q.Sent.After(cut)
	}
	return q.At.After(cut)
}

func (m *Manager) pruneQueue(s *Session) {
	cut := m.now().Add(-QueueExpires)
	kept := s.Queue[:0:0]
	sent := 0
	for _, q := range s.Queue {
		if m.queueLive(q, cut) {
			kept = append(kept, q)
			if q.IsSent() {
				sent++
			}
		}
	}
	// Oldest sent ones go first
	for i := 0; i < len(kept) && sent > SentKeep; {
		if kept[i].IsSent() {
			kept = append(kept[:i:i], kept[i+1:]...)
			sent--
			continue
		}
		i++
	}
	s.Queue = kept
}

func pending(s *Session) int {
	n := 0
	for _, q := range s.Queue {
		if !q.IsSent() {
			n++
		}
	}
	return n
}

// Waiting returns the commands still queued (not the sent ones), oldest first.
func (m *Manager) Waiting(handle int) []QueueItem {
	m.mu.Lock()
	defer m.mu.Unlock()
	out := []QueueItem{}
	for _, s := range m.sessions {
		if s.Handle == handle {
			m.pruneQueue(s)
			for _, q := range s.Queue {
				if !q.IsSent() {
					out = append(out, q)
				}
			}
		}
	}
	return out
}

// PhoneQueue: /phone/decide {queue:{session:<handle>, text}}.
// A Stop held for the phone takes it at once; otherwise it waits for the session's next Stop.
func (m *Manager) PhoneQueue(handle int, text string) {
	m.mu.Lock()
	defer func() { m.publish(); m.mu.Unlock(); m.changed() }()
	if !m.QueueOn() {
		return
	}
	t := ReplyClean(text)
	if t == "" {
		return
	}
	var s *Session
	for _, x := range m.sessions {
		if x.Handle == handle && x.State != Ended {
			s = x
		}
	}
	// Only Claude Code continues from a Stop hook
	if s == nil || s.Agent != "claude" {
		return
	}
	for i, d := range m.finished {
		if d.SessionID == s.ID && d.Hold != nil && d.Hold.Answer(t) {
			m.finished = append(m.finished[:i:i], m.finished[i+1:]...)
			// Listed as sent, so the phone sees it went in
			now := m.now()
			s.Queue = append(s.Queue, QueueItem{ID: int(queueIDs.Add(1)), Text: t, At: now, Sent: now})
			m.pruneQueue(s)
			m.continueFromPhone(s, "Perintah dari HP")
			return
		}
	}
	m.pruneQueue(s)
	if pending(s) >= QueueMax {
		return
	}
	s.Queue = append(s.Queue, QueueItem{ID: int(queueIDs.Add(1)), Text: t, At: m.now()})
}

// PhoneQueueCancel: /phone/decide {queue_cancel:<item id>}. A sent one is gone already: no-op.
func (m *Manager) PhoneQueueCancel(id int) {
	m.mu.Lock()
	defer func() { m.publish(); m.mu.Unlock(); m.changed() }()
	for _, s := range m.sessions {
		for i, q := range s.Queue {
			if q.ID == id && !q.IsSent() {
				s.Queue = append(s.Queue[:i:i], s.Queue[i+1:]...)
				return
			}
		}
	}
}

// TakeQueued hands over the first live command for a session (hub goroutine, at Stop): marked
// sent and published at once, so the phone never keeps showing it as waiting.
func (m *Manager) TakeQueued(session string) string {
	m.mu.Lock()
	text := ""
	defer func() {
		if text != "" {
			m.publish()
		}
		m.mu.Unlock()
		if text != "" {
			m.changed()
		}
	}()
	s, ok := m.sessions[session]
	if !ok || !m.QueueOn() || s.Agent != "claude" {
		return ""
	}
	m.pruneQueue(s)
	for i := range s.Queue {
		if !s.Queue[i].IsSent() {
			s.Queue[i].Sent = m.now()
			text = s.Queue[i].Text
			m.pruneQueue(s)
			return text
		}
	}
	return ""
}

// TakeAllQueued hands over every live command for a session at a Claude PostToolUse (mid-turn,
// additionalContext), joined by a blank line; marked sent and published like TakeQueued.
func (m *Manager) TakeAllQueued(session string) string {
	m.mu.Lock()
	var parts []string
	defer func() {
		if len(parts) > 0 {
			m.publish()
		}
		m.mu.Unlock()
		if len(parts) > 0 {
			m.changed()
		}
	}()
	s, ok := m.sessions[session]
	if !ok || !m.QueueOn() || s.Agent != "claude" {
		return ""
	}
	m.pruneQueue(s)
	for i := range s.Queue {
		if !s.Queue[i].IsSent() {
			s.Queue[i].Sent = m.now()
			parts = append(parts, s.Queue[i].Text)
		}
	}
	m.pruneQueue(s)
	return strings.Join(parts, "\n\n")
}

// Chat: /phone/decide {chat:{session, after}} (protocol 5). The session's conversation from its
// Claude Code transcript, read-only. Off, unknown, not Claude, or no local transcript: no items.
func (m *Manager) Chat(handle int, after int64) *ojson.Object {
	o := ojson.New("session", handle)
	if m.ChatOn != nil && !m.ChatOn() {
		o.Set("items", []any{})
		o.Set("more", false)
		o.Set("off", true)
		return o
	}
	path := ""
	m.mu.Lock()
	for _, s := range m.sessions {
		if s.Handle == handle && s.State != Ended && s.Agent == "claude" {
			path = s.Transcript
		}
	}
	m.mu.Unlock()
	items := []any{}
	more := false
	if LocalTranscript(path) {
		var list []ChatItem
		var reset bool
		list, more, reset = ReadChatReset(path, after)
		if reset {
			o.Set("reset", true)
		}
		for _, it := range list {
			items = append(items, it.JSON())
		}
	}
	o.Set("items", items)
	o.Set("more", more)
	return o
}

// HoldOver: the hub said the hold is over.
func (m *Manager) HoldOver(h *StopHold) {
	m.mu.Lock()
	for _, d := range m.finished {
		if d.Hold == h {
			d.Hold = nil
			if s, ok := m.sessions[h.SessionID]; ok && h.Reply == "" && s.State == Done && s.Activity == "Menunggu balasan dari HP" {
				s.Activity = ""
			}
		}
	}
	m.publish()
	m.mu.Unlock()
	m.changed()
}

func (m *Manager) releaseHolds(session string) {
	for _, d := range m.finished {
		if d.Hold != nil && (session == "" || d.SessionID == session) {
			d.Hold.Answer("")
		}
	}
}

// ReleaseAll lets every held Stop go (reply switched off).
func (m *Manager) ReleaseAll() {
	m.mu.Lock()
	m.releaseHolds("")
	m.mu.Unlock()
}

// Tick prunes stale sessions and old cards; call every ~30 s.
func (m *Manager) Tick() {
	m.mu.Lock()
	now := m.now()
	for id, s := range m.sessions {
		if s.State == Working && now.Sub(s.Last) > 15*time.Minute {
			s.State = Ready
		}
		// Codex and Gemini never send SessionEnd reliably
		idle := s.Agent != "claude" && (s.State == Ready || s.State == Done) && now.Sub(s.Last) > 30*time.Minute
		if idle || (s.State == Ended && now.Sub(s.Last) > 3*time.Minute) || now.Sub(s.Last) > 6*time.Hour {
			delete(m.sessions, id)
			continue
		}
		// Restored, no hook since: the transcript tells if it still runs
		if s.Dormant {
			var life Liveness
			life, s.Last = CheckTranscript(s.Transcript, s.Last, now)
			if life == Gone || now.Sub(s.Last) > KeepFor {
				delete(m.sessions, id)
				continue
			}
		}
		m.pruneQueue(s)
	}
	// statusLine numbers of sessions long gone
	for id, u := range m.usage {
		if _, live := m.sessions[id]; !live && now.Sub(u.At) > time.Hour {
			delete(m.usage, id)
		}
	}
	m.trimFinished()
	m.publish()
	m.mu.Unlock()
}

func unixMs(t time.Time) int64 { return t.UnixMilli() }

// holding (under mu): the finished turn whose Stop is held for this session, or nil.
func (m *Manager) holding(session string) *DoneTurn {
	for _, d := range m.finished {
		if d.SessionID == session && d.Holding() {
			return d
		}
	}
	return nil
}

// publish sends approvals, sessions and finished turns to the phone (under mu).
func (m *Manager) publish() {
	m.saveSoon()
	if m.phone == nil {
		return
	}
	m.phone.Publish(m.stateJSON())
}

// StateJSON is the "s" object of /phone/events.
func (m *Manager) StateJSON() string {
	m.mu.Lock()
	defer m.mu.Unlock()
	return m.stateJSON()
}

func (m *Manager) stateJSON() string {
	list := []any{}
	for _, a := range m.approvals {
		// Old phones: a question is read-only there (cut), Deny still works
		question := a.Kind == "question"
		det := a.Detail
		if textfmt.Len(det) > phoneDetail {
			det = cutRunes(det, phoneDetail) + "…"
		}
		key := a.Line
		if key == "" {
			key = a.Key
		}
		flags := []any{}
		for _, f := range a.Flags {
			flags = append(flags, f)
		}
		o := ojson.New("id", a.ID, "agent", a.Agent, "project", a.Project, "tool", a.Tool, "key", textfmt.OneLine(key, 300),
			"note", a.Note, "detail", det, "flags", flags, "truncated", question || phoneCut(a, false), "cut", question || phoneCut(a, true), "risk", a.Risk)
		PhoneFields(a, o)
		// Protocol 3: "allow similar" offered, with what it covers
		if !a.Rich() && !a.Truncated && a.Risk == "" && a.Similar != "" {
			o.Set("similar", SimilarLabel(a.Similar))
		}
		list = append(list, o)
	}
	ids := make([]string, 0, len(m.sessions))
	for id := range m.sessions {
		ids = append(ids, id)
	}
	// Stable order: newest activity first
	sort.Slice(ids, func(i, j int) bool { return m.sessions[ids[i]].Last.After(m.sessions[ids[j]].Last) })
	ss := []any{}
	now := m.now()
	for _, id := range ids {
		s := m.sessions[id]
		if s.State == Ended {
			continue
		}
		sim := []any{}
		for k, v := range s.Similar {
			if v.After(now) {
				sim = append(sim, ojson.New("label", SimilarLabel(k), "until", unixMs(v)))
			}
		}
		state, activity := s.State.String(), textfmt.OneLine(s.Activity, 160)
		// Restored, no hook yet: a queued command waits for the next Stop
		if s.Idle() {
			state, activity = "idle", IdleNote
		}
		o := ojson.New("project", s.Project, "state", state, "activity", activity, "similar", sim)
		// Protocol 4: session handle, agent, command queue (Claude Code only can take commands)
		queue := []any{}
		cut := now.Add(-QueueExpires)
		for _, q := range s.Queue {
			if !m.queueLive(q, cut) {
				continue
			}
			qo := ojson.New("id", q.ID, "text", q.Text, "at", unixMs(q.At), "state", "queued")
			if q.IsSent() {
				qo.Set("state", "sent")
				qo.Set("sentAt", unixMs(q.Sent))
			}
			queue = append(queue, qo)
		}
		o.Set("id", s.Handle)
		o.Set("agent", agents.Tag(s.Agent))
		o.Set("commands", s.Agent == "claude")
		o.Set("queue", queue)
		// Protocol 5: what a queued command waits for
		if d := m.holding(s.ID); d != nil {
			o.Set("wait", "held")
			o.Set("waitUntil", unixMs(d.Hold.Until))
		} else if s.State == Done || s.State == Ready {
			o.Set("wait", "idle")
		}
		// Protocol 6: model, context window, cost from the statusLine
		m.usageFields(s.ID, o)
		ss = append(ss, o)
	}
	fin := []any{}
	for _, d := range m.finished {
		until := int64(0)
		if d.Holding() {
			until = unixMs(d.Hold.Until)
		}
		fin = append(fin, ojson.New("id", d.ID, "agent", d.Agent, "project", d.Project, "summary", d.Summary, "secs", d.Seconds, "failed", d.Failed,
			"at", unixMs(d.At), "hold", d.Holding(), "until", until))
	}
	st := ojson.New("pv", Protocol, "approvals", list, "sessions", ss, "finished", fin, "queueOn", m.QueueOn(), "replyOn", m.ReplyOn(), "chatOn", m.ChatOn == nil || m.ChatOn())
	// Protocol 6: plan quota (omitted when unknown) and the agents on this PC
	if q := m.quotaJSON(); q != nil {
		st.Set("quota", q)
	}
	ag := []any{}
	for _, a := range m.agentLinks {
		ag = append(ag, ojson.New("kind", a.Kind, "linked", a.Linked))
	}
	st.Set("agents", ag)
	return ojson.String(st)
}
