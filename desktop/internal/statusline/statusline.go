// Package statusline is Claude Code's statusLine command (adapted from Tepi (MIT): StatusLine in Quota.cs):
//
//	agent-bridge --ab-statusline < status.json
//
// It sends model, context and plan usage to the running app (local hook server, bridge token),
// runs the user's previous statusLine command with the same stdin and prints its output, or a
// short line of its own. Tight timeouts, errors ignored, always exit 0: Claude Code never waits on it.
package statusline

import (
	"bytes"
	"context"
	"encoding/base64"
	"io"
	"math"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"
	"time"
	"unicode/utf16"

	"agentbridge/internal/config"
	"agentbridge/internal/hookcli"
	"agentbridge/internal/ojson"
	"agentbridge/internal/setup"
)

const (
	InputCap  = 1024 * 1024
	OutputCap = 16 * 1024
	PostWait  = 250 * time.Millisecond
	ChainWait = 4 * time.Second
	// Set for the chained child: it never chains again
	GuardEnv = "AGENT_BRIDGE_STATUSLINE"
)

// Hooks for tests
var (
	Running = func() bool { return hookcli.Running() }
	Post    = func(body []byte) {
		s := config.Load()
		hookcli.Post(s.HookPort, s.HookToken, "/hook", body, PostWait)
	}
)

func Run(args []string, stdin io.Reader, stdout io.Writer, env func(string) string) int {
	start := time.Now()
	var input []byte
	if stdin != nil {
		input, _ = io.ReadAll(io.LimitReader(stdin, InputCap))
	}
	data := ojson.ParseObject(input)
	var posted chan struct{}
	if body := UsageBody(data); body != nil && Running() {
		posted = make(chan struct{})
		go func() { defer close(posted); Post(body) }()
	}
	text := ""
	if env(GuardEnv) == "" {
		if prev := setup.StatusPrevious(Profile(data, env)); prev != "" {
			text = Chain(prev, input, env)
		}
	}
	if strings.TrimSpace(text) == "" {
		text = Line(data)
	}
	if text != "" {
		io.WriteString(stdout, text)
	}
	if posted != nil {
		if left := PostWait - time.Since(start); left > 0 {
			select {
			case <-posted:
			case <-time.After(left):
			}
		}
	}
	return 0
}

