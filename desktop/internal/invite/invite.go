// Package invite reads and makes team invite codes (same format as the Windows island, docs/protocol.md):
//
//	ab1- + base64url (no padding) of {"r":"https://relay.host[/path]","t":"<team code>"[,"n":"<team name>"]}
//
// A code carries the team code: whoever holds it may use the team relay. Never logged.
package invite

import (
	"bytes"
	"encoding/base64"
	"encoding/json"
	"errors"
	"regexp"
	"strings"
	"unicode"
	"unicode/utf8"

	"agentbridge/internal/phone"
)

const (
	Prefix  = "ab1-"
	textMax = 8192
	codeMax = 2048
	nameMax = 64
)

// Data is one decoded invite.
type Data struct {
	Relay string `json:"r"`
	Team  string `json:"t"`
	Name  string `json:"n,omitempty"`
}

// Reasons (Indonesian, shown as they are; same words as the Windows build)
var (
	ErrEmpty  = errors.New("Tempel kode undangan tim dulu.")
	ErrPrefix = errors.New("Ini bukan kode undangan Agent Bridge (harus diawali ab1-).")
	ErrLong   = errors.New("Kode undangan terlalu panjang.")
	ErrBroken = errors.New("Kode undangan rusak atau terpotong. Salin ulang seluruh kodenya.")
	ErrRelay  = errors.New("Alamat relay di kode undangan tidak valid (harus https://).")
	ErrTeam   = errors.New("Kode tim di kode undangan harus 8-128 karakter tanpa spasi.")
)

var token = regexp.MustCompile(`ab1-[A-Za-z0-9_\-]+={0,2}`)

// Find returns the ab1-… code inside any pasted text, or "".
func Find(text string) string {
	if len(text) > textMax {
		text = text[:textMax]
	}
	return token.FindString(text)
}

// TeamOK: the relay's X-Relay-Team rule (8-128 characters), printable ASCII without spaces.
func TeamOK(t string) bool {
	if len(t) < 8 || len(t) > 128 {
		return false
	}
	for i := 0; i < len(t); i++ {
		if t[i] < 0x21 || t[i] > 0x7e {
			return false
		}
	}
	return true
}

// Parse reads an invite from pasted text.
func Parse(text string) (Data, error) {
	t := strings.TrimSpace(text)
	if t == "" {
		return Data{}, ErrEmpty
	}
	code := Find(t)
	if code == "" {
		return Data{}, ErrPrefix
	}
	if len(code) > codeMax {
		return Data{}, ErrLong
	}
	raw, err := base64.RawURLEncoding.DecodeString(strings.TrimRight(code[len(Prefix):], "="))
	if err != nil || !utf8.Valid(raw) {
		return Data{}, ErrBroken
	}
	// Strings only: a number or object where a string belongs is a broken code
	var o map[string]any
	if json.Unmarshal(raw, &o) != nil || o == nil {
		return Data{}, ErrBroken
	}
	str := func(k string) (string, bool) { s, ok := o[k].(string); return s, ok }
	relay, ok := str("r")
	relay = strings.TrimRight(strings.TrimSpace(relay), "/")
	if !ok || !phone.RelayURLOK(relay) {
		return Data{}, ErrRelay
	}
	team, ok := str("t")
	team = strings.TrimSpace(team)
	if !ok || !TeamOK(team) {
		return Data{}, ErrTeam
	}
	name, _ := str("n")
	return Data{Relay: relay, Team: team, Name: cleanName(name)}, nil
}

// Encode makes the invite; "" when the relay address or team code would not pass Parse.
func Encode(relay, team, name string) string {
	d := Data{Relay: strings.TrimRight(strings.TrimSpace(relay), "/"), Team: strings.TrimSpace(team), Name: cleanName(name)}
	if !phone.RelayURLOK(d.Relay) || !TeamOK(d.Team) {
		return ""
	}
	var b bytes.Buffer
	e := json.NewEncoder(&b)
	// Same bytes as the Windows build: only what JSON needs is escaped
	e.SetEscapeHTML(false)
	if e.Encode(d) != nil {
		return ""
	}
	return Prefix + base64.RawURLEncoding.EncodeToString(bytes.TrimRight(b.Bytes(), "\n"))
}

func cleanName(s string) string {
	s = strings.Map(func(r rune) rune {
		if unicode.IsControl(r) {
			return -1
		}
		return r
	}, s)
	s = strings.TrimSpace(s)
	if r := []rune(s); len(r) > nameMax {
		s = strings.TrimSpace(string(r[:nameMax]))
	}
	return s
}
