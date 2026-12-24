// Package setup installs and removes agent-bridge hooks in the agents' config files.
// It only runs when the user clicks "Hubungkan"/"Lepas" (ported from Tepi's HookSetup/AgentSetup).
package setup

import (
	"io"
	"os"
	"path/filepath"
	"runtime"
	"strings"

	"agentbridge/internal/ojson"
)

// BackupSuffix: one copy of the original file, made before the first change.
const BackupSuffix = ".bak-agent-bridge"

// Home is the user's home folder; tests point it at a temp dir.
var Home = func() string {
	h, _ := os.UserHomeDir()
	return h
}

// Getenv is os.Getenv; tests replace it so CODEX_HOME etc. never leak in.
var Getenv = os.Getenv

// Load reads a JSON object; nil when missing or unreadable.
func Load(file string) *ojson.Object {
	b, err := os.ReadFile(file)
	if err != nil {
		return nil
	}
	b = []byte(strings.TrimPrefix(string(b), "\ufeff"))
	return ojson.ParseObject(b)
}

func Backup(file string) error {
	bak := file + BackupSuffix
	if _, err := os.Stat(file); err != nil {
		return nil
	}
	if _, err := os.Stat(bak); err == nil {
		return nil
	}
	return copyFile(file, bak)
}

func copyFile(from, to string) error {
	in, err := os.Open(from)
	if err != nil {
		return err
	}
	defer in.Close()
	out, err := os.OpenFile(to, os.O_CREATE|os.O_WRONLY|os.O_TRUNC, 0o600)
	if err != nil {
		return err
	}
	if _, err := io.Copy(out, in); err != nil {
		out.Close()
		return err
	}
	return out.Close()
}

// Save writes two-space JSON through a temp file.
func Save(file string, root *ojson.Object) error {
	data := append(ojson.Indent(root), '\n')
	mode := os.FileMode(0o644)
	if st, err := os.Stat(file); err == nil {
		mode = st.Mode().Perm()
	}
	tmp := file + ".tmp"
	if err := os.WriteFile(tmp, data, mode); err != nil {
		return err
	}
	if err := os.Rename(tmp, file); err != nil {
		// WSL shares may refuse the swap
		if runtime.GOOS == "windows" && strings.HasPrefix(file, `\\`) {
			err = copyFile(tmp, file)
			os.Remove(tmp)
			return err
		}
		os.Remove(tmp)
		return err
	}
	return nil
}

func exists(p string) bool { _, err := os.Stat(p); return err == nil }

func isDir(p string) bool { st, err := os.Stat(p); return err == nil && st.IsDir() }

func join(parts ...string) string { return filepath.Join(parts...) }
