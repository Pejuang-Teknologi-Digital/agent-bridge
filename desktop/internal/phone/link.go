// Package phone is the phone link: pairing by code, sealed long-poll state, decisions.
// Ported from Tepi's Phone.cs (file, clipboard and notification features left out).
package phone

import (
	"crypto/rand"
	"encoding/base64"
	"encoding/hex"
	"io"
	"net"
	"net/http"
	"net/url"
	"os"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"

	"agentbridge/internal/ojson"
	"agentbridge/internal/textfmt"
)

const alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789"

// Store persists the pairing key (protected by the caller: DPAPI / file 0600).
type Store interface {
	Load() (key []byte, device string, ok bool)
	Save(key []byte, device string) error
	Delete()
}

// Answer is one response; status other than 200 carries no body.
type Answer struct {
	Status int
	Mac    string
	Body   string
}

// Link is the phone side of the bridge.
type Link struct {
	mu       sync.Mutex
	key      []byte
	device   string
	codeKey  []byte
	code     string
	codeTill time.Time
	misses   int
	version  int
	state    string
	wake     chan struct{}
	nonces   map[string]time.Time
	seen     time.Time
	store    Store
	stopped  bool

	// Relay base for this laptop ("" when off): <relay>/x/<id>
	relayBase string
	// Computer name sent at pairing
	PC string
	// Long-poll hold (25 s like Tepi; tests shorten it)
	PollWait time.Duration
	Now      func() time.Time

	// Events (called outside the lock)
	OnDecide func(id int, decision string, whole, similar bool)
	OnReply  func(id int, req *ojson.Object)
	// text nil = dismiss
	OnDone func(id int, text *string)
	// Command queue: session handle + text; cancel by item id
	OnQueue       func(session int, text string)
	OnQueueCancel func(item int)
	// Protocol 5: {chat:{session, after}}, answered in the decide reply
	OnChat   func(session int, after int64) *ojson.Object
	OnPaired func(device string)
	OnPush   func(req *ojson.Object)

	srv *http.Server
	ln  net.Listener
}

func NewLink(store Store) *Link {
	l := &Link{state: "{}", wake: make(chan struct{}), nonces: map[string]time.Time{}, store: store, PollWait: 25 * time.Second, Now: time.Now}
	if store != nil {
		if k, d, ok := store.Load(); ok && len(k) == 32 {
			l.key, l.device = k, d
		}
	}
	l.PC, _ = os.Hostname()
	return l
}

func (l *Link) IsPaired() bool { l.mu.Lock(); defer l.mu.Unlock(); return l.key != nil }

func (l *Link) Device() string { l.mu.Lock(); defer l.mu.Unlock(); return l.device }

// Online: the phone was heard within 45 s.
func (l *Link) Online() bool {
	l.mu.Lock()
	defer l.mu.Unlock()
	return l.key != nil && l.Now().Sub(l.seen) < 45*time.Second
}

func (l *Link) SetRelayBase(b string) {
	l.mu.Lock()
	l.relayBase = b
	l.version++
	l.broadcast()
	l.mu.Unlock()
}

func (l *Link) RelayBase() string { l.mu.Lock(); defer l.mu.Unlock(); return l.relayBase }

// Code is the live pairing code, "" when none.
func (l *Link) Code() string {
	l.mu.Lock()
	defer l.mu.Unlock()
	if l.code != "" && l.Now().Before(l.codeTill) {
		return l.code
	}
	return ""
}

// NewCode: 12 characters (~59 bits), valid five minutes, five wrong tries.
func (l *Link) NewCode() string {
	var sb strings.Builder
	b := make([]byte, 1)
	for sb.Len() < 12 {
		rand.Read(b)
		if b[0] < 248 {
			sb.WriteByte(alphabet[int(b[0])%len(alphabet)])
		}
	}
	c := sb.String()
	k := Derive(c)
	l.mu.Lock()
	l.code = c[0:4] + "-" + c[4:8] + "-" + c[8:12]
	l.codeKey = k
	l.codeTill = l.Now().Add(5 * time.Minute)
	l.misses = 0
	l.mu.Unlock()
	return l.code
}

