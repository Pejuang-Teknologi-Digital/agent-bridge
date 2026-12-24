package main

import (
	"fmt"
	"io"
	"strings"

	"agentbridge/internal/app"
	"agentbridge/internal/config"
	"agentbridge/internal/hookcli"
	"agentbridge/internal/invite"
)

// runJoin: agent-bridge join <code> (or --join): applies a team invite for scripted installs.
// Exit 0 joined, 1 refused. The app must not be running (it keeps its own copy of the settings).
func runJoin(args []string, out io.Writer) int {
	text := strings.Join(args, " ")
	if _, err := invite.Parse(text); err != nil {
		fmt.Fprintln(out, "Gagal: "+err.Error())
		return 1
	}
	if !hookcli.Hold() {
		fmt.Fprintln(out, "Agent Bridge sedang berjalan. Keluar dulu dari ikon tray / menu bar, lalu ulangi.")
		return 1
	}
	if err := app.Join(text); err != nil {
		fmt.Fprintln(out, "Gagal: "+err.Error())
		return 1
	}
	s := config.Load()
	who := ""
	if s.TeamName != "" {
		who = " (" + s.TeamName + ")"
	}
	fmt.Fprintln(out, "Tergabung ke relay tim"+who+": "+s.RelayURL)
	fmt.Fprintln(out, "Buka Agent Bridge lalu pasangkan HP.")
	return 0
}
