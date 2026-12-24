package core

import (
	"crypto/subtle"
	"errors"
	"io"
	"net"
	"net/http"
	"net/url"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"agentbridge/internal/ojson"
)

// TokenHeader carries the hook token (Tepi uses X-Tepi-Token; agent-bridge has its own so both can coexist).
const TokenHeader = "X-Bridge-Token"

// Hub is the loopback hook server; approvals wait for the phone (Tepi's AgentHub).
type Hub struct {
	Token string
	// Seconds an approval waits before going back to the terminal (agent.wait, default 110)
	WaitSeconds int
	// PreToolUse questions and plans: off sends them to PermissionRequest only
	HoldAsks atomic.Bool
	// Stop held for a phone reply (opt-in), seconds
	ReplyOn   atomic.Bool
	ReplyWait atomic.Int64

	OnEvent     func(*HookEvent)
	OnExpired   func(*Approval)
	OnHoldEnded func(*StopHold)
	// TakeQueued pops the session's next phone command, "" when none
	TakeQueued func(session string) string
	// TakeAllQueued takes every phone command of a session (Claude PostToolUse), "" when none
	TakeAllQueued func(session string) string

	ln      net.Listener
	srv     *http.Server
	settled sync.Map // key -> *askSettled
	slots   chan struct{}
}

func NewHub(token string, waitSeconds int) *Hub {
	h := &Hub{Token: token, WaitSeconds: waitSeconds, slots: make(chan struct{}, 32)}
	h.HoldAsks.Store(true)
	h.ReplyWait.Store(ReplyWaitDefault)
	return h
}

// Start listens on 127.0.0.1:port (0 = any free port).
func (h *Hub) Start(port int) (int, error) {
	ln, err := net.Listen("tcp", net.JoinHostPort("127.0.0.1", itoa(port)))
	if err != nil {
		return 0, err
	}
	h.ln = ln
	h.srv = &http.Server{Handler: h, ReadHeaderTimeout: 10 * time.Second, MaxHeaderBytes: 64 * 1024}
	go h.srv.Serve(ln)
	return ln.Addr().(*net.TCPAddr).Port, nil
}

func (h *Hub) Stop() {
	if h.srv != nil {
		h.srv.Close()
	}
}

func sameToken(a, b string) bool {
	return len(a) == len(b) && len(a) > 0 && subtle.ConstantTimeCompare([]byte(a), []byte(b)) == 1
}

// agentOf: "/hook" is Claude Code over http; "/hook/<agent>" comes from the relay command.
func agentOf(path string) string {
	if path == "/hook" {
		return "claude"
	}
	if strings.HasPrefix(path, "/hook/") {
		a, err := url.PathUnescape(path[6:])
		if err != nil {
			return ""
		}
		return strings.ToLower(a)
	}
	return ""
}

func reply(w http.ResponseWriter, status int, body string) {
	w.Header().Set("Content-Type", "application/json")
	w.Header().Set("Connection", "close")
	w.WriteHeader(status)
	io.WriteString(w, body)
}

func (h *Hub) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	select {
	case h.slots <- struct{}{}:
		defer func() { <-h.slots }()
	default:
		reply(w, 503, "")
		return
	}
	agent := agentOf(r.URL.EscapedPath())
	// Token before body; reject browser Origin
	if r.Method != http.MethodPost || agent == "" || len(agent) > 32 || r.Header.Get("Origin") != "" || !sameToken(r.Header.Get(TokenHeader), h.Token) {
		reply(w, 403, "")
		return
	}
	body, err := io.ReadAll(io.LimitReader(r.Body, 8*1024*1024+1))
	if err != nil || len(body) > 8*1024*1024 {
		reply(w, 400, "")
		return
	}
	data := ojson.ParseObject(body)
	if data == nil {
		reply(w, 400, "")
		return
	}
	ev := &HookEvent{Agent: agent, Name: ojson.Str(data, "hook_event_name"), SessionID: ojson.Str(data, "session_id"), Data: data}
	gone := r.Context().Done()

	// Command queued from the phone: Claude continues with it at once (stop_hook_active or not;
	// an empty queue answers nothing, so there is never a loop)
	if agent == "claude" && ev.Name == "Stop" && h.TakeQueued != nil {
		if text := h.TakeQueued(ev.SessionID); text != "" {
			ev.Delivered = text
			reply(w, 200, StopOutput(text))
			h.raise(ev)
			return
		}
	}
	// Mid-turn: a Claude tool step takes every queued command at once (additionalContext), no holding
	if agent == "claude" && ev.Name == "PostToolUse" && h.TakeAllQueued != nil {
		if text := h.TakeAllQueued(ev.SessionID); text != "" {
			ev.Delivered = text
			reply(w, 200, MidTurnOutput(text))
			h.raise(ev)
			return
		}
	}
	// Stop waits for a phone reply (replyOn)
	if agent == "claude" && ev.Name == "Stop" && h.ReplyOn.Load() {
		h.holdStop(w, ev, gone)
		return
	}

	tool := ojson.Str(data, "tool_name")
	input := ojson.Obj(data, "tool_input")
	// Claude Code only: questions and plans get real answers
	rich := agent == "claude" && Rich(tool)
	// PreToolUse waits only for these two tools
	hold := ev.Name == "PermissionRequest" || (ev.Name == "PreToolUse" && rich && h.HoldAsks.Load())
	if !hold {
		reply(w, 200, "")
		h.raise(ev)
		return
	}

	askKey := ""
	if rich {
		askKey = AskKey(ev.SessionID, tool, input)
	}
	// Already asked at PreToolUse: same answer, or the terminal
	if ev.Name == "PermissionRequest" && rich {
		if prior := h.takeSettled(askKey); prior != nil {
			reply(w, 200, AskOutput(ev.Name, KindOf(tool), prior.Decision, input, prior.Answers, prior.Feedback))
			return
		}
	}

	a := NewApproval(ev.SessionID, ev.Name)
	ev.Approval = a
	if rich {
		Prepare(a, tool, input)
	}
	defer func() {
		if a.Answer("", nil, "") {
			h.expire(a)
		}
	}()
	h.raise(ev)
	wait := time.Duration(h.WaitSeconds) * time.Second
	timer := time.NewTimer(wait)
	defer timer.Stop()
	wasGone := false
	select {
	case <-a.Done():
	case <-timer.C:
		if a.Answer("", nil, "") {
			h.expire(a)
		}
	case <-gone:
		wasGone = true
		if a.Answer("", nil, "") {
			h.expire(a)
		}
	}
	// Claude Code cancelled: its PermissionRequest may show the card again
	if ev.Name == "PreToolUse" && !wasGone {
		h.settle(askKey, a)
	}
	reply(w, 200, Decision(a))
}