func (l *Link) Forget() {
	l.mu.Lock()
	l.key, l.device = nil, ""
	l.mu.Unlock()
	if l.store != nil {
		l.store.Delete()
	}
}

func (l *Link) broadcast() {
	close(l.wake)
	l.wake = make(chan struct{})
}

// Publish hands over the latest agent state; the same view keeps phones waiting.
func (l *Link) Publish(state string) {
	l.mu.Lock()
	defer l.mu.Unlock()
	if state == l.state {
		return
	}
	l.version++
	l.state = state
	l.broadcast()
}

// Start listens on all interfaces (the phone is on the LAN); port 0 = any.
func (l *Link) Start(port int) (int, error) {
	ln, err := net.Listen("tcp", ":"+strconv.Itoa(port))
	if err != nil {
		return 0, err
	}
	l.ln = ln
	l.srv = &http.Server{Handler: http.HandlerFunc(l.serveLAN), ReadHeaderTimeout: 10 * time.Second, MaxHeaderBytes: 64 * 1024}
	go l.srv.Serve(ln)
	return ln.Addr().(*net.TCPAddr).Port, nil
}

func (l *Link) Stop() {
	l.mu.Lock()
	l.stopped = true
	l.broadcast()
	l.mu.Unlock()
	l.StopLAN()
}

// StopLAN closes the Wi-Fi listener only; the relay keeps working. Start opens it again.
func (l *Link) StopLAN() {
	if l.srv != nil {
		l.srv.Close()
		l.srv, l.ln = nil, nil
	}
}

// LAN: the Wi-Fi listener is open.
func (l *Link) LAN() bool { return l.srv != nil }

// Cap: request body limits per path.
func Cap(path string) int {
	switch path {
	case "/phone/put":
		return 1024 * 1024
	case "/phone/push":
		return 256 * 1024
	}
	return 64 * 1024
}

func (l *Link) serveLAN(w http.ResponseWriter, r *http.Request) {
	path := r.URL.EscapedPath()
	body, err := io.ReadAll(io.LimitReader(r.Body, int64(Cap(path))+1))
	if err != nil {
		w.WriteHeader(400)
		return
	}
	h := map[string]string{}
	for k := range r.Header {
		h[strings.ToLower(k)] = r.Header.Get(k)
	}
	a := l.Handle(r.Method, path, h, body)
	write(w, a)
}

func write(w http.ResponseWriter, a Answer) {
	w.Header().Set("Connection", "close")
	if a.Status != 200 {
		w.WriteHeader(a.Status)
		return
	}
	w.Header().Set("Content-Type", "text/plain")
	w.Header().Set("X-Tepi-Mac", a.Mac)
	w.Header().Set("Content-Length", strconv.Itoa(len(a.Body)))
	w.WriteHeader(200)
	io.WriteString(w, a.Body)
}

