package app

import (
	"os"
	"path/filepath"
	"strings"
	"testing"

	"agentbridge/internal/config"
	"agentbridge/internal/invite"
)

func TestJoinSetsConfig(t *testing.T) {
	dir := t.TempDir()
	t.Setenv("AGENT_BRIDGE_HOME", dir)
	if s := config.Load(); s.RelayOn || !s.LanOn {
		t.Fatalf("plain defaults: %+v", s)
	}
	if teamCode() != "" || invite.Encode(config.Load().RelayURL, teamCode(), "") != "" {
		t.Fatal("no invite before relay and team code are set")
	}
	if err := Join("ab1-abcde"); err == nil || config.Load().RelayOn {
		t.Fatal("bad invite must change nothing")
	}
	code := invite.Encode("https://relay.example.com", "tim-pejuang-01", "Tim Inti")
	if err := Join("kode tim: " + code + " (rahasia)"); err != nil {
		t.Fatal(err)
	}
	s := config.Load()
	if !s.RelayOn || s.RelayURL != "https://relay.example.com" || s.TeamName != "Tim Inti" || s.LanOn {
		t.Fatalf("joined: %+v", s)
	}
	if teamCode() != "tim-pejuang-01" {
		t.Fatal("team code not stored")
	}
	raw, _ := os.ReadFile(filepath.Join(dir, "config.json"))
	if strings.Contains(string(raw), "tim-pejuang") {
		t.Fatal("team code must not be in config.json")
	}
	// The running app shares the joined settings and makes the same invite
	a := &App{S: config.Load()}
	if got := a.InviteCode(); got != code {
		t.Fatalf("invite: %s", got)
	}
	// Wi-Fi turned on by hand stays on through a later join
	s.LanOn, s.LanChosen = true, true
	config.Save(s)
	if err := Join(invite.Encode("https://relay.example.com", "tim-pejuang-01", "")); err != nil {
		t.Fatal(err)
	}
	if s = config.Load(); !s.LanOn || s.TeamName != "" {
		t.Fatalf("lan chosen: %+v", s)
	}
}

func TestMergeJoined(t *testing.T) {
	cur := config.Settings{HookPort: 4000, LanOn: true, ReplyOn: true}
	got := mergeJoined(cur, config.Settings{RelayOn: true, RelayURL: "https://r.example.com", TeamName: "X", HookPort: 1})
	if got.HookPort != 4000 || !got.ReplyOn || got.LanOn || !got.RelayOn || got.RelayURL != "https://r.example.com" || got.TeamName != "X" {
		t.Fatalf("%+v", got)
	}
}