// holdStop: never keystrokes; the reply goes back as {"decision":"block","reason":...}.
func (h *Hub) holdStop(w http.ResponseWriter, ev *HookEvent, gone <-chan struct{}) {
	hold := NewStopHold(ev.SessionID, ojson.True(ev.Data, "stop_hook_active"), time.Duration(ReplyWait(int(h.ReplyWait.Load())))*time.Second)
	ev.Hold = hold
	defer func() {
		hold.Answer("")
		if h.OnHoldEnded != nil {
			h.OnHoldEnded(hold)
		}
	}()
	h.raise(ev)
	timer := time.NewTimer(time.Until(hold.Until))
	defer timer.Stop()
	select {
	case <-hold.Done():
	case <-timer.C:
		hold.Answer("")
	case <-gone:
		hold.Answer("")
	}
	reply(w, 200, StopOutput(hold.Reply))
}

func (h *Hub) settle(key string, a *Approval) {
	if key == "" {
		return
	}
	cut := time.Now().Add(-10 * time.Minute)
	h.settled.Range(func(k, v any) bool {
		if v.(*askSettled).At.Before(cut) {
			h.settled.Delete(k)
		}
		return true
	})
	h.settled.Store(key, &askSettled{Decision: a.Decision, Answers: a.Answers, Feedback: a.Feedback, At: time.Now()})
}

func (h *Hub) takeSettled(key string) *askSettled {
	if key == "" {
		return nil
	}
	v, ok := h.settled.LoadAndDelete(key)
	if !ok {
		return nil
	}
	s := v.(*askSettled)
	if s.At.Before(time.Now().Add(-10 * time.Minute)) {
		return nil
	}
	return s
}

// Decision is the hook stdout for an answered approval.
func Decision(a *Approval) string {
	if a.Rich() || a.Event != "PermissionRequest" {
		return AskOutput(a.Event, a.Kind, a.Decision, a.Input, a.Answers, a.Feedback)
	}
	return PermissionOutput(a.Decision)
}

func (h *Hub) raise(ev *HookEvent) {
	defer func() {
		// A failed event must not strand the agent
		if r := recover(); r != nil {
			if ev.Approval != nil {
				ev.Approval.Answer("", nil, "")
			}
			if ev.Hold != nil {
				ev.Hold.Answer("")
			}
		}
	}()
	if h.OnEvent != nil {
		h.OnEvent(ev)
	} else {
		if ev.Approval != nil {
			ev.Approval.Answer("", nil, "")
		}
		if ev.Hold != nil {
			ev.Hold.Answer("")
		}
	}
}

func (h *Hub) expire(a *Approval) {
	if h.OnExpired != nil {
		h.OnExpired(a)
	}
}

// FreePort picks a random free loopback port in 20000-59999.
func FreePort(rand func() uint32) int {
	for i := 0; i < 24; i++ {
		p := 20000 + int(rand()%40000)
		ln, err := net.Listen("tcp", net.JoinHostPort("127.0.0.1", itoa(p)))
		if err == nil {
			ln.Close()
			return p
		}
	}
	return 0
}

var ErrNoPort = errors.New("no free port")