// Handle is shared by the LAN listener and the relay. Header keys are lower-case.
func (l *Link) Handle(method, path string, h map[string]string, body []byte) Answer {
	if method != "POST" || h["origin"] != "" || body == nil || len(body) > Cap(path) {
		return Answer{Status: 400}
	}
	tm, nonce, mac := h["x-tepi-time"], h["x-tepi-nonce"], h["x-tepi-mac"]
	ms, err := strconv.ParseInt(tm, 10, 64)
	if err != nil || len(nonce) != 32 || mac == "" {
		return Answer{Status: 403}
	}
	now := l.Now()
	if d := now.UnixMilli() - ms; d > 60000 || d < -60000 {
		return Answer{Status: 403}
	}
	text := string(body)
	signed := Signed(path, tm, nonce, text)
	pairing := path == "/phone/pair"

	l.mu.Lock()
	var k []byte
	if pairing {
		if l.code != "" && now.Before(l.codeTill) {
			k = l.codeKey
		}
	} else {
		k = l.key
	}
	if k == nil || !Same(mac, Mac(k, signed)) {
		// Wrong code: five tries, then a new code is needed
		if pairing && k != nil {
			l.misses++
			if l.misses >= 5 {
				l.code, l.codeKey = "", nil
			}
		}
		k = nil
	} else {
		cut := now.Add(-2 * time.Minute)
		for n, at := range l.nonces {
			if at.Before(cut) {
				delete(l.nonces, n)
			}
		}
		if _, used := l.nonces[nonce]; used {
			k = nil
		} else {
			l.nonces[nonce] = now
		}
	}
	l.mu.Unlock()
	if k == nil {
		return Answer{Status: 403}
	}
	plain, err := Open(k, text)
	if err != nil {
		return Answer{Status: 400}
	}
	req := ojson.ParseObject([]byte(plain))
	if req == nil {
		return Answer{Status: 400}
	}
	l.mu.Lock()
	l.seen = now
	relay := l.relayBase
	l.mu.Unlock()

	var out string
	switch path {
	case "/phone/pair":
		dev := textfmt.OneLine(ojson.Str(req, "device"), 40)
		l.mu.Lock()
		l.key = k
		l.device = dev
		l.code, l.codeKey = "", nil
		l.version++
		l.broadcast()
		l.mu.Unlock()
		if l.store != nil {
			l.store.Save(k, dev)
		}
		if l.OnPaired != nil {
			l.OnPaired(dev)
		}
		pr := ojson.New("ok", true, "pc", l.PC)
		if relay != "" {
			pr.Set("r", relay)
		}
		out = ojson.String(pr)
	case "/phone/events":
		since := int(ojson.Num(req, "since", -1))
		out = l.poll(since)
	case "/phone/push":
		if l.OnPush != nil {
			l.OnPush(req)
		}
		out = `{"ok":true}`
	case "/phone/put", "/phone/get":
		// Files are not part of agent-bridge
		out = `{"ok":false}`
	case "/phone/decide":
		// Protocol 5: the session's conversation, read from its transcript (nothing changes)
		if c := ojson.Obj(req, "chat"); c != nil {
			session := int(ojson.Num(c, "session", 0))
			after := int64(ojson.Num(c, "after", -1))
			if after < -1 {
				after = -1
			}
			var chat *ojson.Object
			if l.OnChat != nil {
				chat = l.OnChat(session, after)
			}
			if chat == nil {
				chat = ojson.New("session", session, "items", []any{}, "more", false)
			}
			out = ojson.String(ojson.New("ok", true, "chat", chat))
			break
		}
		l.decide(req)
		out = `{"ok":true}`
	default:
		return Answer{Status: 404}
	}
	sealed := Seal(k, out)
	return Answer{Status: 200, Mac: ReplyMac(k, nonce, sealed), Body: sealed}
}

// poll waits until the version moves, up to PollWait.
func (l *Link) poll(since int) string {
	deadline := time.NewTimer(l.PollWait)
	defer deadline.Stop()
	for {
		l.mu.Lock()
		if l.version != since || l.stopped {
			// r: relay base, so a phone paired on Wi-Fi learns it; o: no file offers here
			s := `{"v":` + strconv.Itoa(l.version) + `,"s":` + l.state + `,"o":[]`
			if l.relayBase != "" {
				s += `,"r":` + ojson.String(l.relayBase)
			}
			l.mu.Unlock()
			return s + "}"
		}
		wake := l.wake
		l.mu.Unlock()
		select {
		case <-wake:
		case <-deadline.C:
			l.mu.Lock()
			s := `{"v":` + strconv.Itoa(l.version) + `,"s":` + l.state + `,"o":[]`
			if l.relayBase != "" {
				s += `,"r":` + ojson.String(l.relayBase)
			}
			l.mu.Unlock()
			return s + "}"
		}
	}
}

