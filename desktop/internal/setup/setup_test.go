package setup

import (
	"os"
	"path/filepath"
	"strings"
	"testing"

	"agentbridge/internal/agents"
	"agentbridge/internal/config"
	"agentbridge/internal/ojson"
)

// Every test runs against a temp home: the real ~/.claude, ~/.codex, ~/.gemini are never touched.
func fakeHome(t *testing.T) string {
	home := t.TempDir()
	Home = func() string { return home }
	Getenv = func(string) string { return "" }
	Exe = func() string { return filepath.Join(home, "bin", "agent-bridge.exe") }
	store := filepath.Join(home, "appdata")
	StoreDir = func() string { return store }
	t.Cleanup(func() {
		StoreDir = config.Dir
		Home = func() string { h, _ := os.UserHomeDir(); return h }
		Getenv = os.Getenv
	})
	return home
}

func write(t *testing.T, path, s string) {
	os.MkdirAll(filepath.Dir(path), 0o755)
	if err := os.WriteFile(path, []byte(s), 0o644); err != nil {
		t.Fatal(err)
	}
}

const userSettings = `{
  "model": "opus",
  "hooks": {
    "PreToolUse": [
      { "matcher": "Bash", "hooks": [ { "type": "command", "command": "my-own-hook" } ] }
    ]
  },
  "permissions": { "allow": ["Bash(ls:*)"] }
}`

func TestClaudeInstallRemove(t *testing.T) {
	home := fakeHome(t)
	main := filepath.Join(home, ".claude", "settings.json")
	write(t, main, userSettings)
	os.MkdirAll(filepath.Join(home, ".claude-work", "projects"), 0o755)
	os.MkdirAll(filepath.Join(home, ".claudex"), 0o755) // not a profile

	if ClaudeInstalled(47001, "tok") {
		t.Fatal("installed before install")
	}
	n, err := ClaudeInstall(47001, "tok")
	if err != nil || n != 2 {
		t.Fatal(n, err)
	}
	if !ClaudeInstalled(47001, "tok") || ClaudeInstalled(47002, "tok") {
		t.Fatal("installed check")
	}
	if b, _ := os.ReadFile(main + BackupSuffix); string(b) != userSettings {
		t.Fatal("backup must hold the original")
	}
	root := Load(main)
	if ojson.Str(root, "model") != "opus" || ojson.Obj(root, "permissions") == nil {
		t.Fatal("other settings lost")
	}
	pre := ojson.Arr(ojson.Obj(root, "hooks"), "PreToolUse")
	if len(pre) != 2 || ojson.Str(ojson.Arr(pre[0], "hooks")[0], "command") != "my-own-hook" {
		t.Fatal("user hook must stay first", ojson.String(pre))
	}
	ours := ojson.Arr(pre[1], "hooks")[0]
	if ojson.Str(ours, "type") != "http" || ojson.Str(ours, "url") != "http://127.0.0.1:47001/hook" || ojson.Str(ojson.Obj(ours, "headers"), "X-Bridge-Token") != "tok" || ojson.Num(ours, "timeout", 0) != 130 {
		t.Fatal(ojson.String(ours))
	}
	stop := ojson.Arr(ojson.Arr(ojson.Obj(root, "hooks"), "Stop")[0], "hooks")[0]
	if !strings.Contains(ojson.Str(stop, "command"), "curl -s -m 630 ") || ojson.Num(stop, "timeout", 0) != 640 {
		t.Fatal(ojson.String(stop))
	}
	// Re-install on a new port replaces ours, never duplicates
	ClaudeInstall(47005, "tok2")
	if len(ojson.Arr(ojson.Obj(Load(main), "hooks"), "PreToolUse")) != 2 {
		t.Fatal("duplicated")
	}
	// A Tepi hook in the same file is not ours
	root = Load(main)
	ojson.Obj(root, "hooks").Set("Notification", append(ojson.Arr(ojson.Obj(root, "hooks"), "Notification"),
		ojson.New("hooks", []any{ojson.New("type", "http", "url", "http://127.0.0.1:47821/hook", "headers", ojson.New("X-Tepi-Token", "t"))})))
	Save(main, root)

	if err := ClaudeRemove(); err != nil {
		t.Fatal(err)
	}
	root = Load(main)
	hooks := ojson.Obj(root, "hooks")
	if len(ojson.Arr(hooks, "PreToolUse")) != 1 || hooks.Has("Stop") || len(ojson.Arr(hooks, "Notification")) != 1 {
		t.Fatal("remove", ojson.String(hooks))
	}
	if ClaudeHasAny() {
		t.Fatal("leftovers")
	}
	// Second profile had no file: hooks gone, file kept with empty object
	if r := Load(filepath.Join(home, ".claude-work", "settings.json")); r == nil || r.Has("hooks") {
		t.Fatal("work profile")
	}
}

