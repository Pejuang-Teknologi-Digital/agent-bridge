//go:build !windows

package autostart

import (
	"encoding/xml"
	"os"
	"path/filepath"
	"strings"
)

const label = "id.pejuangteknologi.agentbridge"

func plist() string {
	h, _ := os.UserHomeDir()
	return filepath.Join(h, "Library", "LaunchAgents", label+".plist")
}

func exe() string {
	p, _ := os.Executable()
	if r, err := filepath.EvalSymlinks(p); err == nil {
		p = r
	}
	return p
}

func esc(s string) string {
	var b strings.Builder
	xml.EscapeText(&b, []byte(s))
	return b.String()
}

func content() string {
	return `<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>` + label + `</string>
  <key>ProgramArguments</key><array><string>` + esc(exe()) + `</string><string>` + LoginFlag + `</string></array>
  <key>RunAtLoad</key><true/>
  <key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict>
  <key>ThrottleInterval</key><integer>30</integer>
  <key>ProcessType</key><string>Interactive</string>
</dict>
</plist>
`
}

func Enabled() bool {
	b, err := os.ReadFile(plist())
	return err == nil && string(b) == content()
}

func Set(on bool) error {
	if !on {
		err := os.Remove(plist())
		if os.IsNotExist(err) {
			return nil
		}
		return err
	}
	if err := os.MkdirAll(filepath.Dir(plist()), 0o755); err != nil {
		return err
	}
	return os.WriteFile(plist(), []byte(content()), 0o644)
}

// Refresh rewrites an existing entry that points at an old path or older arguments.
func Refresh() {
	if _, err := os.Stat(plist()); err == nil && !Enabled() {
		Set(true)
	}
}
