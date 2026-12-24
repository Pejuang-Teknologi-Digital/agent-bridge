package setup

import (
	"errors"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"

	"agentbridge/internal/agents"
	"agentbridge/internal/ojson"
)

// Command-based agents (Codex CLI, Gemini CLI; Claude Code in WSL/SSH): the hook runs
// "agent-bridge --ab-relay <agent>", which forwards stdin to the loopback hook server.

// Exe is this program's path as hooks should call it; tests replace it.
var Exe = func() string {
	p, err := os.Executable()
	if err != nil {
		return "agent-bridge"
	}
	if r, err := filepath.EvalSymlinks(p); err == nil {
		p = r
	}
	return p
}

// QuotedExe: Windows prefers an 8.3 path (no quotes for Codex); else quotes.
func QuotedExe() string {
	p := Exe()
	if !strings.ContainsAny(p, " '\"") {
		return p
	}
	if runtime.GOOS == "windows" {
		if s := shortPath(p); s != "" && !strings.Contains(s, " ") {
			return s
		}
		return `"` + p + `"`
	}
	return "'" + strings.ReplaceAll(p, "'", `'\''`) + "'"
}

// ConfigFile is <home>/<Dir>/<File>, or $HomeEnv/<File>.
func ConfigFile(k *agents.Kind) string {
	if k.HomeEnv != "" {
		if ch := Getenv(k.HomeEnv); ch != "" {
			return filepath.Join(ch, k.File)
		}
	}
	return filepath.Join(Home(), filepath.FromSlash(k.Dir), k.File)
}

// Present: the agent looks installed here.
func Present(k *agents.Kind) bool {
	f := ConfigFile(k)
	for _, p := range k.Present {
		switch {
		case p == "cfgdir" && isDir(filepath.Dir(f)):
			return true
		case p == "cfgfile" && exists(f):
			return true
		case strings.HasPrefix(p, "path:"):
			if _, err := exec.LookPath(p[5:]); err == nil {
				return true
			}
		}
	}
	return false
}

// Command fills a kind's template. linux != "": the relay prefix used inside WSL/SSH.
func Command(k *agents.Kind, h *agents.Hook, linux string) string {
	tpl, exe, cmdc := k.Cmd, QuotedExe(), ""
	if linux != "" {
		tpl, exe = k.LinuxCmd, linux
	} else if runtime.GOOS == "windows" {
		cmdc = "cmd /c "
	}
	reply := ""
	if h.Reply {
		reply = " --reply"
	}
	return agents.Expand(tpl, map[string]string{
		"exe": exe, "id": k.ID, "ev": h.Event, "relay": exe + " " + RelayFlag + " " + k.ID, "reply": reply, "cmdc": cmdc,
	})
}

func handler(k *agents.Kind, h *agents.Hook, linux string) *ojson.Object {
	d := ojson.New()
	for i := 0; i+1 < len(k.Handler); i += 2 {
		v := k.Handler[i+1]
		switch v {
		case "$cmd":
			v = Command(k, h, linux)
		case "$timeout":
			if h.Reply {
				v = k.ReplyTimeout
			} else {
				v = k.Timeout
			}
		}
		d.Set(k.Handler[i].(string), v)
	}
	return d
}

// RelayFlag marks agent-bridge hook commands (Tepi uses --relay, so neither touches the other's hooks).
const RelayFlag = "--ab-relay"

// isOurs: our relay command for this agent, from any install location.
func isOurs(h any, id string) bool {
	return strings.Contains(ojson.Str(h, "command"), " "+RelayFlag+" "+id)
}

func events(k *agents.Kind, root *ojson.Object) *ojson.Object {
	if k.Group == "" {
		return root
	}
	return ojson.Obj(root, k.Group)
}

// Installed: every hook of the kind is in place with the current command.
func Installed(k *agents.Kind, file, linux string) bool {
	root := Load(file)
	if root == nil {
		return false
	}
	evs := events(k, root)
	if evs == nil {
		return false
	}
	for i := range k.Hooks {
		h := &k.Hooks[i]
		found := false
		for _, item := range ojson.Arr(evs, h.Event) {
			for _, x := range ojson.Arr(item, "hooks") {
				if ojson.Str(x, "command") == Command(k, h, linux) {
					found = true
				}
			}
		}
		if !found {
			return false
		}
	}
	return true
}

// Install writes the hooks for one agent on this machine.
func Install(k *agents.Kind) error {
	file := ConfigFile(k)
	if k.NeedDir != "" && !isDir(filepath.Dir(file)) {
		return errors.New(k.NeedDir)
	}
	if runtime.GOOS == "windows" && strings.ContainsAny(QuotedExe(), "&|<>^%") {
		return errors.New("pindahkan agent-bridge.exe ke folder tanpa & | < > ^ %")
	}
	return Write(k, file, "")
}

// Write adds (or refreshes) the kind's hooks in file.
func Write(k *agents.Kind, file, linux string) error {
	if err := os.MkdirAll(filepath.Dir(file), 0o755); err != nil {
		return err
	}
	root := ojson.New()
	if exists(file) {
		if root = Load(file); root == nil {
			return errors.New(filepath.Base(file) + " tidak terbaca")
		}
	}
	if err := Backup(file); err != nil {
		return err
	}
	hooks := events(k, root)
	if hooks == nil {
		hooks = ojson.New()
		root.Set(k.Group, hooks)
	}
	for i := range k.Hooks {
		h := &k.Hooks[i]
		groups := strip(k, hooks, h.Event)
		entry := ojson.New()
		if h.Tool && k.Matcher != "" {
			entry.Set("matcher", k.Matcher)
		}
		entry.Set("hooks", []any{handler(k, h, linux)})
		hooks.Set(h.Event, append(groups, entry))
	}
	return Save(file, root)
}

// Remove takes the kind's hooks out of its file on this machine.
func Remove(k *agents.Kind) error { return Erase(k, ConfigFile(k)) }

// Erase removes the kind's hooks from file; a file left with nothing is deleted unless shared.
func Erase(k *agents.Kind, file string) error {
	root := Load(file)
	if root == nil {
		return nil
	}
	hooks := events(k, root)
	if hooks == nil {
		return nil
	}
	if err := Backup(file); err != nil {
		return err
	}
	for i := range k.Hooks {
		h := &k.Hooks[i]
		if !hooks.Has(h.Event) {
			continue
		}
		groups := strip(k, hooks, h.Event)
		if len(groups) == 0 {
			hooks.Delete(h.Event)
		} else {
			hooks.Set(h.Event, groups)
		}
	}
	if hooks.Len() == 0 && k.Group != "" {
		root.Delete(k.Group)
	}
	// Leave shared settings files in place
	if root.Len() == 0 && !k.KeepFile {
		return os.Remove(file)
	}
	return Save(file, root)
}

func strip(k *agents.Kind, hooks *ojson.Object, ev string) []any {
	kept := []any{}
	for _, gr := range ojson.Arr(hooks, ev) {
		ours := false
		for _, x := range ojson.Arr(gr, "hooks") {
			if isOurs(x, k.ID) {
				ours = true
			}
		}
		if !ours {
			kept = append(kept, gr)
		}
	}
	return kept
}
