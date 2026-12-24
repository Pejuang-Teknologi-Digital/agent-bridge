// agent-bridge: bridges coding agents (Claude Code, Codex CLI, Gemini CLI, Claude in WSL/SSH)
// to a phone. Derived from Tepi (MIT, © R. Revaldo Vabiansyah).
//
//	agent-bridge                       tray / menu bar app
//	agent-bridge --ab-relay <agent> …  hook bridge called by command-based agents
//	agent-bridge --ab-statusline        Claude Code statusLine (usage to the app, own line chained)
//	agent-bridge join <ab1-…>           apply a team invite code (scripted installs), exit 0 or 1
package main

import (
	"os"

	"agentbridge/internal/app"
	"agentbridge/internal/autostart"
	"agentbridge/internal/hookcli"
	"agentbridge/internal/statusline"
	"agentbridge/internal/tray"
)

func main() {
	if len(os.Args) > 1 && os.Args[1] == "--ab-relay" {
		os.Exit(hookcli.Run(os.Args[1:], os.Stdin, os.Stdout))
	}
	// Claude Code statusLine: usage to the app, the user's own line chained
	if len(os.Args) > 1 && (os.Args[1] == "--ab-statusline" || os.Args[1] == "statusline") {
		os.Exit(statusline.Run(os.Args[1:], os.Stdin, os.Stdout, os.Getenv))
	}
	// Team invite code for scripted installs
	if len(os.Args) > 1 && (os.Args[1] == "join" || os.Args[1] == "--join") {
		os.Exit(runJoin(os.Args[2:], consoleOut()))
	}
	// One instance per user
	if !hookcli.Hold() {
		return
	}
	login := false
	for _, s := range os.Args[1:] {
		login = login || s == autostart.LoginFlag
	}
	a := app.New()
	// First run: start at login from now on (turn off with "Mulai saat login" in the menu)
	a.FirstRun(autostart.Set)
	autostart.Refresh()
	a.Start()
	ui := app.NewUI(a)
	if err := ui.Start(); err != nil {
		return
	}
	// Opened by hand and no phone yet: straight to the QR. Login starts stay in the menu bar.
	if !login && !a.Link.IsPaired() {
		app.OpenPage(ui.URL() + "#pair")
	}
	tray.Run(a, ui)
	ui.Stop()
	a.Stop()
}
