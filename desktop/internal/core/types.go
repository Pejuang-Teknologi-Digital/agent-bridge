package core

import (
	"sync"
	"sync/atomic"
	"time"

	"agentbridge/internal/ojson"
)

type State int

const (
	Ready State = iota
	Working
	Waiting
	Done
	Ended
)

func (s State) String() string {
	return [...]string{"ready", "working", "waiting", "done", "ended"}[s]
}

// Session is one agent session (Tepi's AgentSession, without the island-only parts).
type Session struct {
	ID, Project, Cwd, Profile, Agent string
	State                            State
	Tool, Activity, LastMessage      string
	Failed                           bool
	Files                            map[string]bool
	// Requests the user chose to always allow, this session only
	Trusted map[string]bool
	// "Allow similar": pattern to end time, this session only
	Similar map[string]time.Time
	// This turn came from a phone reply: its Stop may be held again
	PhoneChain                 bool
	Commands                   int
	TurnFiles                  map[string]bool
	TurnCommands, TurnFailed   int
	Started, Last, TurnStarted time.Time
	// Phone handle for this session (sessions[].id), never the agent's own id; restored sessions keep theirs
	Handle int
	// Commands from the phone, oldest first: waiting for this session's next Stop, or sent (kept a while for the phone)
	Queue []QueueItem
	// Claude Code transcript (hook transcript_path or found on disk), for liveness without hooks
	Transcript string
	// Restored or found at start, no hook since: "idle" on the phone; a hook makes it live again
	Dormant bool
}

// Idle: restored and untouched since.
func (s *Session) Idle() bool { return s.Dormant && s.State == Ready }

// reserveHandles: new handles start above every restored one.
func reserveHandles(h int) {
	for {
		cur := sessionHandles.Load()
		if cur >= int64(h) || sessionHandles.CompareAndSwap(cur, int64(h)) {
			return
		}
	}
}

// QueueItem is one command sent from the phone to a session.
type QueueItem struct {
	ID   int
	Text string
	At   time.Time
	// Handed to the agent (protocol 5: listed as "sent" for QueueExpires after this); zero = still queued
	Sent time.Time
}

func (q QueueItem) IsSent() bool { return !q.Sent.IsZero() }

var sessionHandles, queueIDs atomic.Int64

func newSession(id string) *Session {
	now := time.Now()
	return &Session{ID: id, State: Ready, Files: map[string]bool{}, Trusted: map[string]bool{}, Similar: map[string]time.Time{},
		TurnFiles: map[string]bool{}, Started: now, Last: now, Handle: int(sessionHandles.Add(1))}
}

var approvalIDs atomic.Int64

// Approval is a permission prompt (or rich ask) held until answered.
type Approval struct {
	ID                                                          int
	SessionID, Project, Profile, Tool, Detail, Note, Key, Agent string
	// One-line request for the phone
	Line string
	// Hash of the full request, for "Always"
	Trust string
	// Pattern for "Allow similar", "" when none is safe
	Similar string
	// Truncated: never allowed from the phone
	Truncated bool
	// Risky: never "Always"/"similar", never auto-allowed
	Risk    string
	Flags   []string
	Created time.Time
	// Hook event the reply is for: PermissionRequest or PreToolUse
	Event string
	// permission, question (AskUserQuestion), plan (ExitPlanMode)
	Kind string
	// Original tool input, sent back whole as updatedInput
	Input     *ojson.Object
	Questions []AskQuestion
	Plan      string

	// Set with the decision
	Decision string // allow, deny, or "" = terminal
	Answers  *ojson.Object
	Feedback string

	answered chan struct{}
	once     sync.Once
	closed   atomic.Bool
}

func NewApproval(session, event string) *Approval {
	return &Approval{ID: int(approvalIDs.Add(1)), SessionID: session, Event: event, Kind: "permission", Agent: "Claude", Created: time.Now(), answered: make(chan struct{})}
}

func (a *Approval) Rich() bool { return a.Kind != "permission" }

func (a *Approval) Closed() bool { return a.closed.Load() }

func (a *Approval) Done() <-chan struct{} { return a.answered }

// Answer: first answer wins across goroutines.
func (a *Approval) Answer(decision string, answers *ojson.Object, feedback string) bool {
	won := false
	a.once.Do(func() {
		a.Decision, a.Answers, a.Feedback = decision, answers, feedback
		a.closed.Store(true)
		close(a.answered)
		won = true
	})
	return won
}

// HookEvent is one hook request from an agent.
type HookEvent struct {
	Agent, Name, SessionID string
	Data                   *ojson.Object
	Approval               *Approval
	// Claude Code Stop waiting for a phone reply
	Hold *StopHold
	// Stop answered at once with a queued phone command (that text)
	Delivered string
}

// askSettled is a rich ask answered at PreToolUse, kept so the later PermissionRequest gets the same answer.
type askSettled struct {
	Decision, Feedback string
	Answers            *ojson.Object
	At                 time.Time
}
