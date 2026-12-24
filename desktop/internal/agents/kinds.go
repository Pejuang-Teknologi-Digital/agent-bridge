// Package agents holds the agent adapter table, ported from Tepi's AgentKinds/AgentAdapters.
// Only the agents agent-bridge supports are kept: Codex CLI, Gemini CLI, and Claude Code
// (Claude Code on Windows/macOS uses http hooks; the "claude" kind here is for WSL/SSH).
package agents

import (
	"strings"
	"unicode"

	"agentbridge/internal/ojson"
)

// Hook maps one agent event to the bridge's (Claude Code) event name.
type Hook struct {
	Event, As string
	// Tool event: gets the matcher
	Tool bool
	// The agent waits for the bridge's answer on stdout
	Reply bool
	// Stdout the agent expects on success
	Pass string
}

// Kind is an adapter as data: file, shape, events.
type Kind struct {
	ID, Label, Tag string
	// Config file: <home>/<Dir>/<File>, or $HomeEnv/<File>
	Dir, File, HomeEnv string
	// Event map key; "" = events at root
	Group   string
	Matcher string
	// Command templates: $relay $reply $exe $id $ev
	Cmd, LinuxCmd string
	// Handler fields; "$cmd" "$timeout" filled in
	Handler         []any
	Timeout         int
	ReplyTimeout    int
	Present         []string
	NeedDir, Note   string
	KeepFile, Linux bool
	// Payload already in Claude Code's schema
	Native bool
	// No PostToolUse: count at PreToolUse
	TallyPre bool
	Hooks    []Hook
}

func (k *Kind) Hook(ev string) *Hook {
	for i := range k.Hooks {
		if k.Hooks[i].Event == ev {
			return &k.Hooks[i]
		}
	}
	return nil
}

func h(ev, as string) Hook { return Hook{Event: ev, As: as} }
func t(ev, as string) Hook { return Hook{Event: ev, As: as, Tool: true} }

// All kinds, menu order.
var All = []*Kind{
	{
		ID: "codex", Label: "Codex CLI", Tag: "Codex", Dir: ".codex", File: "hooks.json", HomeEnv: "CODEX_HOME",
		Group: "hooks", Matcher: "*", Present: []string{"cfgdir"}, NeedDir: "Folder Codex tidak ditemukan", Note: "percayai lewat /hooks di Codex",
		Cmd: "$relay$reply", LinuxCmd: "$exe $id$reply",
		Handler: []any{"type", "command", "command", "$cmd", "timeout", "$timeout"}, Timeout: 10, ReplyTimeout: 130,
		Native: true, TallyPre: true, Linux: true,
		Hooks: []Hook{h("SessionStart", "SessionStart"), h("UserPromptSubmit", "UserPromptSubmit"), t("PreToolUse", "PreToolUse"),
			{Event: "PermissionRequest", As: "PermissionRequest", Tool: true, Reply: true}, h("Stop", "Stop")},
	},
	{
		// Tepi monitors Gemini CLI only (no permission event it can answer); same here
		ID: "gemini", Label: "Gemini CLI", Tag: "Gemini", Dir: ".gemini", File: "settings.json", KeepFile: true,
		Group: "hooks", Matcher: ".*", Present: []string{"cfgfile", "cfgdir", "path:gemini"}, Note: "pantau saja · berlaku di sesi baru",
		Cmd: "$cmdc$relay --json", LinuxCmd: "$exe $id --json",
		Handler: []any{"name", "agent-bridge", "type", "command", "command", "$cmd", "timeout", "$timeout"}, Timeout: 5000, ReplyTimeout: 5000,
		Hooks: []Hook{h("SessionStart", "SessionStart"), h("BeforeAgent", "UserPromptSubmit"), t("BeforeTool", "PreToolUse"),
			t("AfterTool", "PostToolUse"), h("Notification", "Notification"), h("AfterAgent", "Stop"), h("SessionEnd", "SessionEnd")},
	},
	{
		// Command hooks for Claude Code inside WSL or over SSH
		ID: "claude", Label: "Claude Code", Tag: "Claude", Dir: ".claude", File: "settings.json", KeepFile: true,
		Group: "hooks", Native: true, Linux: true, Present: []string{"cfgdir"},
		Cmd: "$relay$reply", LinuxCmd: "$exe $id$reply",
		Handler: []any{"type", "command", "command", "$cmd", "timeout", "$timeout"}, Timeout: 10, ReplyTimeout: 130,
		Hooks: []Hook{h("UserPromptSubmit", "UserPromptSubmit"), {Event: "PreToolUse", As: "PreToolUse", Reply: true}, h("PostToolUse", "PostToolUse"),
			h("PostToolUseFailure", "PostToolUseFailure"), {Event: "PermissionRequest", As: "PermissionRequest", Reply: true},
			h("Notification", "Notification"), h("Stop", "Stop"), h("StopFailure", "StopFailure"), h("SessionEnd", "SessionEnd")},
	},
}

func Find(id string) *Kind {
	for _, k := range All {
		if k.ID == id {
			return k
		}
	}
	return nil
}

func TallyPre(id string) bool { k := Find(id); return k != nil && k.TallyPre }

// Tag is the short label on phone cards.
func Tag(id string) string {
	if k := Find(id); k != nil {
		return k.Tag
	}
	return "Claude"
}

// Pass is the stdout for a relayed event when the bridge said nothing.
func Pass(id, ev string) string {
	k := Find(id)
	if k == nil || ev == "" {
		return ""
	}
	if hk := k.Hook(ev); hk != nil {
		return hk.Pass
	}
	return ""
}

// Expand replaces $words once; values are never rescanned.
func Expand(template string, vars map[string]string) string {
	var b strings.Builder
	r := []rune(template)
	for i := 0; i < len(r); i++ {
		if r[i] == '$' {
			j := i + 1
			for j < len(r) && unicode.IsLetter(r[j]) {
				j++
			}
			if j > i+1 {
				if v, ok := vars[string(r[i+1:j])]; ok {
					b.WriteString(v)
					i = j - 1
					continue
				}
			}
		}
		b.WriteRune(r[i])
	}
	return b.String()
}

// Normalize turns another agent's event into Claude Code's schema; false = drop it.
func Normalize(agent string, name *string, session *string, d *ojson.Object) bool {
	k := Find(agent)
	if k == nil {
		return false
	}
	if k.Native {
		return true
	}
	hk := k.Hook(*name)
	if hk == nil {
		return false
	}
	*name = hk.As
	d.Set("hook_event_name", *name)
	return true
}
