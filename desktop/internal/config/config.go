// Package config keeps settings in the OS user config dir and secrets in a protected store.
//
//	Windows: %APPDATA%\agent-bridge          secrets: DPAPI (CurrentUser) blobs
//	macOS:   ~/Library/Application Support/agent-bridge   secrets: files with mode 0600
//
// AGENT_BRIDGE_HOME overrides the folder (tests, portable use).
package config

import (
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"sync"
)

const AppName = "agent-bridge"

// Settings is config.json. The hook token is not a secret worth a vault: it is also written
// into the agents' own hook files in plain text (as Tepi does).
type Settings struct {
	HookPort  int    `json:"hookPort"`
	HookToken string `json:"hookToken"`
	PhonePort int    `json:"phonePort"`
	// Seconds an approval waits for the phone before the terminal asks (Tepi agent.wait)
	Wait int `json:"wait"`
	// Hold AskUserQuestion/ExitPlanMode at PreToolUse (Tepi agent.ask.pre)
	HoldAsks bool `json:"holdAsks"`
	// Reply to a finished Claude Code turn from the phone (Tepi agent.reply), on by default (a missing key = on)
	ReplyOn   bool `json:"replyOn"`
	ReplyWait int  `json:"replyWait"`
	// Commands queued from the phone go to Claude Code at its next Stop
	QueueOn bool `json:"queueOn"`
	// Claude Code sessions that started before this app: transcript tails, read-only, local
	Discover bool `json:"discover"`
	// Phone chat page: the session transcript, read-only, sent sealed (protocol 5)
	ChatOn   bool   `json:"chatOn"`
	RelayOn  bool   `json:"relayOn"`
	RelayURL string `json:"relayUrl"`
	// Also listen on the local Wi-Fi (LAN). Off after joining a team relay, unless LanChosen.
	LanOn bool `json:"lanOn"`
	// The Wi-Fi switch was set by hand: joining a team relay leaves it as it is
	LanChosen bool `json:"lanChosen,omitempty"`
	// Team name from the invite code, display only
	TeamName string `json:"teamName,omitempty"`
	// First-run defaults (autostart) were applied
	SetupDone bool `json:"setupDone"`
	// WSL distros with hooks installed
	WSL []string `json:"wsl,omitempty"`
}

var mu sync.Mutex

// Dir is the config folder, created on demand.
func Dir() string {
	if d := os.Getenv("AGENT_BRIDGE_HOME"); d != "" {
		return d
	}
	base, err := os.UserConfigDir()
	if err != nil {
		base = os.TempDir()
	}
	return filepath.Join(base, AppName)
}

// TestMode: AGENT_BRIDGE_HOME set (tests, portable copies): no scanning of the real home
func TestMode() bool { return os.Getenv("AGENT_BRIDGE_HOME") != "" }

func file() string { return filepath.Join(Dir(), "config.json") }

func defaults() Settings {
	s := Settings{Wait: 110, HoldAsks: true, ReplyOn: true, ReplyWait: 600, QueueOn: true, Discover: true, ChatOn: true, LanOn: true}
	// Team build: relay on and prefilled, relay only
	if Baked() {
		s.RelayOn, s.RelayURL, s.LanOn = true, BakedRelayURL, false
	}
	return s
}

// Load reads config.json; missing fields keep defaults.
func Load() Settings {
	mu.Lock()
	defer mu.Unlock()
	s := defaults()
	if b, err := os.ReadFile(file()); err == nil {
		json.Unmarshal(b, &s)
	}
	return s
}

// Save writes config.json atomically.
func Save(s Settings) error {
	mu.Lock()
	defer mu.Unlock()
	if err := os.MkdirAll(Dir(), 0o700); err != nil {
		return err
	}
	b, _ := json.MarshalIndent(s, "", "  ")
	return writeAtomic(file(), b, 0o600)
}

func writeAtomic(path string, data []byte, mode os.FileMode) error {
	tmp := path + ".tmp"
	if err := os.WriteFile(tmp, data, mode); err != nil {
		return err
	}
	return os.Rename(tmp, path)
}

// NewToken: 24 random bytes, hex.
func NewToken() string {
	b := make([]byte, 24)
	rand.Read(b)
	return hex.EncodeToString(b)
}

// Secret names
const (
	SecretPhone = "phone.key"
	SecretRelay = "relay.secret"
	SecretTeam  = "relay.team"
)

func secretPath(name string) string { return filepath.Join(Dir(), name) }

// SaveSecret protects and stores a secret.
func SaveSecret(name string, data []byte) error {
	if err := os.MkdirAll(Dir(), 0o700); err != nil {
		return err
	}
	blob, err := protect(data)
	if err != nil {
		return err
	}
	return writeAtomic(secretPath(name), blob, 0o600)
}

// LoadSecret returns nil when missing or unreadable.
func LoadSecret(name string) []byte {
	blob, err := os.ReadFile(secretPath(name))
	if err != nil {
		return nil
	}
	data, err := unprotect(blob)
	if err != nil {
		return nil
	}
	return data
}

func DeleteSecret(name string) {
	os.Remove(secretPath(name))
	os.Remove(secretPath(name) + ".tmp")
}

var errProtect = errors.New("secret store failed")
