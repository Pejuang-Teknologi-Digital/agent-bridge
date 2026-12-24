package phone

import (
	"context"
	"encoding/base64"
	"net/http"
	"net/http/httptest"
	"strconv"
	"testing"
	"time"

	"github.com/coder/websocket"

	"agentbridge/internal/ojson"
)

// Mock relay: checks the /link upgrade like relay/server.js, then drives frames.
func TestRelayFrames(t *testing.T) {
	l := NewLink(&memStore{})
	l.PollWait = 50 * time.Millisecond
	code := l.NewCode()
	k := Derive(code)
	secret := NewSecret()

	type seen struct {
		id, link, team string
	}
	up := make(chan seen, 1)
	frames := make(chan *ojson.Object, 8)
	toLaptop := make(chan string, 8)
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path != "/link" {
			w.WriteHeader(404)
			return
		}
		up <- seen{r.URL.Query().Get("id"), r.Header.Get("X-Tepi-Link"), r.Header.Get("X-Relay-Team")}
		c, err := websocket.Accept(w, r, nil)
		if err != nil {
			return
		}
		ctx := r.Context()
		go func() {
			for s := range toLaptop {
				c.Write(ctx, websocket.MessageText, []byte(s))
			}
		}()
		for {
			_, data, err := c.Read(ctx)
			if err != nil {
				return
			}
			frames <- ojson.ParseObject(data)
		}
	}))
	defer srv.Close()

	r := NewRelay(l, srv.URL, secret, " TIM-PEJUANG ")
	r.MinWait = 50 * time.Millisecond
	connected := make(chan bool, 4)
	r.Changed = func() { connected <- r.Connected() }
	r.Start()
	defer r.Stop()

	s := <-up
	if s.id != LinkID(secret) || s.link != secret || s.team != "TIM-PEJUANG" {
		t.Fatalf("upgrade headers %+v", s)
	}
	if !<-connected {
		t.Fatal("not connected")
	}
	if r.Base() != srv.URL+"/x/"+LinkID(secret) {
		t.Fatal("base")
	}

	toLaptop <- `{"t":"ping"}`
	if f := <-frames; ojson.Str(f, "t") != "pong" {
		t.Fatalf("pong %s", ojson.String(f))
	}

	// A pairing request through the relay, exactly as server.js frames it
	body := Seal(k, `{"device":"HP Relay"}`)
	tm := strconv.FormatInt(time.Now().UnixMilli(), 10)
	n := NewNonce()
	req := ojson.New("t", "req", "rid", "1a", "method", "POST", "path", "/phone/pair",
		"headers", ojson.New("content-type", "text/plain", "x-tepi-mac", Mac(k, Signed("/phone/pair", tm, n, body)), "x-tepi-time", tm, "x-tepi-nonce", n),
		"bodyBase64", base64.StdEncoding.EncodeToString([]byte(body)))
	toLaptop <- ojson.String(req)
	f := <-frames
	if ojson.Str(f, "t") != "res" || ojson.Str(f, "rid") != "1a" || ojson.Num(f, "status", 0) != 200 {
		t.Fatalf("res %s", ojson.String(f))
	}
	hs := ojson.Obj(f, "headers")
	raw, _ := base64.StdEncoding.DecodeString(ojson.Str(f, "bodyBase64"))
	if ojson.Str(hs, "content-type") != "text/plain" || !Same(ojson.Str(hs, "x-tepi-mac"), ReplyMac(k, n, string(raw))) {
		t.Fatal("res mac")
	}
	plain, err := Open(k, string(raw))
	if err != nil || !ojson.True(ojson.ParseObject([]byte(plain)), "ok") {
		t.Fatal("res body", plain)
	}
	if !l.IsPaired() {
		t.Fatal("pairing over relay failed")
	}

	// Bad request: status only, no MAC header
	toLaptop <- `{"t":"req","rid":"2b","method":"POST","path":"/phone/events","headers":{},"bodyBase64":"eA=="}`
	f = <-frames
	if ojson.Num(f, "status", 0) != 403 || ojson.Obj(f, "headers").Has("x-tepi-mac") {
		t.Fatalf("bad req %s", ojson.String(f))
	}
	close(toLaptop)
}

func TestRelayURL(t *testing.T) {
	for u, ok := range map[string]bool{"https://relay.x.com": true, "http://127.0.0.1:8787": true, "http://relay.x.com": false, "https://x.com/?a=1": false, "ftp://x": false} {
		if RelayURLOK(u) != ok {
			t.Fatal(u)
		}
	}
	_ = context.Background
}
