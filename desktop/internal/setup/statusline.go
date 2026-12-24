// Adapted from Tepi (MIT): StatusSetup in Quota.cs.
package setup

import (
	"errors"
	"os"
	"path/filepath"
	"runtime"
	"strings"

	"agentbridge/internal/config"
	"agentbridge/internal/ojson"
)

// Claude Code statusLine per profile: ours replaces the user's one, which is kept in
// <config dir>/statusline.json and chained by "agent-bridge --ab-statusline"; "Lepas" puts it back.
// Same file and marker as the Windows build, so either build restores what the other stored.

// StatusFlag ends our statusLine command (any install path, either build).
const StatusFlag = "--ab-statusline"

// StoreDir holds statusline.json; tests point it at a temp dir.
var StoreDir = config.Dir

// HideWindow keeps a child process console hidden on Windows.
var HideWindow = hideWindow

func statusStore() string { return filepath.Join(StoreDir(), "statusline.json") }

// SafeName: profile key, lowercase [a-z0-9._-], max 40, else ".claude".
func SafeName(s string) string {
	var b strings.Builder
	for _, c := range strings.ToLower(s) {
		if (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '-' || c == '_' {
			b.WriteRune(c)
		}
		if b.Len() >= 40 {
			break
		}
	}
	if b.Len() == 0 {
		return ".claude"
	}
	return b.String()
}

// StatusCommand is the statusLine command for this program.
func StatusCommand() (string, error) {
	exe := Exe()
	if runtime.GOOS == "windows" {
		// Bash would expand these inside double quotes
		if strings.ContainsAny(exe, "$`") {
			return "", errors.New("pindahkan agent-bridge ke folder tanpa $ atau `")
		}
		return `"` + strings.ReplaceAll(exe, `\`, "/") + `" ` + StatusFlag, nil
	}
	return "'" + strings.ReplaceAll(exe, "'", `'\''`) + "' " + StatusFlag, nil
}

// IsOursStatus: a statusLine from either agent-bridge build.
func IsOursStatus(line any) bool {
	return strings.HasSuffix(strings.TrimSpace(ojson.Str(line, "command")), " "+StatusFlag)
}

func loadStatusStore() *ojson.Object {
	if o := Load(statusStore()); o != nil {
		return o
	}
	return ojson.New()
}

func saveStatusStore(o *ojson.Object) error {
	if o.Len() == 0 {
		if err := os.Remove(statusStore()); err != nil && !os.IsNotExist(err) {
			return err
		}
		return nil
	}
	if err := os.MkdirAll(StoreDir(), 0o700); err != nil {
		return err
	}
	return Save(statusStore(), o)
}

// statusInstall puts ours into one settings root (the old one is stored first).
func statusInstall(dir string, root *ojson.Object, cmd string) error {
	name := SafeName(filepath.Base(dir))
	store := loadStatusStore()
	cur, had := root.Get("statusLine")
	if !IsOursStatus(cur) {
		rec := ojson.New("had", had)
		if had {
			rec.Set("value", cur)
		}
		store.Set(name, rec)
		// Saved before settings.json changes
		if err := saveStatusStore(store); err != nil {
			return err
		}
	}
	mine := ojson.New("type", "command", "command", cmd)
	if old := ojson.Obj(ojson.Obj(store, name), "value"); old != nil {
		for _, k := range []string{"padding", "refreshInterval"} {
			if v, ok := old.Get(k); ok {
				mine.Set(k, v)
			}
		}
	}
	root.Set("statusLine", mine)
	return nil
}

// statusRemove puts back exactly what was there; true when root changed.
func statusRemove(dir string, root *ojson.Object, store *ojson.Object) bool {
	name := SafeName(filepath.Base(dir))
	rec := ojson.Obj(store, name)
	store.Delete(name)
	if root == nil {
		return false
	}
	cur, _ := root.Get("statusLine")
	if !IsOursStatus(cur) {
		return false
	}
	if v, ok := rec.Get("had"); ok && v == true {
		val, _ := rec.Get("value")
		root.Set("statusLine", val)
	} else {
		root.Delete("statusLine")
	}
	return true
}

// StatusPrevious: the user's own statusLine command for a profile, "" when none.
func StatusPrevious(profile string) string {
	v := ojson.Get(ojson.Obj(Load(statusStore()), profile), "value")
	if ojson.Str(v, "type") != "command" || IsOursStatus(v) {
		return ""
	}
	cmd := ojson.Str(v, "command")
	if strings.TrimSpace(cmd) == "" {
		return ""
	}
	return cmd
}

// TepiClaude: Tepi also hooks (or shows a status line in) one of the Claude profiles.
func TepiClaude() bool {
	for _, dir := range ClaudeProfiles() {
		root := Load(filepath.Join(dir, "settings.json"))
		if root == nil {
			continue
		}
		line := strings.ToLower(ojson.Str(ojson.Obj(root, "statusLine"), "command"))
		if strings.Contains(line, "tepi") && strings.Contains(line, "--statusline") {
			return true
		}
		hooks := hooksOf(root, false)
		for _, ev := range hooks.Keys() {
			for _, gr := range ojson.Arr(hooks, ev) {
				for _, h := range ojson.Arr(gr, "hooks") {
					if hs := ojson.Obj(h, "headers"); hs != nil && hs.Has("X-Tepi-Token") {
						return true
					}
					if strings.Contains(ojson.Str(h, "command"), "X-Tepi-Token") {
						return true
					}
				}
			}
		}
	}
	// Ours in front, Tepi's chained behind
	store := loadStatusStore()
	for _, k := range store.Keys() {
		c := strings.ToLower(ojson.Str(ojson.Obj(ojson.Obj(store, k), "value"), "command"))
		if strings.Contains(c, "tepi") && strings.Contains(c, "--statusline") {
			return true
		}
	}
	return false
}
