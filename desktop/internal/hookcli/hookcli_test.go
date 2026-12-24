package hookcli

import (
	"bytes"
	"io"
	"net"
	"net/http"
	"strings"
	"testing"

	"agentbridge/internal/config"
	"agentbridge/internal/core"
)

func TestWithEvent(t *testing.T) {
	if s := string(WithEvent([]byte(`{"a":1}`), "Stop")); s != `{"hook_event_name":"Stop","a":1}` {
		t.Fatal(s)
	}
	if s := string(WithEvent([]byte(` { } `), `Pre"x`)); s != ` {"hook_event_name":"Prex" } ` {
		t.Fatal(s)
	}
}

func TestRunForwards(t *testing.T) {
	t.Setenv("AGENT_BRIDGE_HOME", t.TempDir())
	var got struct{ path, token, body string }
	ln, _ := net.Listen("tcp", "127.0.0.1:0")
	srv := &http.Server{Handler: http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		b, _ := io.ReadAll(r.Body)
		got.path, got.token, got.body = r.URL.Path, r.Header.Get(core.TokenHeader), string(b)
		io.WriteString(w, `{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":"allow"}}}`)
	})}
	go srv.Serve(ln)
	defer srv.Close()
	s := config.Load()
	s.HookPort, s.HookToken = ln.Addr().(*net.TCPAddr).Port, "tok"
	config.Save(s)
	Running = func() bool { return true }

	var out bytes.Buffer
	Run([]string{"--ab-relay", "codex", "--reply"}, strings.NewReader(`{"hook_event_name":"PermissionRequest"}`), &out)
	if got.path != "/hook/codex" || got.token != "tok" || !strings.Contains(out.String(), `"allow"`) {
		t.Fatal(got, out.String())
	}
	// Without --reply the answer is swallowed; --json prints {}
	out.Reset()
	Run([]string{"--ab-relay", "gemini", "--json", "--event", "BeforeTool"}, strings.NewReader(`{"x":1}`), &out)
	if out.String() != "{}" || got.body != `{"hook_event_name":"BeforeTool","x":1}` {
		t.Fatal(out.String(), got.body)
	}
	// App down: silent, exit 0
	Running = func() bool { return false }
	out.Reset()
	if Run([]string{"--ab-relay", "codex", "--reply"}, strings.NewReader(`{}`), &out) != 0 || out.Len() != 0 {
		t.Fatal("must be silent")
	}
}