func TestCodexInstall(t *testing.T) {
	home := fakeHome(t)
	k := agents.Find("codex")
	if err := Install(k); err == nil {
		t.Fatal("no .codex folder must refuse")
	}
	os.MkdirAll(filepath.Join(home, ".codex"), 0o755)
	if !Present(k) {
		t.Fatal("present")
	}
	if err := Install(k); err != nil {
		t.Fatal(err)
	}
	file := filepath.Join(home, ".codex", "hooks.json")
	if !Installed(k, file, "") {
		t.Fatal("installed")
	}
	root := Load(file)
	perm := ojson.Arr(ojson.Obj(root, "hooks"), "PermissionRequest")[0]
	h := ojson.Arr(perm, "hooks")[0]
	cmd := ojson.Str(h, "command")
	if ojson.Str(perm, "matcher") != "*" || !strings.HasSuffix(cmd, " --ab-relay codex --reply") || ojson.Num(h, "timeout", 0) != 130 {
		t.Fatal(ojson.String(perm))
	}
	stop := ojson.Arr(ojson.Arr(ojson.Obj(root, "hooks"), "Stop")[0], "hooks")[0]
	if !strings.HasSuffix(ojson.Str(stop, "command"), " --ab-relay codex") || ojson.Num(stop, "timeout", 0) != 10 {
		t.Fatal(ojson.String(stop))
	}
	if err := Remove(k); err != nil {
		t.Fatal(err)
	}
	// Nothing else in the file: removed
	if exists(file) {
		t.Fatal("empty codex hooks.json should be deleted")
	}
}

func TestGeminiKeepsSettings(t *testing.T) {
	home := fakeHome(t)
	k := agents.Find("gemini")
	file := filepath.Join(home, ".gemini", "settings.json")
	write(t, file, `{"theme":"Dracula"}`)
	if err := Install(k); err != nil {
		t.Fatal(err)
	}
	h := ojson.Arr(ojson.Arr(ojson.Obj(Load(file), "hooks"), "BeforeTool")[0], "hooks")[0]
	if ojson.Str(h, "name") != "agent-bridge" || !strings.Contains(ojson.Str(h, "command"), "--ab-relay gemini --json") || ojson.Num(h, "timeout", 0) != 5000 {
		t.Fatal(ojson.String(h))
	}
	Remove(k)
	if r := Load(file); ojson.Str(r, "theme") != "Dracula" || r.Has("hooks") {
		t.Fatal(ojson.String(r))
	}
}

func TestWSL(t *testing.T) {
	home := fakeHome(t)
	root := filepath.Join(home, "wsl", "Ubuntu")
	WSLRoot = func(d string) string { return filepath.Join(home, "wsl", d) }
	WSLList = func() string { return "Ubuntu\r\ndocker-desktop\r\n" }
	Exe = func() string { return `C:\Tools\agent-bridge.exe` }
	write(t, filepath.Join(root, "etc", "wsl.conf"), "[user]\ndefault=budi\n")
	os.MkdirAll(filepath.Join(root, "home", "budi", ".claude"), 0o755)
	if d := Distros(); len(d) != 1 || d[0] != "Ubuntu" {
		t.Fatal(d)
	}
	names, err := WSLInstall("Ubuntu")
	if err != nil || names != "Claude Code" {
		t.Fatal(names, err)
	}
	f := filepath.Join(root, "home", "budi", ".claude", "settings.json")
	h := ojson.Arr(ojson.Arr(ojson.Obj(Load(f), "hooks"), "PermissionRequest")[0], "hooks")[0]
	if ojson.Str(h, "command") != "'/mnt/c/Tools/agent-bridge.exe' --ab-relay claude --reply" {
		t.Fatal(ojson.String(h))
	}
	if WSLStatus("Ubuntu") != "Claude Code" {
		t.Fatal("status")
	}
	WSLRemove("Ubuntu")
	if WSLStatus("Ubuntu") != "" {
		t.Fatal("removed")
	}
}

func TestSSHMake(t *testing.T) {
	home := fakeHome(t)
	dir, err := SSHMake(filepath.Join(home, "ssh"), 47010, "tok")
	if err != nil {
		t.Fatal(err)
	}
	if b, _ := os.ReadFile(filepath.Join(dir, ".agent-bridge", "ab-header")); string(b) != "X-Bridge-Token: tok\n" {
		t.Fatal(string(b))
	}
	sh, _ := os.ReadFile(filepath.Join(dir, ".agent-bridge", "ab-relay.sh"))
	if !strings.Contains(string(sh), "${AGENT_BRIDGE_PORT:-47010}") {
		t.Fatal("port")
	}
	h := ojson.Arr(ojson.Arr(ojson.Obj(Load(filepath.Join(dir, "hooks", ".claude", "settings.json")), "hooks"), "PreToolUse")[0], "hooks")[0]
	if ojson.Str(h, "command") != "sh ~/.agent-bridge/ab-relay.sh --ab-relay claude --reply" {
		t.Fatal(ojson.String(h))
	}
}