func (l *Link) decide(req *ojson.Object) {
	// Protocol 4: command for a session, delivered at its next Stop; or cancel one
	if q := ojson.Obj(req, "queue"); q != nil {
		if l.OnQueue != nil {
			l.OnQueue(int(ojson.Num(q, "session", 0)), ojson.Str(q, "text"))
		}
		return
	}
	if req.Has("queue_cancel") {
		if l.OnQueueCancel != nil {
			l.OnQueueCancel(int(ojson.Num(req, "queue_cancel", 0)))
		}
		return
	}
	// Protocol 3: reply to a finished agent, or let it stop
	if req.Has("done") {
		if l.OnDone != nil {
			id := int(ojson.Num(req, "done", 0))
			if ojson.True(req, "dismiss") {
				l.OnDone(id, nil)
			} else {
				t := ojson.Str(req, "reply")
				l.OnDone(id, &t)
			}
		}
		return
	}
	// Protocol 2: question answers, plan approve/feedback, terminal
	if req.Has("answers") || req.Has("approve") || req.Has("terminal") {
		if l.OnReply != nil {
			l.OnReply(int(ojson.Num(req, "id", 0)), req)
		}
		return
	}
	d := ojson.Str(req, "decision")
	if (d == "allow" || d == "deny" || d == "always") && l.OnDecide != nil {
		l.OnDecide(int(ojson.Num(req, "id", 0)), d, ojson.Str(req, "seen") == "all", ojson.True(req, "similar"))
	}
}

// Addresses: up to three private LAN IPv4s, the default-route one first.
func Addresses() []string {
	var list []string
	add := func(ip net.IP) {
		ip = ip.To4()
		if ip == nil || !ip.IsPrivate() {
			return
		}
		s := ip.String()
		for _, x := range list {
			if x == s {
				return
			}
		}
		list = append(list, s)
	}
	// No packet is sent: UDP "connect" only picks the outgoing interface
	if c, err := net.Dial("udp4", "192.0.2.1:9"); err == nil {
		add(c.LocalAddr().(*net.UDPAddr).IP)
		c.Close()
	}
	ifs, _ := net.Interfaces()
	type cand struct {
		ip    net.IP
		score int
	}
	var cands []cand
	for _, ni := range ifs {
		if ni.Flags&net.FlagUp == 0 || ni.Flags&net.FlagLoopback != 0 {
			continue
		}
		name := strings.ToLower(ni.Name)
		virtual := false
		for _, v := range []string{"vethernet", "virtualbox", "vmware", "wsl", "docker", "hyper-v", "utun", "bridge", "vboxnet", "zerotier", "tailscale"} {
			if strings.Contains(name, v) {
				virtual = true
			}
		}
		if virtual {
			continue
		}
		addrs, _ := ni.Addrs()
		for _, a := range addrs {
			if n, ok := a.(*net.IPNet); ok && n.IP.To4() != nil {
				score := 2
				if n.IP.To4()[0] == 192 {
					score = 0
				} else if n.IP.To4()[0] == 10 {
					score = 1
				}
				cands = append(cands, cand{n.IP, score})
			}
		}
	}
	sort.SliceStable(cands, func(i, j int) bool { return cands[i].score < cands[j].score })
	for _, c := range cands {
		add(c.ip)
	}
	if len(list) > 3 {
		list = list[:3]
	}
	return list
}

// Scheme of the pairing QR. Tepi uses tepi://; agent-bridge has its own so the stock Tepi app ignores it.
const Scheme = "agentbridge"

// PairLink: agentbridge://pair?a=ip:port,ip:port&c=CODE[&r=<urlencoded relay base>]
func PairLink(hosts []string, port int, code, relay string) string {
	var hp []string
	for _, a := range hosts {
		hp = append(hp, a+":"+strconv.Itoa(port))
	}
	// Relay only (no Wi-Fi listener): no a= at all
	link := Scheme + "://pair?"
	if len(hp) > 0 {
		link += "a=" + strings.Join(hp, ",") + "&"
	}
	link += "c=" + code
	if relay != "" {
		link += "&r=" + url.QueryEscape(relay)
	}
	return link
}

// NewSecret: 32 random bytes as base64 (relay link secret).
func NewSecret() string {
	b := make([]byte, 32)
	rand.Read(b)
	return base64.StdEncoding.EncodeToString(b)
}

// NewNonce: 16 random bytes as hex (client side; tests).
func NewNonce() string {
	b := make([]byte, 16)
	rand.Read(b)
	return hex.EncodeToString(b)
}
