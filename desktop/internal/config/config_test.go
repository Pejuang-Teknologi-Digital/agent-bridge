package config

import (
	"bytes"
	"os"
	"path/filepath"
	"testing"
)

func TestSettingsAndSecrets(t *testing.T) {
	dir := t.TempDir()
	t.Setenv("AGENT_BRIDGE_HOME", dir)
	s := Load()
	if s.Wait != 110 || !s.HoldAsks || s.ReplyWait != 600 {
		t.Fatal("defaults", s)
	}
	s.HookPort, s.RelayURL = 47123, "https://relay.example.com"
	if err := Save(s); err != nil {
		t.Fatal(err)
	}
	if l := Load(); l.HookPort != 47123 || l.RelayURL != s.RelayURL {
		t.Fatal(l)
	}
	secret := []byte("very secret relay key")
	if err := SaveSecret(SecretRelay, secret); err != nil {
		t.Fatal(err)
	}
	if got := LoadSecret(SecretRelay); !bytes.Equal(got, secret) {
		t.Fatal("round trip")
	}
	raw, _ := os.ReadFile(filepath.Join(dir, SecretRelay))
	if isWindows() && bytes.Contains(raw, secret) {
		t.Fatal("DPAPI blob must not hold plain text")
	}
	DeleteSecret(SecretRelay)
	if LoadSecret(SecretRelay) != nil {
		t.Fatal("delete")
	}
}
