package phone

import (
	"net/http"
	"net/http/httptest"
	"strconv"
	"strings"
	"testing"
	"time"

	"agentbridge/internal/ojson"
)

type memStore struct {
	key    []byte
	device string
}

func (m *memStore) Load() ([]byte, string, bool)  { return m.key, m.device, m.key != nil }
func (m *memStore) Save(k []byte, d string) error { m.key, m.device = k, d; return nil }
func (m *memStore) Delete()                       { m.key = nil }

func newServer(t *testing.T) (*Link, *httptest.Server, *memStore) {
	st := &memStore{}
	l := NewLink(st)
	l.PollWait = 300 * time.Millisecond
	srv := httptest.NewServer(http.HandlerFunc(l.serveLAN))
	t.Cleanup(srv.Close)
	return l, srv, st
}

func TestPairEventsDecide(t *testing.T) {
	l, srv, st := newServer(t)
	code := l.NewCode()
	if len(code) != 14 || code[4] != '-' {
		t.Fatalf("code %q", code)
	}
	l.SetRelayBase("https://relay.example.com/x/0123456789abcdef0123456789abcdef")
	c := &Client{Key: Derive(code), Base: srv.URL}
	r, err := c.Call("/phone/pair", ojson.New("device", "Pixel 9"))
	if err != nil || !ojson.True(r, "ok") || ojson.Str(r, "r") == "" || ojson.Str(r, "pc") == "" {
		t.Fatalf("pair %v %s", err, ojson.String(r))
	}
	if !l.IsPaired() || l.Device() != "Pixel 9" || st.key == nil {
		t.Fatal("not paired/stored")
	}
	if l.Code() != "" {
		t.Fatal("code must be used up")
	}
	// Same code again: refused
	if _, err := c.Call("/phone/pair", ojson.New("device", "x")); err == nil {
		t.Fatal("pair twice")
	}

	l.Publish(`{"pv":3,"approvals":[],"sessions":[],"finished":[]}`)
	ev, err := c.Call("/phone/events", ojson.New("since", -1))
	if err != nil {
		t.Fatal(err)
	}
	v := int(ojson.Num(ev, "v", -1))
	if ojson.Num(ojson.Obj(ev, "s"), "pv", 0) != 3 || len(ojson.Arr(ev, "o")) != 0 || ojson.Str(ev, "r") == "" {
		t.Fatalf("events %s", ojson.String(ev))
	}
	// Long poll: nothing new, returns after PollWait with the same version
	start := time.Now()
	ev2, _ := c.Call("/phone/events", ojson.New("since", v))
	if int(ojson.Num(ev2, "v", -1)) != v || time.Since(start) < 250*time.Millisecond {
		t.Fatal("long poll did not wait")
	}
	// Publish wakes a waiting poll
	go func() { time.Sleep(50 * time.Millisecond); l.Publish(`{"pv":3,"x":1}`) }()
	ev3, _ := c.Call("/phone/events", ojson.New("since", v))
	if int(ojson.Num(ev3, "v", -1)) == v {
		t.Fatal("publish did not wake")
	}

	got := make(chan string, 4)
	l.OnDecide = func(id int, d string, whole, similar bool) {
		got <- strconv.Itoa(id) + d + strconv.FormatBool(whole) + strconv.FormatBool(similar)
	}
	l.OnReply = func(id int, req *ojson.Object) { got <- "reply" + strconv.Itoa(id) }
	l.OnDone = func(id int, text *string) {
		if text == nil {
			got <- "dismiss"
		} else {
			got <- "done:" + *text
		}
	}
	c.Call("/phone/decide", ojson.New("id", 5, "decision", "allow", "seen", "all", "similar", true))
	c.Call("/phone/decide", ojson.New("id", 6, "terminal", true))
	c.Call("/phone/decide", ojson.New("done", 2, "reply", "lanjut"))
	c.Call("/phone/decide", ojson.New("done", 2, "dismiss", true))
	want := []string{"5allowtruetrue", "reply6", "done:lanjut", "dismiss"}
	for _, w := range want {
		if g := <-got; g != w {
			t.Fatalf("got %q want %q", g, w)
		}
	}
	// Push is acknowledged; files are refused politely
	if r, err := c.Call("/phone/push", ojson.New("battery", ojson.New("level", 50))); err != nil || !ojson.True(r, "ok") {
		t.Fatal("push")
	}
	if r, err := c.Call("/phone/put", ojson.New("id", "x")); err != nil || ojson.True(r, "ok") {
		t.Fatal("put must answer ok:false")
	}
}

