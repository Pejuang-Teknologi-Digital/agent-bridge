// Package hookcli is the hook bridge for command-based agents (Tepi's Relay.cs):
//
//	agent-bridge --ab-relay <agent> [--reply] [--json] [--event <name>] < event.json
//
// It forwards the event to the running app and prints its answer. It always exits 0
// and prints nothing on failure, so an agent never blocks because the app is down.
package hookcli

import (
	"bytes"
	"io"
	"net"
	"net/http"
	"net/url"
	"strconv"
	"strings"
	"time"

	"agentbridge/internal/agents"
	"agentbridge/internal/config"
	"agentbridge/internal/core"
)

// Running reports whether the tray app is up (Windows: named mutex; elsewhere true).
var Running = running

func Run(args []string, stdin io.Reader, stdout io.Writer) int {
	agent := "agent"
	if len(args) > 1 {
		agent = args[1]
	}
	reply, asJSON, ev := false, false, ""
	for i := 2; i < len(args); i++ {
		switch args[i] {
		case "--reply":
			reply = true
		case "--json":
			asJSON = true
		case "--event":
			if i+1 < len(args) {
				ev = args[i+1]
				i++
			}
		}
	}
	body, err := io.ReadAll(io.LimitReader(stdin, 8*1024*1024+1))
	if err != nil || len(body) > 8*1024*1024 {
		body = nil
	}
	answer := ""
	if len(body) > 0 && Running() {
		if ev != "" {
			body = WithEvent(body, ev)
		}
		timeout := 2 * time.Second
		if reply {
			timeout = 125 * time.Second
		}
		s := config.Load()
		answer = Post(s.HookPort, s.HookToken, "/hook/"+url.PathEscape(agent), body, timeout)
	}
	if !reply {
		answer = ""
	}
	if asJSON && strings.TrimSpace(answer) == "" {
		answer = "{}"
	}
	if strings.TrimSpace(answer) == "" {
		answer = agents.Pass(agent, ev)
	}
	if answer != "" {
		io.WriteString(stdout, answer)
	}
	return 0
}

// WithEvent adds hook_event_name for agents that omit it.
func WithEvent(body []byte, ev string) []byte {
	s := string(body)
	open := strings.Index(s, "{")
	if open < 0 {
		return body
	}
	next := open + 1
	for next < len(s) && (s[next] == ' ' || s[next] == '\t' || s[next] == '\r' || s[next] == '\n') {
		next++
	}
	clean := strings.NewReplacer(`\`, "", `"`, "").Replace(ev)
	field := `"hook_event_name":"` + clean + `"`
	if !(next < len(s) && s[next] == '}') {
		field += ","
	}
	return []byte(s[:open+1] + field + s[open+1:])
}

// Post sends one hook event to the loopback server; "" on any failure.
func Post(port int, token, path string, body []byte, timeout time.Duration) string {
	if token == "" || port <= 0 {
		return ""
	}
	tr := &http.Transport{Proxy: nil, DialContext: (&net.Dialer{Timeout: time.Second}).DialContext, DisableKeepAlives: true}
	c := &http.Client{Transport: tr, Timeout: timeout}
	req, err := http.NewRequest("POST", "http://127.0.0.1:"+strconv.Itoa(port)+path, bytes.NewReader(body))
	if err != nil {
		return ""
	}
	req.Header.Set(core.TokenHeader, token)
	req.Header.Set("Content-Type", "application/json")
	resp, err := c.Do(req)
	if err != nil {
		return ""
	}
	defer resp.Body.Close()
	out, err := io.ReadAll(io.LimitReader(resp.Body, 8*1024*1024))
	if err != nil || resp.StatusCode != 200 {
		return ""
	}
	return string(out)
}
