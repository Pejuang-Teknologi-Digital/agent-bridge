//go:build windows

// Package autostart toggles "start at login": HKCU Run key on Windows, a LaunchAgent on macOS.
package autostart

import (
	"os"

	"golang.org/x/sys/windows/registry"
)

const runKey = `Software\Microsoft\Windows\CurrentVersion\Run`
const valueName = "AgentBridge"

func exe() string { p, _ := os.Executable(); return p }

func Enabled() bool {
	k, err := registry.OpenKey(registry.CURRENT_USER, runKey, registry.QUERY_VALUE)
	if err != nil {
		return false
	}
	defer k.Close()
	v, _, err := k.GetStringValue(valueName)
	return err == nil && v == `"`+exe()+`" `+LoginFlag
}

func Set(on bool) error {
	k, _, err := registry.CreateKey(registry.CURRENT_USER, runKey, registry.SET_VALUE)
	if err != nil {
		return err
	}
	defer k.Close()
	if on {
		return k.SetStringValue(valueName, `"`+exe()+`" `+LoginFlag)
	}
	err = k.DeleteValue(valueName)
	if err == registry.ErrNotExist {
		return nil
	}
	return err
}

// Refresh rewrites an existing entry that points at an old path or older arguments.
func Refresh() {
	k, err := registry.OpenKey(registry.CURRENT_USER, runKey, registry.QUERY_VALUE)
	if err != nil {
		return
	}
	_, _, err = k.GetStringValue(valueName)
	k.Close()
	if err == nil && !Enabled() {
		Set(true)
	}
}
