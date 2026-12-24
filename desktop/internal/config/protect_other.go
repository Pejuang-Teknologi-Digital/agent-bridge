//go:build !windows

package config

// macOS/Linux: the secret files are written with mode 0600 in a 0700 folder; no Keychain
// (keeps the build light and CGO-free for this part). Anyone with access to this user
// account can read them, same as the agents' own config files.

func protect(data []byte) ([]byte, error)   { return append([]byte(nil), data...), nil }
func unprotect(data []byte) ([]byte, error) { return append([]byte(nil), data...), nil }
