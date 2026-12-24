//go:build !windows

package main

import "os"

func consoleOut() *os.File { return os.Stdout }
