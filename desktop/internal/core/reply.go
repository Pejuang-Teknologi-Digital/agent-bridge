package core

import (
	"net/url"
	"strings"
	"sync"
	"sync/atomic"
	"time"
	"unicode"

	"agentbridge/internal/ojson"
	"agentbridge/internal/textfmt"
)

// Ported from Tepi's AgentReply.cs: finished-agent cards and the opt-in phone reply via the Stop hook.

const (
	// Turns shorter than this stay quiet on the phone (seconds)
	ShortTurn = 20
	// Hold limit, seconds; the Stop hook timeout covers WaitMax
	ReplyWaitDefault, ReplyWaitMin, ReplyWaitMax = 600, 60, 600
	// curl -m and the hook timeout, a little over WaitMax
	CurlMax, StopHookTimeout = ReplyWaitMax + 30, ReplyWaitMax + 40
	ReplyMax                 = 4000
	SummaryMax               = 300
)

var holdIDs atomic.Int64

// StopHold is a Claude Code Stop hook held while the phone may reply.
type StopHold struct {
	ID        int
	SessionID string
	// stop_hook_active: Claude is already continuing because of a Stop hook
	Active   bool
	Created  time.Time
	Until    time.Time
	answered chan struct{}
	once     sync.Once
	closed   atomic.Bool
	// Text Claude continues with; "" = a normal stop
	Reply string
}

func NewStopHold(session string, active bool, wait time.Duration) *StopHold {
	now := time.Now()
	return &StopHold{ID: int(holdIDs.Add(1)), SessionID: session, Active: active, Created: now, Until: now.Add(wait), answered: make(chan struct{})}
}

func (h *StopHold) Closed() bool { return h.closed.Load() }

func (h *StopHold) Done() <-chan struct{} { return h.answered }

// Answer: first answer wins across goroutines.
func (h *StopHold) Answer(reply string) bool {
	won := false
	h.once.Do(func() {
		h.Reply = reply
		h.closed.Store(true)
		close(h.answered)
		won = true
	})
	return won
}

func ReplyWait(setting int) int {
	if setting < ReplyWaitMin {
		return ReplyWaitMin
	}
	if setting > ReplyWaitMax {
		return ReplyWaitMax
	}
	return setting
}

// ShouldHold: hold only for a human; never for a short turn, never on a Stop-hook chain we did not start.
func ShouldHold(on, online, active, chained bool, seconds int) bool {
	if !on || !online {
		return false
	}
	if active {
		return chained
	}
	return seconds >= ShortTurn || chained
}

// ShouldNotify: phone card for long turns, or a conversation from the phone.
func ShouldNotify(seconds int, chained bool) bool { return chained || seconds >= ShortTurn }

// StopOutput: block makes Claude continue with the text; "" = stop.
func StopOutput(reply string) string {
	if reply == "" {
		return ""
	}
	return ojson.String(ojson.New("decision", "block", "reason", reply))
}

// ReplyClean keeps lines, drops hidden characters, caps.
func ReplyClean(s string) string {
	var b strings.Builder
	for _, c := range textfmt.StripHidden(strings.ReplaceAll(s, "\r\n", "\n")) {
		switch {
		case c == '\n':
			b.WriteRune('\n')
		case unicode.IsControl(c):
			b.WriteRune(' ')
		default:
			b.WriteRune(c)
		}
	}
	return textfmt.Cut(strings.TrimSpace(b.String()), ReplyMax)
}

// "Allow similar for 10 minutes": same tool and pattern, one session, memory only.

const SimilarMinutes = 10

var shellMarks = []string{";", "&", "|", "`", "$(", "${", ">", "<", "\n", "\r", "\t"}

