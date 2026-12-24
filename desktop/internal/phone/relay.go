package phone

import (
	"context"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"errors"
	"net"
	"net/http"
	"net/url"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"github.com/coder/websocket"

	"agentbridge/internal/ojson"
)

// Relay client, ported from Tepi's PhoneRelay.cs: the laptop holds an outbound WebSocket to
// <relay>/link?id=<id>; the relay forwards phone requests as frames. Bodies stay sealed.
//
// Frames (JSON text messages):
//   relay -> laptop  {"t":"ping"}
//   laptop -> relay  {"t":"pong"}
//   relay -> laptop  {"t":"req","rid":"<=32 chars","method":"POST","path":"/phone/events",
//                     "headers":{"content-type":..,"x-tepi-mac":..,"x-tepi-time":..,"x-tepi-nonce":..},"bodyBase64":".."}
//   laptop -> relay  {"t":"res","rid":"..","status":200,"headers":{"content-type":"text/plain","x-tepi-mac":".."},"bodyBase64":".."}

const (
	relayMsgMax = 4 * 1024 * 1024
	// Relay pings every 25 s; silence past this is a dead link
	relayQuiet = 80 * time.Second
	// Header names on the /link upgrade
	LinkHeader = "X-Tepi-Link"
	TeamHeader = "X-Relay-Team"
)

// LinkID is the first 32 hex chars of sha256(secret); the relay checks it.
func LinkID(secret string) string {
	h := sha256.Sum256([]byte(secret))
	return hex.EncodeToString(h[:])[:32]
}

// RelayURLOK: https only, or http for this machine; no query.
func RelayURLOK(u string) bool {
	x, err := url.Parse(strings.TrimSpace(u))
	if err != nil || !x.IsAbs() || x.RawQuery != "" || x.Host == "" {
		return false
	}
	h := x.Hostname()
	return x.Scheme == "https" || (x.Scheme == "http" && (h == "localhost" || h == "127.0.0.1"))
}

// Handler is what the relay forwards to (the Link).
type Handler interface {
	Handle(method, path string, h map[string]string, body []byte) Answer
}

type Relay struct {
	link   Handler
	url    string
	secret string
	team   string
	ID     string

	connected atomic.Bool
	lastErr   atomic.Value
	heard     atomic.Int64
	cancel    context.CancelFunc
	done      chan struct{}
	slots     chan struct{}
	// Changed fires on connect/disconnect
	Changed func()
	// Backoff bounds (tests shorten them)
	MinWait, MaxWait time.Duration
}

func NewRelay(link Handler, rawURL, secret, team string) *Relay {
	return &Relay{link: link, url: strings.TrimRight(strings.TrimSpace(rawURL), "/"), secret: secret, team: strings.TrimSpace(team), ID: LinkID(secret),
		slots: make(chan struct{}, 8), MinWait: 2 * time.Second, MaxWait: 60 * time.Second}
}

// Base is what the phone calls: base + "/phone/events".
func (r *Relay) Base() string { return r.url + "/x/" + r.ID }

func (r *Relay) Connected() bool { return r.connected.Load() }

func (r *Relay) LastError() string {
	if v, ok := r.lastErr.Load().(string); ok {
		return v
	}
	return ""
}

func (r *Relay) wsURL() string {
	u := r.url
	if strings.HasPrefix(strings.ToLower(u), "https://") {
		u = "wss://" + u[8:]
	} else if strings.HasPrefix(strings.ToLower(u), "http://") {
		u = "ws://" + u[7:]
	}
	return u + "/link?id=" + r.ID
}

func (r *Relay) setState(on bool) {
	if r.connected.Swap(on) != on && r.Changed != nil {
		r.Changed()
	}
}

func (r *Relay) Start() {
	ctx, cancel := context.WithCancel(context.Background())
	r.cancel = cancel
	r.done = make(chan struct{})
	go r.run(ctx)
}

func (r *Relay) Stop() {
	if r.cancel != nil {
		r.cancel()
		<-r.done
	}
}

func (r *Relay) run(ctx context.Context) {
	defer close(r.done)
	wait := r.MinWait
	for ctx.Err() == nil {
		hdr := http.Header{}
		hdr.Set(LinkHeader, r.secret)
		if r.team != "" {
			hdr.Set(TeamHeader, r.team)
		}
		dctx, dcancel := context.WithTimeout(ctx, 20*time.Second)
		c, resp, err := websocket.Dial(dctx, r.wsURL(), &websocket.DialOptions{HTTPHeader: hdr})
		dcancel()
		if err == nil {
			wait = r.MinWait
			r.lastErr.Store("")
			r.setState(true)
			err = r.receive(ctx, c)
			c.CloseNow()
		} else if resp != nil && resp.StatusCode == 403 {
			err = errors.New("relay menolak (403): cek kode tim")
		}
		if err != nil && ctx.Err() == nil {
			r.lastErr.Store(err.Error())
		}
		r.setState(false)
		if r.pause(ctx, wait) {
			// Woke up or a new network: retry now, from the shortest wait
			wait = r.MinWait
			continue
		}
		if ctx.Err() != nil {
			return
		}
		wait *= 2
		if wait > r.MaxWait {
			wait = r.MaxWait
		}
	}
}

