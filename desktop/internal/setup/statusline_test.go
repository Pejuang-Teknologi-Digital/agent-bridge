package setup

import (
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"

	"agentbridge/internal/ojson"
)

// Written in the same 2-space format Save uses: "Lepas" must give back these exact bytes
const withStatus = `{
  "model": "opus",
  "statusLine": {
    "type": "command",
    "command": "~/.claude/my-line.sh --x 1",
    "padding": 0,
    "refreshInterval": 5
  },
  "theme": "dark"
}
`

const tepiStatus = `{
  "statusLine": {
    "type": "command",
    "command": "\"C:/Tepi/Tepi.exe\" --statusline"
  }
}
`

func TestStatusLineLinkRestore(t *testing.T) {
	home := fakeHome(t)
	main := filepath.Join(home, ".claude", "settings.json")
	work := filepath.Join(home, ".claude-kerja", "settings.json")
	tepi := filepath.Join(home, ".claude-tepi", "settings.json")
	bare := filepath.Join(home, ".claude-bare", "settings.json")
	write(t, main, withStatus)
	write(t, work, "{\n  \"model\": \"sonnet\"\n}\n")
	write(t, tepi, tepiStatus)
	os.MkdirAll(filepath.Join(home, ".claude-bare", "projects"), 0o755)

	if _, err := ClaudeInstall(47001, "tok"); err != nil {
		t.Fatal(err)
	}
	if !ClaudeInstalled(47001, "tok") {
		t.Fatal("installed")
	}
	cmd, _ := StatusCommand()
	for _, f := range []string{main, work, tepi, bare} {
		line := ojson.Obj(Load(f), "statusLine")
		if !IsOursStatus(line) || ojson.Str(line, "command") != cmd {
			t.Fatal(f, ojson.String(line))
		}
	}
	if !strings.HasSuffix(cmd, `agent-bridge.exe`+wantQuote()+` --ab-statusline`) {
		t.Fatal(cmd)
	}
	// padding/refreshInterval kept from the user's line
	if l := ojson.Obj(Load(main), "statusLine"); ojson.Num(l, "padding", -1) != 0 || ojson.Num(l, "refreshInterval", 0) != 5 {
		t.Fatal(ojson.String(l))
	}
	// Previous lines stored per profile, Tepi's too (chained, never ours)
	if p := StatusPrevious(".claude"); p != "~/.claude/my-line.sh --x 1" {
		t.Fatal(p)
	}
	if p := StatusPrevious(".claude-tepi"); p != `"C:/Tepi/Tepi.exe" --statusline` {
		t.Fatal(p)
	}
	if StatusPrevious(".claude-kerja") != "" {
		t.Fatal("kerja had none")
	}
	if !TepiClaude() {
		t.Fatal("Tepi line chained behind ours must be noticed")
	}
	// Re-link (new port) keeps the stored line, never stores ours
	ClaudeInstall(47002, "tok")
	if p := StatusPrevious(".claude"); p != "~/.claude/my-line.sh --x 1" {
		t.Fatal("relink lost the stored line:", p)
	}
	// Statusline gone by hand: not installed any more
	root := Load(work)
	root.Delete("statusLine")
	Save(work, root)
	if ClaudeInstalled(47002, "tok") {
		t.Fatal("hooks without statusLine are not linked")
	}
	ClaudeInstall(47002, "tok")

	if err := ClaudeRemove(); err != nil {
		t.Fatal(err)
	}
	if b, _ := os.ReadFile(main); string(b) != withStatus {
		t.Fatalf("not restored exactly:\n%s", b)
	}
	if b, _ := os.ReadFile(tepi); string(b) != tepiStatus {
		t.Fatalf("Tepi line not restored:\n%s", b)
	}
	if r := Load(work); r.Has("statusLine") || ojson.Str(r, "model") != "sonnet" {
		t.Fatal("had=false: key removed", ojson.String(r))
	}
	if r := Load(bare); r.Has("statusLine") {
		t.Fatal(ojson.String(r))
	}
	if exists(statusStore()) {
		t.Fatal("empty store must be deleted")
	}
	if ClaudeHasAny() {
		t.Fatal("leftovers")
	}
}

func TestStatusLineNotOurs(t *testing.T) {
	for _, c := range []string{`"C:/Tepi/Tepi.exe" --statusline`, `ccusage statusline`, ``} {
		if IsOursStatus(ojson.New("command", c)) {
			t.Fatal(c)
		}
	}
	for _, c := range []string{`"C:/Users/u/AppData/Local/Programs/AgentBridge/AgentBridge.exe" --ab-statusline`, `'/Applications/AgentBridge.app/Contents/MacOS/agent-bridge' --ab-statusline `} {
		if !IsOursStatus(ojson.New("command", c)) {
			t.Fatal(c)
		}
	}
	if SafeName("") != ".claude" || SafeName(".Claude-Kerja Baru!") != ".claude-kerjabaru" {
		t.Fatal(SafeName(".Claude-Kerja Baru!"))
	}
}

func TestTepiHooksNoticed(t *testing.T) {
	home := fakeHome(t)
	write(t, filepath.Join(home, ".claude", "settings.json"), `{"hooks":{"Stop":[{"hooks":[{"type":"command","command":"curl -H 'X-Tepi-Token: x' http://127.0.0.1:47821/hook"}]}]}}`)
	if !TepiClaude() {
		t.Fatal("tepi hook")
	}
	write(t, filepath.Join(home, ".claude", "settings.json"), `{}`)
	if TepiClaude() {
		t.Fatal("no tepi")
	}
}

func wantQuote() string {
	if runtime.GOOS == "windows" {
		return `"`
	}
	return `'`
}
