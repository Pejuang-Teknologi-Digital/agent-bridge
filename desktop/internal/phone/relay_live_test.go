package phone

import (
	"os"
	"strings"
	"testing"
	"time"

	"agentbridge/internal/ojson"
)

// Against a real relay/server.js. Run it with RELAY_TEAMS=<name>:<code> and set
// AB_RELAY_URL=http://127.0.0.1:<port> AB_RELAY_TEAM=<code>; skipped otherwise.
func TestLiveRelay(t *testing.T) {
	base, team := os.Getenv("AB_RELAY_URL"), os.Getenv("AB_RELAY_TEAM")
	if base == "" {
		t.Skip("AB_RELAY_URL not set")
	}
	// Wrong team code: refused, never connects
	bad := NewRelay(NewLink(&memStore{}), base, NewSecret(), "wrong-team-code")
	bad.Start()
	time.Sleep(1500 * time.Millisecond)
	if bad.Connected() || !strings.Contains(bad.LastError(), "403") {
		t.Fatalf("wrong team: connected=%v err=%q", bad.Connected(), bad.LastError())
	}
	bad.Stop()

	l := NewLink(&memStore{})
	l.PollWait = 300 * time.Millisecond
	r := NewRelay(l, base, NewSecret(), team)
	r.Start()
	defer r.Stop()
	for i := 0; i < 50 && !r.Connected(); i++ {
		time.Sleep(100 * time.Millisecond)
	}
	if !r.Connected() {
		t.Fatalf("not connected: %s", r.LastError())
	}
	l.SetRelayBase(r.Base())
	code := l.NewCode()
	c := &Client{Key: Derive(code), Base: r.Base()}
	res, err := c.Call("/phone/pair", ojson.New("device", "Relay HP"))
	if err != nil || ojson.Str(res, "r") != r.Base() {
		t.Fatal("pair over relay", err, ojson.String(res))
	}
	l.Publish(`{"pv":3,"approvals":[],"sessions":[],"finished":[]}`)
	ev, err := c.Call("/phone/events", ojson.New("since", -1))
	if err != nil || ojson.Num(ojson.Obj(ev, "s"), "pv", 0) != 3 {
		t.Fatal("events over relay", err)
	}
}
