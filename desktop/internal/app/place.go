package app

import (
	"os"
	"path/filepath"
	"runtime"
	"strings"
)

// notInstalled: on macOS the app runs from the disk image, a translocated copy (opened straight
// from Downloads) or outside an Applications folder. Agent hooks store this path, so it must be stable.
func notInstalled() bool {
	if runtime.GOOS != "darwin" {
		return false
	}
	p, err := os.Executable()
	if err != nil {
		return false
	}
	if r, err := filepath.EvalSymlinks(p); err == nil {
		p = r
	}
	return strings.Contains(p, "/AppTranslocation/") || strings.HasPrefix(p, "/Volumes/") ||
		!strings.Contains(p, "/Applications/")
}
