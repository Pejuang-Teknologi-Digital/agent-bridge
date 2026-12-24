//go:build windows

package main

import (
	"os"

	"golang.org/x/sys/windows"
)

// consoleOut: a -H=windowsgui build has no stdout unless piped; borrow the console it was started from.
func consoleOut() *os.File {
	if _, err := os.Stdout.Stat(); err == nil {
		return os.Stdout
	}
	attach := windows.NewLazySystemDLL("kernel32.dll").NewProc("AttachConsole")
	// ATTACH_PARENT_PROCESS
	if r, _, _ := attach.Call(uintptr(^uint32(0))); r == 0 {
		return os.Stdout
	}
	if f, err := os.OpenFile("CONOUT$", os.O_WRONLY, 0); err == nil {
		return f
	}
	return os.Stdout
}