// SimilarPattern is the pattern for a request, "" when none is safe.
func SimilarPattern(tool string, input *ojson.Object) string {
	if tool == "" || Rich(tool) || input == nil {
		return ""
	}
	switch tool {
	case "Bash", "PowerShell":
		prefix := CommandPrefix(ojson.Str(input, "command"))
		if prefix == "" {
			return ""
		}
		rest := input.Copy()
		rest.Delete("command")
		rest.Delete("description")
		rest.Delete("timeout")
		return tool + "\n" + prefix + "\n" + ojson.Canonical(rest)
	case "Edit", "Write", "MultiEdit", "NotebookEdit", "Read":
		f := ojson.Str(input, "file_path")
		if f == "" {
			f = ojson.Str(input, "notebook_path")
		}
		dir := parentFolder(f)
		if dir == "" {
			return ""
		}
		return tool + "\n" + dir
	case "WebFetch":
		u, err := url.Parse(ojson.Str(input, "url"))
		if err != nil || !u.IsAbs() || (u.Scheme != "https" && u.Scheme != "http") || u.Host == "" {
			return ""
		}
		return tool + "\n" + u.Scheme + "://" + strings.ToLower(u.Hostname())
	}
	return tool
}

// CommandPrefix: first word, plus the second when it is not an option; "" for chains, redirects, env.
func CommandPrefix(command string) string {
	c := strings.TrimSpace(command)
	if c == "" || len([]rune(c)) > 2000 {
		return ""
	}
	for _, s := range shellMarks {
		if strings.Contains(c, s) {
			return ""
		}
	}
	if textfmt.StripHidden(c) != c {
		return ""
	}
	words := strings.FieldsFunc(c, func(r rune) bool { return r == ' ' })
	if strings.ContainsAny(words[0], "=\"'") {
		return ""
	}
	if len(words) == 1 || strings.HasPrefix(words[1], "-") {
		return words[0]
	}
	return words[0] + " " + words[1]
}

// parentFolder: exact parent folder, lower-cased for Windows paths.
func parentFolder(path string) string {
	p := strings.TrimSpace(path)
	if p == "" || strings.Contains(p, "..") {
		return ""
	}
	cut := strings.LastIndexAny(p, `\/`)
	if cut <= 0 {
		return ""
	}
	dir := p[:cut]
	if strings.ContainsAny(dir, `:\`) {
		return strings.ToLower(dir)
	}
	return dir
}

func SimilarMatches(pattern, tool string, input *ojson.Object) bool {
	return pattern != "" && pattern == SimilarPattern(tool, input)
}

// SimilarLabel is short text for the phone.
func SimilarLabel(pattern string) string {
	if pattern == "" {
		return ""
	}
	parts := strings.Split(pattern, "\n")
	tool := ToolLabel(parts[0])
	if len(parts) < 2 {
		return tool
	}
	what := parts[1]
	switch parts[0] {
	case "Bash", "PowerShell":
		return tool + ": " + textfmt.OneLine(what, 60) + " …"
	case "WebFetch":
		return tool + ": " + textfmt.OneLine(what, 60)
	}
	return tool + ": " + textfmt.OneLine(LastPart(what), 60) + "\\…"
}

// SimilarLive drops old rules; true when this one still runs.
func SimilarLive(rules map[string]time.Time, pattern string, now time.Time) bool {
	if rules == nil || pattern == "" {
		return false
	}
	for k, v := range rules {
		if !v.After(now) {
			delete(rules, k)
		}
	}
	until, ok := rules[pattern]
	return ok && until.After(now)
}

// MidTurnLead heads phone commands handed to Claude at a PostToolUse (additionalContext).
const MidTurnLead = "Pesan dari HP pengguna (dikirim saat kamu bekerja), perlakukan seperti pesan pengguna:\n"

// MidTurnOutput: Claude Code PostToolUse output that puts text into the model's context right away.
func MidTurnOutput(text string) string {
	if text == "" {
		return ""
	}
	return ojson.String(ojson.New("hookSpecificOutput", ojson.New("hookEventName", "PostToolUse", "additionalContext", MidTurnLead+text)))
}
