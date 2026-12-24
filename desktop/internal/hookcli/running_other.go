//go:build !windows

package hookcli

import (
	"os"
	"path/filepath"
	"syscall"

	"agentbridge/internal/config"
)

// Refused loopback connects fail at once on Unix: just try.
func running() bool { return true }

var lock *os.File

// Hold takes an flock on the config dir for the app's lifetime; false when another instance runs.
func Hold() bool {
	os.MkdirAll(config.Dir(), 0o700)
	f, err := os.OpenFile(filepath.Join(config.Dir(), "app.lock"), os.O_CREATE|os.O_RDWR, 0o600)
	if err != nil {
		return true
	}
	if err := syscall.Flock(int(f.Fd()), syscall.LOCK_EX|syscall.LOCK_NB); err != nil {
		f.Close()
		return false
	}
	lock = f
	return true
}
