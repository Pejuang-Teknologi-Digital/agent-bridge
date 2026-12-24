//go:build windows

package hookcli

import "golang.org/x/sys/windows"

// MutexName is created by the tray app; refused loopback connects stall ~1 s on Windows.
const MutexName = `Local\AgentBridge.Running`

func running() bool {
	name, _ := windows.UTF16PtrFromString(MutexName)
	h, err := windows.OpenMutex(windows.SYNCHRONIZE, false, name)
	if err != nil {
		return false
	}
	windows.CloseHandle(h)
	return true
}

// Hold creates the mutex for the app's lifetime; false when another instance holds it.
func Hold() bool {
	name, _ := windows.UTF16PtrFromString(MutexName)
	_, err := windows.CreateMutex(nil, false, name)
	return err != windows.ERROR_ALREADY_EXISTS
}