func post(t *testing.T, url string, h map[string]string, body string) int {
	req, _ := http.NewRequest("POST", url, strings.NewReader(body))
	for k, v := range h {
		req.Header.Set(k, v)
	}
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	resp.Body.Close()
	return resp.StatusCode
}

func TestRejects(t *testing.T) {
	l, srv, _ := newServer(t)
	code := l.NewCode()
	k := Derive(code)
	c := &Client{Key: k, Base: srv.URL}
	if _, err := c.Call("/phone/pair", ojson.New("device", "a")); err != nil {
		t.Fatal(err)
	}
	sealed := Seal(k, `{"since":-1}`)
	now := strconv.FormatInt(time.Now().UnixMilli(), 10)
	n := NewNonce()
	good := map[string]string{"X-Tepi-Time": now, "X-Tepi-Nonce": n, "X-Tepi-Mac": Mac(k, Signed("/phone/events", now, n, sealed))}
	l.PollWait = 10 * time.Millisecond
	if s := post(t, srv.URL+"/phone/events", good, sealed); s != 200 {
		t.Fatalf("good %d", s)
	}
	// Replayed nonce
	if s := post(t, srv.URL+"/phone/events", good, sealed); s != 403 {
		t.Fatalf("replay %d", s)
	}
	// Old time
	old := strconv.FormatInt(time.Now().Add(-2*time.Minute).UnixMilli(), 10)
	n2 := NewNonce()
	if s := post(t, srv.URL+"/phone/events", map[string]string{"X-Tepi-Time": old, "X-Tepi-Nonce": n2, "X-Tepi-Mac": Mac(k, Signed("/phone/events", old, n2, sealed))}, sealed); s != 403 {
		t.Fatalf("old %d", s)
	}
	// MAC over another path
	n3 := NewNonce()
	if s := post(t, srv.URL+"/phone/decide", map[string]string{"X-Tepi-Time": now, "X-Tepi-Nonce": n3, "X-Tepi-Mac": Mac(k, Signed("/phone/events", now, n3, sealed))}, sealed); s != 403 {
		t.Fatalf("path %d", s)
	}
	// Browser origin
	n4 := NewNonce()
	if s := post(t, srv.URL+"/phone/events", map[string]string{"Origin": "http://evil", "X-Tepi-Time": now, "X-Tepi-Nonce": n4, "X-Tepi-Mac": Mac(k, Signed("/phone/events", now, n4, sealed))}, sealed); s != 400 {
		t.Fatalf("origin %d", s)
	}
	// Wrong pairing code five times burns the code
	l.NewCode()
	bad := &Client{Key: Derive("AAAA-AAAA-AAAA"), Base: srv.URL}
	for i := 0; i < 5; i++ {
		bad.Call("/phone/pair", ojson.New("device", "x"))
	}
	if l.Code() != "" {
		t.Fatal("code survived 5 misses")
	}
}

func TestPairLink(t *testing.T) {
	got := PairLink([]string{"192.168.1.5", "10.0.0.2"}, 47900, "ABCD-EFGH-JKMN", "https://relay.example.com/x/0123456789abcdef0123456789abcdef")
	want := "agentbridge://pair?a=192.168.1.5:47900,10.0.0.2:47900&c=ABCD-EFGH-JKMN&r=https%3A%2F%2Frelay.example.com%2Fx%2F0123456789abcdef0123456789abcdef"
	if got != want {
		t.Fatalf("%s", got)
	}
}
