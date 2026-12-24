package setup

import (
	"errors"
	"os"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"

	"agentbridge/internal/core"
	"agentbridge/internal/ojson"
)

// Claude Code on this machine: http hooks in every profile (~/.claude and ~/.claude-*).

var claudeEvents = []string{"UserPromptSubmit", "PreToolUse", "PostToolUse", "PostToolUseFailure", "PermissionRequest", "Notification", "Stop", "StopFailure", "SessionEnd"}

func hookURL(port int) string { return "http://127.0.0.1:" + strconv.Itoa(port) + "/hook" }

// ClaudeProfiles lists Claude Code config folders.
func ClaudeProfiles() []string {
	home := Home()
	var list []string
	entries, err := os.ReadDir(home)
	if err != nil {
		return list
	}
	for _, e := range entries {
		name := e.Name()
		if !e.IsDir() || (name != ".claude" && !strings.HasPrefix(name, ".claude-")) {
			continue
		}
		dir := filepath.Join(home, name)
		if exists(filepath.Join(dir, "settings.json")) || isDir(filepath.Join(dir, "projects")) {
			list = append(list, dir)
		}
	}
	return list
}

// ClaudeHandler is the hook entry for one event.
// Stop/StopFailure/SessionEnd use curl (silent when the app is down); Stop may wait for a phone reply.
func ClaudeHandler(ev string, port int, token string) *ojson.Object {
	if ev == "Stop" || ev == "StopFailure" || ev == "SessionEnd" {
		stop := ev == "Stop"
		max, timeout := 3, 5
		if stop {
			max, timeout = core.CurlMax, core.StopHookTimeout
		}
		cmd := "curl -s -m " + strconv.Itoa(max) + " -H 'Expect:' -H '" + core.TokenHeader + ": " + token + "' -H 'Content-Type: application/json' --data-binary @- " + hookURL(port) + "; exit 0"
		h := ojson.New("type", "command")
		// Claude Code on Windows runs hooks in Git Bash
		if runtime.GOOS == "windows" {
			h.Set("shell", "bash")
		}
		h.Set("command", cmd)
		h.Set("timeout", timeout)
		return h
	}
	timeout := 5
	// PreToolUse: only AskUserQuestion/ExitPlanMode are held, the rest answer at once
	if ev == "PermissionRequest" || ev == "PreToolUse" {
		timeout = 130
	}
	return ojson.New("type", "http", "url", hookURL(port), "headers", ojson.New(core.TokenHeader, token), "timeout", timeout)
}

// isOursClaude: any agent-bridge handler (any port), found by its token header.
func isOursClaude(h any) bool {
	if hs := ojson.Obj(h, "headers"); hs != nil && hs.Has(core.TokenHeader) {
		return true
	}
	return strings.Contains(ojson.Str(h, "command"), core.TokenHeader+":")
}

func hooksOf(root *ojson.Object, create bool) *ojson.Object {
	h := ojson.Obj(root, "hooks")
	if h == nil {
		h = ojson.New()
		if create {
			root.Set("hooks", h)
		}
	}
	return h
}

func stripClaude(hooks *ojson.Object, ev string) []any {
	kept := []any{}
	v, _ := hooks.Get(ev)
	list, _ := v.([]any)
	for _, gr := range list {
		ours := false
		for _, h := range ojson.Arr(gr, "hooks") {
			if isOursClaude(h) {
				ours = true
			}
		}
		if !ours {
			kept = append(kept, gr)
		}
	}
	return kept
}

func hasOursClaude(root *ojson.Object, port int, token string) bool {
	hooks := hooksOf(root, false)
	for _, ev := range claudeEvents {
		v, ok := hooks.Get(ev)
		if !ok {
			return false
		}
		found := false
		list, _ := v.([]any)
		for _, gr := range list {
			for _, h := range ojson.Arr(gr, "hooks") {
				if isOursClaude(h) && ojson.String(h) == ojson.String(ClaudeHandler(ev, port, token)) {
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

// ClaudeInstalled: every profile has current hooks for this port and token.
func ClaudeInstalled(port int, token string) bool {
	profiles := ClaudeProfiles()
	if len(profiles) == 0 {
		return false
	}
	for _, dir := range profiles {
		root := Load(filepath.Join(dir, "settings.json"))
		if root == nil || !hasOursClaude(root, port, token) || !IsOursStatus(ojson.Get(root, "statusLine")) {
			return false
		}
	}
	return true
}

// ClaudeInstall writes hooks into every profile; returns the profile count.
func ClaudeInstall(port int, token string) (int, error) {
	cmd, err := StatusCommand()
	if err != nil {
		return 0, err
	}
	done := 0
	for _, dir := range ClaudeProfiles() {
		file := filepath.Join(dir, "settings.json")
		root := ojson.New()
		if exists(file) {
			if root = Load(file); root == nil {
				return done, errors.New("settings.json di " + filepath.Base(dir) + " tidak terbaca")
			}
		}
		if err := Backup(file); err != nil {
			return done, err
		}
		hooks := hooksOf(root, true)
		for _, ev := range claudeEvents {
			groups := stripClaude(hooks, ev)
			groups = append(groups, ojson.New("hooks", []any{ClaudeHandler(ev, port, token)}))
			hooks.Set(ev, groups)
		}
		// Status line too (model, context, quota); the user's own one is kept and chained
		if err := statusInstall(dir, root, cmd); err != nil {
			return done, err
		}
		if err := Save(file, root); err != nil {
			return done, err
		}
		done++
	}
	if done == 0 {
		return 0, errors.New("profil Claude Code tidak ditemukan")
	}
	return done, nil
}

// ClaudeRemove takes agent-bridge hooks out of every profile.
func ClaudeRemove() error {
	store := loadStatusStore()
	defer saveStatusStore(store)
	for _, dir := range ClaudeProfiles() {
		file := filepath.Join(dir, "settings.json")
		root := Load(file)
		changed := statusRemove(dir, root, store)
		if root == nil {
			continue
		}
		hooks := hooksOf(root, false)
		for _, ev := range claudeEvents {
			if !hooks.Has(ev) {
				continue
			}
			before := len(ojson.Arr(hooks, ev))
			groups := stripClaude(hooks, ev)
			if len(groups) == before {
				continue
			}
			changed = true
			if len(groups) == 0 {
				hooks.Delete(ev)
			} else {
				hooks.Set(ev, groups)
			}
		}
		if !changed {
			continue
		}
		if err := Backup(file); err != nil {
			return err
		}
		if hooks.Len() == 0 {
			root.Delete("hooks")
		}
		if err := Save(file, root); err != nil {
			return err
		}
	}
	return nil
}

// ClaudeHasAny: some profile has agent-bridge hooks (maybe stale).
func ClaudeHasAny() bool {
	for _, dir := range ClaudeProfiles() {
		root := Load(filepath.Join(dir, "settings.json"))
		if IsOursStatus(ojson.Get(root, "statusLine")) {
			return true
		}
		hooks := hooksOf(root, false)
		for _, ev := range claudeEvents {
			if len(stripClaude(hooks, ev)) != len(ojson.Arr(hooks, ev)) {
				return true
			}
		}
	}
	return false
}