// Profile folder: CLAUDE_CONFIG_DIR, else the transcript path, else ".claude".
func Profile(data *ojson.Object, env func(string) string) string {
	if d := strings.TrimSpace(env("CLAUDE_CONFIG_DIR")); d != "" {
		return setup.SafeName(filepath.Base(strings.TrimRight(strings.ReplaceAll(d, `\`, "/"), "/")))
	}
	for _, part := range strings.Split(strings.ReplaceAll(ojson.Str(data, "transcript_path"), `\`, "/"), "/") {
		if strings.HasPrefix(strings.ToLower(part), ".claude") {
			return setup.SafeName(part)
		}
	}
	return ".claude"
}

// num: a JSON number only (not strings or bools).
func num(o *ojson.Object, key string) (float64, bool) {
	v, ok := o.Get(key)
	if !ok {
		return 0, false
	}
	switch v.(type) {
	case string, bool, nil, *ojson.Object, []any:
		return 0, false
	}
	f := ojson.Num(o, key, math.NaN())
	if math.IsNaN(f) || math.IsInf(f, 0) {
		return 0, false
	}
	return f, true
}

func ascii(s string, max int) string {
	var b strings.Builder
	for _, c := range s {
		if c >= 0x20 && c < 0x7f {
			b.WriteRune(c)
		}
		if b.Len() >= max {
			break
		}
	}
	return strings.TrimSpace(b.String())
}

func pct(v float64) int { return int(math.Round(math.Max(0, math.Min(100, v)))) }

// Ctx: context window used tokens, size, percent; ok false when the percent is unknown.
func Ctx(data *ojson.Object) (used, size int64, p int, hasUsed, hasSize, ok bool) {
	cw := ojson.Obj(data, "context_window")
	if cw == nil {
		return
	}
	if s, k := num(cw, "context_window_size"); k && s > 0 {
		size, hasSize = int64(math.Round(s)), true
	}
	if cu := ojson.Obj(cw, "current_usage"); cu != nil {
		var sum float64
		seen := false
		for _, k := range []string{"input_tokens", "cache_creation_input_tokens", "cache_read_input_tokens"} {
			if n, k2 := num(cu, k); k2 && n >= 0 {
				sum += n
				seen = true
			}
		}
		if seen {
			used, hasUsed = int64(math.Round(sum)), true
		}
	}
	if v, k := num(cw, "used_percentage"); k {
		p, ok = pct(v), true
	} else if hasUsed && hasSize {
		p, ok = pct(float64(used)*100/float64(size)), true
	}
	if ok && !hasUsed && hasSize {
		if v, k := num(cw, "used_percentage"); k {
			used, hasUsed = int64(math.Round(math.Max(0, v)*float64(size)/100)), true
		}
	}
	return
}

// window: one rate limit window as {"pct","resetsAt"}, nil when missing.
func window(data *ojson.Object, key string) *ojson.Object {
	src := ojson.Obj(ojson.Obj(data, "rate_limits"), key)
	v, ok := num(src, "used_percentage")
	if !ok {
		return nil
	}
	w := ojson.New("pct", pct(v))
	if at, k := num(src, "resets_at"); k && at > 0 {
		if at < 1e12 {
			at *= 1000
		}
		w.Set("resetsAt", int64(math.Round(at)))
	}
	return w
}

// UsageBody is the "Usage" hook event for the app, nil when there is nothing to send.
func UsageBody(data *ojson.Object) []byte {
	if data == nil {
		return nil
	}
	sid := ascii(ojson.Str(data, "session_id"), 80)
	o := ojson.New("hook_event_name", "Usage")
	if sid != "" {
		o.Set("session_id", sid)
	}
	if m := ascii(ojson.Str(ojson.Obj(data, "model"), "display_name"), 40); m != "" {
		o.Set("model", m)
	}
	if used, size, p, hu, hs, ok := Ctx(data); ok {
		c := ojson.New()
		if hu {
			c.Set("used", used)
		}
		if hs {
			c.Set("size", size)
		}
		c.Set("pct", p)
		o.Set("ctx", c)
	}
	if c, ok := num(ojson.Obj(data, "cost"), "total_cost_usd"); ok && c >= 0 {
		o.Set("cost", math.Round(c*10000)/10000)
	}
	quota := false
	for _, k := range []string{"five_hour", "seven_day"} {
		if w := window(data, k); w != nil {
			o.Set(k, w)
			quota = true
		}
	}
	if sid == "" && !quota {
		return nil
	}
	return ojson.Marshal(o)
}

// Line: own status line, "Opus 4.7 · ctx 42% · 5j 30% · 7h 12%".
func Line(data *ojson.Object) string {
	var parts []string
	if m := ascii(ojson.Str(ojson.Obj(data, "model"), "display_name"), 32); m != "" {
		parts = append(parts, m)
	}
	if _, _, p, _, _, ok := Ctx(data); ok {
		parts = append(parts, "ctx "+strconv.Itoa(p)+"%")
	}
	for i, k := range []string{"five_hour", "seven_day"} {
		if w := window(data, k); w != nil {
			parts = append(parts, []string{"5j ", "7h "}[i]+strconv.Itoa(int(ojson.Num(w, "pct", 0)))+"%")
		}
	}
	return strings.Join(parts, " · ")
}

// Chain runs the previous statusLine command with the same stdin; "" on failure or timeout.
func Chain(command string, input []byte, env func(string) string) string {
	ctx, cancel := context.WithTimeout(context.Background(), ChainWait)
	defer cancel()
	cmd := Shell(ctx, command, env)
	cmd.Env = append(os.Environ(), GuardEnv+"=1")
	cmd.Stdin = bytes.NewReader(input)
	var out capped
	cmd.Stdout = &out
	setup.HideWindow(cmd)
	// A child that keeps stdout open past the kill does not hold us
	cmd.WaitDelay = 200 * time.Millisecond
	if err := cmd.Run(); err != nil && ctx.Err() != nil {
		return ""
	}
	return out.b.String()
}

type capped struct{ b bytes.Buffer }

func (c *capped) Write(p []byte) (int, error) {
	if room := OutputCap - c.b.Len(); room > 0 {
		if len(p) > room {
			c.b.Write(p[:room])
		} else {
			c.b.Write(p)
		}
	}
	return len(p), nil
}

// Shell: the one Claude Code uses (Git Bash on Windows, else PowerShell; sh elsewhere).
func Shell(ctx context.Context, command string, env func(string) string) *exec.Cmd {
	if runtime.GOOS != "windows" {
		return exec.CommandContext(ctx, "/bin/sh", "-c", command)
	}
	if bash := GitBash(env); bash != "" {
		return exec.CommandContext(ctx, bash, "-c", command)
	}
	u := utf16.Encode([]rune(command))
	b := make([]byte, len(u)*2)
	for i, c := range u {
		b[2*i], b[2*i+1] = byte(c), byte(c>>8)
	}
	return exec.CommandContext(ctx, "powershell.exe", "-NoProfile", "-NonInteractive", "-EncodedCommand", base64.StdEncoding.EncodeToString(b))
}

func isFile(p string) bool { st, err := os.Stat(p); return err == nil && !st.IsDir() }

// GitBash finds bash.exe like Claude Code does; "" when none.
func GitBash(env func(string) string) string {
	if p := env("CLAUDE_CODE_GIT_BASH_PATH"); p != "" && isFile(p) {
		return p
	}
	for _, dir := range filepath.SplitList(env("PATH")) {
		dir = strings.TrimSpace(dir)
		if dir == "" || !isFile(filepath.Join(dir, "git.exe")) {
			continue
		}
		if b := filepath.Clean(filepath.Join(dir, "..", "bin", "bash.exe")); isFile(b) {
			return b
		}
	}
	for _, root := range []string{env("ProgramFiles"), env("ProgramFiles(x86)"), filepath.Join(env("LOCALAPPDATA"), "Programs")} {
		if root == "" || root == "Programs" {
			continue
		}
		if b := filepath.Join(root, "Git", "bin", "bash.exe"); isFile(b) {
			return b
		}
	}
	return ""
}