func (r *Relay) receive(ctx context.Context, c *websocket.Conn) error {
	c.SetReadLimit(relayMsgMax)
	cctx, cancel := context.WithCancel(ctx)
	defer cancel()
	r.heard.Store(time.Now().UnixNano())
	// Dead link without a close frame: cancel, run reconnects
	go func() {
		t := time.NewTicker(10 * time.Second)
		defer t.Stop()
		last, nets := time.Now().Round(0), netPrint()
		for {
			select {
			case <-cctx.Done():
				return
			case <-t.C:
				// Woke from sleep or the network changed: the socket is likely dead, dial again now
				now, n := time.Now().Round(0), netPrint()
				slept := now.Sub(last) > 30*time.Second
				last = now
				if slept || n != nets || time.Since(time.Unix(0, r.heard.Load())) > relayQuiet {
					cancel()
					return
				}
			}
		}
	}()
	var send sync.Mutex
	for {
		typ, data, err := c.Read(cctx)
		if err != nil {
			return err
		}
		r.heard.Store(time.Now().UnixNano())
		if typ != websocket.MessageText {
			continue
		}
		r.dispatch(cctx, c, &send, data)
	}
}

func (r *Relay) sendText(ctx context.Context, c *websocket.Conn, mu *sync.Mutex, s string) {
	mu.Lock()
	defer mu.Unlock()
	wctx, cancel := context.WithTimeout(ctx, 30*time.Second)
	defer cancel()
	c.Write(wctx, websocket.MessageText, []byte(s))
}

func (r *Relay) dispatch(ctx context.Context, c *websocket.Conn, mu *sync.Mutex, data []byte) {
	m := ojson.ParseObject(data)
	if m == nil {
		return
	}
	switch ojson.Str(m, "t") {
	case "ping":
		r.sendText(ctx, c, mu, `{"t":"pong"}`)
		return
	case "req":
	default:
		return
	}
	rid := ojson.Str(m, "rid")
	if rid == "" || len(rid) > 32 {
		return
	}
	select {
	case r.slots <- struct{}{}:
	default:
		r.sendText(ctx, c, mu, ResFrame(rid, Answer{Status: 503}))
		return
	}
	// Own goroutine: a long poll holds it up to 25 s
	go func() {
		defer func() { <-r.slots }()
		r.sendText(ctx, c, mu, ResFrame(rid, r.serve(m)))
	}()
}

func (r *Relay) serve(m *ojson.Object) (a Answer) {
	defer func() {
		if recover() != nil {
			a = Answer{Status: 400}
		}
	}()
	h := map[string]string{}
	if hs := ojson.Obj(m, "headers"); hs != nil {
		for _, k := range hs.Keys() {
			if v, ok := ojson.Get(hs, k).(string); ok {
				h[strings.ToLower(k)] = v
			}
		}
	}
	body, err := base64.StdEncoding.DecodeString(ojson.Str(m, "bodyBase64"))
	if err != nil {
		return Answer{Status: 400}
	}
	return r.link.Handle(ojson.Str(m, "method"), ojson.Str(m, "path"), h, body)
}

// ResFrame is the laptop's answer frame.
func ResFrame(rid string, a Answer) string {
	headers := ojson.New("content-type", "text/plain")
	if a.Mac != "" {
		headers.Set("x-tepi-mac", a.Mac)
	}
	return ojson.String(ojson.New("t", "res", "rid", rid, "status", a.Status, "headers", headers,
		"bodyBase64", base64.StdEncoding.EncodeToString([]byte(a.Body))))
}

// pause waits d between dials; true = cut short because the computer woke from sleep or the
// network changed (the wall clock jumps over sleep, the monotonic clock may not).
func (r *Relay) pause(ctx context.Context, d time.Duration) bool {
	end := time.NewTimer(d)
	defer end.Stop()
	last, nets := time.Now().Round(0), netPrint()
	t := time.NewTicker(time.Second)
	defer t.Stop()
	for {
		select {
		case <-ctx.Done():
			return false
		case <-end.C:
			return false
		case <-t.C:
			now := time.Now().Round(0)
			if now.Sub(last) > 5*time.Second || netPrint() != nets {
				return true
			}
			last = now
		}
	}
}

// netPrint: the machine's addresses, to notice Wi-Fi/network changes.
func netPrint() string {
	addrs, err := net.InterfaceAddrs()
	if err != nil {
		return ""
	}
	var b strings.Builder
	for _, a := range addrs {
		b.WriteString(a.String())
		b.WriteByte(',')
	}
	return b.String()
}
