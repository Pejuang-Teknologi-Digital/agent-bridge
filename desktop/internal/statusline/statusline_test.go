package statusline

import (
	"bytes"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"

	"agentbridge/internal/config"
	"agentbridge/internal/ojson"
	"agentbridge/internal/setup"
)

const full = `{"hook_event_name":"Status","session_id":"sess-1","transcript_path":"C:\\Users\\u\\.claude-kerja\\projects\\p\\sess-1.jsonl",
 "model":{"id":"claude-opus-4-7","display_name":"Opus 4.7"},
 "cost":{"total_cost_usd":0.123456},
 "context_window":{"context_window_size":200000,"used_percentage":42.4,
   "current_usage":{"input_tokens":1000,"output_tokens":50,"cache_creation_input_tokens":2000,"cache_read_input_tokens":81000}},
 "rate_limits":{"five_hour":{"used_percentage":30.6,"resets_at":1900000000},"seven_day":{"used_percentage":12},"spend_limit":{"used_percentage":5,"resets_at":1}}}`

func env(m map[string]string) func(string) string {
	return func(k string) string {
		if v, ok := m[k]; ok {
			return v
		}
		return os.Getenv(k)
	}
}

func TestUsageBody(t *testing.T) {
	b := UsageBody(ojson.ParseObject([]byte(full)))
	want := `{"hook_event_name":"Usage","session_id":"sess-1","model":"Opus 4.7","ctx":{"used":84000,"size":200000,"pct":42},"cost":0.1235,"five_hour":{"pct":31,"resetsAt":1900000000000},"seven_day":{"pct":12}}`
	if string(b) != want {
		t.Fatalf("got  %s\nwant %s", b, want)
	}
	cases := []struct{ in, want string }{
		// No context window, no limits
		{`{"session_id":"a","model":{"display_name":"Sonnet"}}`, `{"hook_event_name":"Usage","session_id":"a","model":"Sonnet"}`},
		// Before the first API call: current_usage null, percent null
		{`{"session_id":"a","context_window":{"context_window_size":200000,"current_usage":null,"used_percentage":null}}`, `{"hook_event_name":"Usage","session_id":"a"}`},
		// Only tokens: percent computed
		{`{"session_id":"a","context_window":{"context_window_size":1000,"current_usage":{"input_tokens":250}}}`, `{"hook_event_name":"Usage","session_id":"a","ctx":{"used":250,"size":1000,"pct":25}}`},
		// Only percent and size: tokens computed; string numbers are not numbers
		{`{"session_id":"a","cost":{"total_cost_usd":"1"},"context_window":{"context_window_size":1000,"used_percentage":150}}`, `{"hook_event_name":"Usage","session_id":"a","ctx":{"used":1500,"size":1000,"pct":100}}`},
		// Quota only, no session: still sent
		{`{"rate_limits":{"five_hour":{"used_percentage":1,"resets_at":1900000000000}}}`, `{"hook_event_name":"Usage","five_hour":{"pct":1,"resetsAt":1900000000000}}`},
	}
	for _, c := range cases {
		if got := string(UsageBody(ojson.ParseObject([]byte(c.in)))); got != c.want {
			t.Errorf("%s\n got  %s\n want %s", c.in, got, c.want)
		}
	}
	for _, in := range []string{``, `garbage{`, `[]`, `{}`, `{"model":{"display_name":"x"}}`} {
		if b := UsageBody(ojson.ParseObject([]byte(in))); b != nil {
			t.Errorf("%q: nothing to send, got %s", in, b)
		}
	}
}

func TestLineAndProfile(t *testing.T) {
	d := ojson.ParseObject([]byte(full))
	if got := Line(d); got != "Opus 4.7 · ctx 42% · 5j 31% · 7h 12%" {
		t.Fatal(got)
	}
	if Line(nil) != "" || Line(ojson.ParseObject([]byte(`{"model":{"display_name":"Hai\u0007"}}`))) != "Hai" {
		t.Fatal("missing fields")
	}
	none := env(map[string]string{"CLAUDE_CONFIG_DIR": ""})
	if p := Profile(d, none); p != ".claude-kerja" {
		t.Fatal(p)
	}
	if p := Profile(nil, none); p != ".claude" {
		t.Fatal(p)
	}
	if p := Profile(d, env(map[string]string{"CLAUDE_CONFIG_DIR": `D:\cfg\.Claude-Lain\`})); p != ".claude-lain" {
		t.Fatal(p)
	}
}

// Fake app and store: what Run posts, chains and prints
func setupRun(t *testing.T, prev string) (*[][]byte, *sync.Mutex) {
	dir := t.TempDir()
	setup.StoreDir = func() string { return dir }
	t.Cleanup(func() { setup.StoreDir = config.Dir; Running = func() bool { return true } })
	if prev != "" {
		os.WriteFile(filepath.Join(dir, "statusline.json"), []byte(`{".claude-kerja":{"had":true,"value":{"type":"command","command":`+prev+`,"padding":0}}}`), 0o600)
	}
	var mu sync.Mutex
	var got [][]byte
	Running = func() bool { return true }
	Post = func(b []byte) { mu.Lock(); got = append(got, b); mu.Unlock() }
	return &got, &mu
}

func TestRunChains(t *testing.T) {
	posts, mu := setupRun(t, `"echo chained-line"`)
	var out bytes.Buffer
	Run(nil, strings.NewReader(full), &out, env(map[string]string{"CLAUDE_CONFIG_DIR": "", GuardEnv: ""}))
	if !strings.Contains(out.String(), "chained-line") {
		t.Fatalf("chained output: %q", out.String())
	}
	mu.Lock()
	if len(*posts) != 1 || !strings.Contains(string((*posts)[0]), `"session_id":"sess-1"`) {
		t.Fatalf("posted: %q", *posts)
	}
	mu.Unlock()
	// A chained child never chains again: own line
	out.Reset()
	Run(nil, strings.NewReader(full), &out, env(map[string]string{"CLAUDE_CONFIG_DIR": "", GuardEnv: "1"}))
	if out.String() != "Opus 4.7 · ctx 42% · 5j 31% · 7h 12%" {
		t.Fatalf("guarded: %q", out.String())
	}
}

func TestRunTepiChained(t *testing.T) {
	// Tepi's line is the user's previous one: chained, not taken for ours
	setupRun(t, `"\"C:/Tepi/Tepi.exe\" --statusline"`)
	if p := setup.StatusPrevious(".claude-kerja"); p != `"C:/Tepi/Tepi.exe" --statusline` {
		t.Fatalf("previous: %q", p)
	}
}

func TestRunOwnLine(t *testing.T) {
	posts, mu := setupRun(t, "")
	Running = func() bool { return false }
	var out bytes.Buffer
	Run(nil, strings.NewReader(`{"session_id":"x","model":{"display_name":"Haiku"}}`), &out, env(map[string]string{"CLAUDE_CONFIG_DIR": "", GuardEnv: ""}))
	if out.String() != "Haiku" {
		t.Fatalf("own line: %q", out.String())
	}
	mu.Lock()
	if len(*posts) != 0 {
		t.Fatal("app not running: nothing posted")
	}
	mu.Unlock()
	// Garbage in: nothing out, exit 0
	out.Reset()
	if Run(nil, strings.NewReader("\x00not json"), &out, env(nil)) != 0 || out.Len() != 0 {
		t.Fatalf("garbage: %q", out.String())
	}
	if Chain("exit 3", nil, env(nil)) != "" {
		t.Fatal("failing command prints nothing")
	}
}
