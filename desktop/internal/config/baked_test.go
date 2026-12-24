package config

import "testing"

func TestBakedDefaults(t *testing.T) {
	t.Setenv("AGENT_BRIDGE_HOME", t.TempDir())
	s := Load()
	if Baked() || s.RelayOn || !s.LanOn || !s.QueueOn {
		t.Fatalf("plain build: %+v", s)
	}
	BakedRelayURL, BakedTeamCode = "https://relay.example.com", "short"
	defer func() { BakedRelayURL, BakedTeamCode = "", "" }()
	if Baked() {
		t.Fatal("team code under 8 chars must not count")
	}
	BakedTeamCode = "TIM-PEJUANG-2026"
	s = Load()
	if !Baked() || !s.RelayOn || s.RelayURL != BakedRelayURL || s.LanOn {
		t.Fatalf("team build: %+v", s)
	}
	// Saved choices win over the built-in defaults
	s.LanOn, s.RelayOn = true, false
	Save(s)
	if s = Load(); !s.LanOn || s.RelayOn {
		t.Fatalf("saved: %+v", s)
	}
}
