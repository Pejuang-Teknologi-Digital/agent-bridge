// Package app wires the hook hub, the agent manager, the phone link and the relay together.
package app

import (
	"crypto/rand"
	"encoding/base64"
	"encoding/binary"
	"errors"
	"path/filepath"
	"strings"
	"sync"
	"time"

	"agentbridge/internal/agents"
	"agentbridge/internal/config"
	"agentbridge/internal/core"
	"agentbridge/internal/invite"
	"agentbridge/internal/ojson"
	"agentbridge/internal/phone"
	"agentbridge/internal/setup"
)

type App struct {
	mu       sync.Mutex
	S        config.Settings
	Link     *phone.Link
	Hub      *core.Hub
	Mgr      *core.Manager
	relay    *phone.Relay
	HookPort int
	// LAN port for the phone
	PhonePort int
	HubErr    string
	PhoneErr  string
	stop      chan struct{}
	// Changed: tray refresh
	Changed func()
	// First run on this machine (no config yet)
	First bool
}

type keyStore struct{}

func (keyStore) Load() ([]byte, string, bool) {
	b := config.LoadSecret(config.SecretPhone)
	o := ojson.ParseObject(b)
	if o == nil {
		return nil, "", false
	}
	k, err := base64.StdEncoding.DecodeString(ojson.Str(o, "key"))
	if err != nil || len(k) != 32 {
		return nil, "", false
	}
	return k, ojson.Str(o, "device"), true
}

func (keyStore) Save(k []byte, device string) error {
	return config.SaveSecret(config.SecretPhone, ojson.Marshal(ojson.New("key", base64.StdEncoding.EncodeToString(k), "device", device)))
}

func (keyStore) Delete() { config.DeleteSecret(config.SecretPhone) }

func randU32() uint32 {
	var b [4]byte
	rand.Read(b[:])
	return binary.LittleEndian.Uint32(b[:])
}

// New loads settings and creates the parts; Start opens the ports.
func New() *App {
	a := &App{S: config.Load(), stop: make(chan struct{})}
	a.First = a.S.HookToken == ""
	if len(a.S.HookToken) < 24 {
		a.S.HookToken = config.NewToken()
	}
	if a.S.HookPort == 0 {
		a.S.HookPort = core.FreePort(randU32)
	}
	if a.S.PhonePort == 0 {
		a.S.PhonePort = core.FreePort(randU32)
	}
	config.Save(a.S)
	a.Link = phone.NewLink(keyStore{})
	a.Mgr = core.NewManager(a.Link)
	a.Mgr.ReplyOn = func() bool { a.mu.Lock(); defer a.mu.Unlock(); return a.S.ReplyOn }
	a.Mgr.QueueOn = func() bool { a.mu.Lock(); defer a.mu.Unlock(); return a.S.QueueOn }
	a.Mgr.ChatOn = func() bool { a.mu.Lock(); defer a.mu.Unlock(); return a.S.ChatOn }
	a.Mgr.Changed = a.changed
	// Sessions from before a restart (and, if chosen, ones that started first), before the hub
	a.Mgr.StorePath = filepath.Join(config.Dir(), core.StoreFile)
	a.Mgr.Profiles = setup.ClaudeProfiles
	a.Mgr.Restore(a.S.Discover && !config.TestMode())
	a.Hub = core.NewHub(a.S.HookToken, a.S.Wait)
	a.Hub.HoldAsks.Store(a.S.HoldAsks)
	a.Hub.ReplyOn.Store(a.S.ReplyOn)
	a.Hub.ReplyWait.Store(int64(core.ReplyWait(a.S.ReplyWait)))
	a.Mgr.Attach(a.Hub)
	a.Link.OnDecide = a.Mgr.PhoneDecide
	a.Link.OnReply = a.Mgr.PhoneReply
	a.Link.OnDone = a.Mgr.PhoneDone
	a.Link.OnQueue = a.Mgr.PhoneQueue
	a.Link.OnQueueCancel = a.Mgr.PhoneQueueCancel
	a.Link.OnChat = a.Mgr.Chat
	a.Link.OnPaired = func(string) { a.Mgr.Tick(); a.changed() }
	return a
}

func (a *App) changed() {
	if a.Changed != nil {
		a.Changed()
	}
}

func (a *App) Start() {
	if p, err := a.Hub.Start(a.S.HookPort); err != nil {
		a.HubErr = "Port hook " + itoa(a.S.HookPort) + " sudah dipakai aplikasi lain"
	} else {
		a.HookPort = p
	}
	if a.S.LanOn {
		a.startLAN()
	}
	a.startRelay()
	go a.refreshAgents()
	go func() {
		t := time.NewTicker(30 * time.Second)
		defer t.Stop()
		for n := 1; ; n++ {
			select {
			case <-a.stop:
				return
			case <-t.C:
				a.Mgr.Tick()
				// Agents linked by hand or by the other build: every 2 minutes
				if n%4 == 0 {
					a.refreshAgents()
				}
				a.changed()
			}
		}
	}()
}

// startLAN opens the Wi-Fi listener (the OS firewall may ask once).
func (a *App) startLAN() {
	a.PhoneErr = ""
	if p, err := a.Link.Start(a.S.PhonePort); err != nil {
		// Taken: another port; the phone must pair again (its stored address changes)
		if p2, err2 := a.Link.Start(0); err2 == nil {
			a.mu.Lock()
			a.PhonePort, a.S.PhonePort = p2, p2
			s := a.S
			a.mu.Unlock()
			config.Save(s)
		} else {
			a.PhoneErr = "Port HP tidak bisa dibuka"
		}
	} else {
		a.PhonePort = p
	}
}

// SetLAN: also reach the phone over the same Wi-Fi (besides the relay). From the user's switch.
func (a *App) SetLAN(on bool) {
	a.mu.Lock()
	a.S.LanChosen = true
	a.mu.Unlock()
	a.setLAN(on)
}

func (a *App) setLAN(on bool) {
	a.mu.Lock()
	a.S.LanOn = on
	s := a.S
	a.mu.Unlock()
	config.Save(s)
	if on && !a.Link.LAN() {
		a.startLAN()
	} else if !on && a.Link.LAN() {
		a.Link.StopLAN()
		a.PhonePort, a.PhoneErr = 0, ""
	}
	a.changed()
}

// FirstRun applies the one-time defaults: start at login. Only from main, never in tests.
func (a *App) FirstRun(setAutostart func(bool) error) {
	// Not in Applications yet (disk image, Downloads): wait, the path would not last
	if notInstalled() {
		return
	}
	a.mu.Lock()
	done := a.S.SetupDone
	a.S.SetupDone = true
	s := a.S
	a.mu.Unlock()
	if done {
		return
	}
	config.Save(s)
	setAutostart(true)
}

// ConnectAll installs hooks for every agent found on this computer that is not linked yet.
// Only ever called from a user click ("Hubungkan semua").
func (a *App) ConnectAll() (done []string, failed map[string]string) {
	failed = map[string]string{}
	for _, ag := range a.Agents() {
		if !ag.Present || ag.Linked {
			continue
		}
		if _, err := a.Connect(ag.ID); err != nil {
			failed[ag.Label] = err.Error()
		} else {
			done = append(done, ag.Label)
		}
	}
	return
}

func (a *App) Stop() {
	close(a.stop)
	a.stopRelay()
	a.Mgr.ReleaseAll()
	a.Mgr.SaveNow()
	a.Hub.Stop()
	a.Link.Stop()
}

// Relay

func relaySecret() string {
	if b := config.LoadSecret(config.SecretRelay); len(b) >= 32 {
		return string(b)
	}
	s := phone.NewSecret()
	config.SaveSecret(config.SecretRelay, []byte(s))
	return s
}

// teamCode: the code typed in the settings, else the one built into a team build.
func teamCode() string {
	if t := strings.TrimSpace(string(config.LoadSecret(config.SecretTeam))); t != "" {
		return t
	}
	if config.Baked() {
		return strings.TrimSpace(config.BakedTeamCode)
	}
	return ""
}

func (a *App) startRelay() {
	a.mu.Lock()
	defer a.mu.Unlock()
	if a.relay != nil || !a.S.RelayOn || !phone.RelayURLOK(a.S.RelayURL) {
		return
	}
	r := phone.NewRelay(a.Link, a.S.RelayURL, relaySecret(), teamCode())
	r.Changed = a.changed
	a.relay = r
	a.Link.SetRelayBase(r.Base())
	r.Start()
}

func (a *App) stopRelay() {
	a.mu.Lock()
	r := a.relay
	a.relay = nil
	a.mu.Unlock()
	if r != nil {
		r.Stop()
		a.Link.SetRelayBase("")
	}
}

// SetRelay saves relay settings and restarts the link. team nil = keep.
func (a *App) SetRelay(on bool, url string, team *string) error {
	url = strings.TrimRight(strings.TrimSpace(url), "/")
	if on && !phone.RelayURLOK(url) {
		return errors.New("alamat relay harus https://")
	}
	a.mu.Lock()
	// Another relay or team by hand: the invite's team name no longer applies
	otherTeam := url != a.S.RelayURL || (team != nil && strings.TrimSpace(*team) != teamCode())
	a.mu.Unlock()
	if team != nil {
		t := strings.TrimSpace(*team)
		if t != "" && !invite.TeamOK(t) {
			return errors.New("kode tim harus 8 sampai 128 karakter, tanpa spasi")
		}
		if t == "" {
			config.DeleteSecret(config.SecretTeam)
		} else if err := config.SaveSecret(config.SecretTeam, []byte(t)); err != nil {
			return err
		}
	}
	a.mu.Lock()
	a.S.RelayOn, a.S.RelayURL = on, url
	if otherTeam {
		a.S.TeamName = ""
	}
	s := a.S
	a.mu.Unlock()
	config.Save(s)
	a.stopRelay()
	a.startRelay()
	a.changed()
	return nil
}

// JoinInvite applies a team invite code (internal/invite): relay address and team code in one paste,
// relay on. A relay-joined install stays off the Wi-Fi (no firewall prompt) unless that was chosen by hand.
func (a *App) JoinInvite(text string) error {
	if err := Join(text); err != nil {
		return err
	}
	a.mu.Lock()
	a.S = mergeJoined(a.S, config.Load())
	s := a.S
	a.mu.Unlock()
	if !s.LanOn && a.Link.LAN() {
		a.Link.StopLAN()
		a.PhonePort, a.PhoneErr = 0, ""
	}
	a.stopRelay()
	a.startRelay()
	a.changed()
	return nil
}

// mergeJoined: the relay fields Join just saved, over the running settings
func mergeJoined(cur, saved config.Settings) config.Settings {
	cur.RelayOn, cur.RelayURL, cur.TeamName, cur.LanOn = saved.RelayOn, saved.RelayURL, saved.TeamName, saved.LanOn
	return cur
}

// Join writes an invite into the settings on disk, without a running app (agent-bridge join <code>).
func Join(text string) error {
	d, err := invite.Parse(text)
	if err != nil {
		return err
	}
	if err := config.SaveSecret(config.SecretTeam, []byte(d.Team)); err != nil {
		return err
	}
	s := config.Load()
	s.RelayOn, s.RelayURL, s.TeamName = true, d.Relay, d.Name
	if !s.LanChosen {
		s.LanOn = false
	}
	return config.Save(s)
}

// InviteCode: the invite for this computer's relay and team code; "" until both are set.
func (a *App) InviteCode() string {
	a.mu.Lock()
	url, name := a.S.RelayURL, a.S.TeamName
	a.mu.Unlock()
	return invite.Encode(url, teamCode(), name)
}

func (a *App) SetReply(on bool, wait int) {
	a.mu.Lock()
	a.S.ReplyOn = on
	if wait > 0 {
		a.S.ReplyWait = core.ReplyWait(wait)
	}
	s := a.S
	a.mu.Unlock()
	config.Save(s)
	a.Hub.ReplyOn.Store(on)
	a.Hub.ReplyWait.Store(int64(core.ReplyWait(s.ReplyWait)))
	if !on {
		a.Mgr.ReleaseAll()
	}
}

// SetQueue turns the phone command queue on or off.
func (a *App) SetQueue(on bool) {
	a.mu.Lock()
	a.S.QueueOn = on
	s := a.S
	a.mu.Unlock()
	config.Save(s)
	a.Mgr.Tick()
}

// SetChat: the phone chat page reads the session transcript (read-only).
func (a *App) SetChat(on bool) {
	a.mu.Lock()
	a.S.ChatOn = on
	s := a.S
	a.mu.Unlock()
	config.Save(s)
	a.Mgr.Tick()
}

// SetDiscover: find Claude Code sessions that started before this app (read-only, local).
func (a *App) SetDiscover(on bool) {
	a.mu.Lock()
	a.S.Discover = on
	s := a.S
	a.mu.Unlock()
	config.Save(s)
	if on && !config.TestMode() {
		go a.Mgr.Discover()
	}
}

// Status

type AgentInfo struct {
	ID, Label, Note string
	Present, Linked bool
}

type Status struct {
	Paired   bool   `json:"paired"`
	Device   string `json:"device"`
	Online   bool   `json:"online"`
	RelayOn  bool   `json:"relayOn"`
	RelayURL string `json:"relayUrl"`
	RelayUp  bool   `json:"relayUp"`
	RelayErr string `json:"relayErr"`
	HasTeam  bool   `json:"hasTeam"`
	// Relay address and team code both set: an invite code can be made
	CanInvite bool   `json:"canInvite"`
	TeamName  string `json:"teamName"`
	LanOn     bool   `json:"lanOn"`
	// macOS: run from the disk image or Downloads (moved/translocated): hooks would break
	NotInstalled bool        `json:"notInstalled"`
	Pending      int         `json:"pending"`
	Sessions     int         `json:"sessions"`
	ReplyOn      bool        `json:"replyOn"`
	QueueOn      bool        `json:"queueOn"`
	Discover     bool        `json:"discover"`
	ChatOn       bool        `json:"chatOn"`
	ReplyWait    int         `json:"replyWait"`
	HookPort     int         `json:"hookPort"`
	PhonePort    int         `json:"phonePort"`
	Errors       []string    `json:"errors"`
	Agents       []AgentInfo `json:"agents"`
	WSL          []string    `json:"wsl"`
	// Protocol 6 numbers from the Claude Code statusLine
	Live  []core.LiveUsage `json:"live"`
	Quota *core.QuotaView  `json:"quota"`
}

// TepiNote: the Claude row note when Tepi also hooks the same Claude config.
const TepiNote = "Tepi juga memasang hook di Claude Code ini: izin bisa muncul dua kali. Pakai salah satu saja."

func (a *App) Status() Status {
	a.mu.Lock()
	st := Status{RelayOn: a.S.RelayOn, RelayURL: a.S.RelayURL, TeamName: a.S.TeamName, ReplyOn: a.S.ReplyOn, QueueOn: a.S.QueueOn, Discover: a.S.Discover, ChatOn: a.S.ChatOn, ReplyWait: a.S.ReplyWait, HookPort: a.HookPort, PhonePort: a.PhonePort, WSL: append([]string(nil), a.S.WSL...)}
	r := a.relay
	a.mu.Unlock()
	st.Paired, st.Device, st.Online = a.Link.IsPaired(), a.Link.Device(), a.Link.Online()
	if r != nil {
		st.RelayUp, st.RelayErr = r.Connected(), r.LastError()
	}
	st.HasTeam = teamCode() != ""
	st.CanInvite = a.InviteCode() != ""
	st.LanOn = a.Link.LAN()
	st.NotInstalled = notInstalled()
	st.Pending, st.Sessions = a.Mgr.Counts()
	for _, e := range []string{a.HubErr, a.PhoneErr} {
		if e != "" {
			st.Errors = append(st.Errors, e)
		}
	}
	st.Agents = a.Agents()
	st.Live, st.Quota = a.Mgr.Usage()
	return st
}

// Agents: Claude Code (http hooks), then the command-based kinds offered on this OS.
func (a *App) Agents() []AgentInfo {
	note := "berlaku di sesi baru"
	// Both apps on one Claude config: every permission asks twice
	if setup.TepiClaude() {
		note = TepiNote
	}
	list := []AgentInfo{{ID: "claude", Label: "Claude Code", Note: note,
		Present: len(setup.ClaudeProfiles()) > 0, Linked: setup.ClaudeInstalled(a.S.HookPort, a.S.HookToken)}}
	for _, k := range agents.All {
		if k.ID == "claude" {
			continue
		}
		list = append(list, AgentInfo{ID: k.ID, Label: k.Label, Note: k.Note, Present: setup.Present(k), Linked: setup.Installed(k, setup.ConfigFile(k), "")})
	}
	return list
}

// Connect installs hooks for one agent. Only ever called from a user click.
func (a *App) Connect(id string) (string, error) {
	defer a.refreshAgents()
	if id == "claude" {
		n, err := setup.ClaudeInstall(a.S.HookPort, a.S.HookToken)
		if err != nil {
			return "", err
		}
		return itoa(n) + " profil · berlaku di sesi baru", nil
	}
	k := agents.Find(id)
	if k == nil || id == "claude" {
		return "", errors.New("agen tidak dikenal")
	}
	if err := setup.Install(k); err != nil {
		return "", err
	}
	return k.Note, nil
}

// Disconnect removes one agent's hooks. Only ever called from a user click.
func (a *App) Disconnect(id string) error {
	defer a.refreshAgents()
	if id == "claude" {
		return setup.ClaudeRemove()
	}
	k := agents.Find(id)
	if k == nil {
		return errors.New("agen tidak dikenal")
	}
	return setup.Remove(k)
}

func (a *App) WSLInstall(distro string) (string, error) {
	names, err := setup.WSLInstall(distro)
	if err != nil {
		return "", err
	}
	a.mu.Lock()
	found := false
	for _, d := range a.S.WSL {
		found = found || d == distro
	}
	if !found {
		a.S.WSL = append(a.S.WSL, distro)
	}
	s := a.S
	a.mu.Unlock()
	config.Save(s)
	a.refreshAgents()
	return names, nil
}

func (a *App) WSLRemove(distro string) error {
	err := setup.WSLRemove(distro)
	a.mu.Lock()
	kept := a.S.WSL[:0:0]
	for _, d := range a.S.WSL {
		if d != distro {
			kept = append(kept, d)
		}
	}
	a.S.WSL = kept
	s := a.S
	a.mu.Unlock()
	config.Save(s)
	a.refreshAgents()
	return err
}

// PairInfo: a new code and the QR link.
func (a *App) Pair() (code, link string) {
	// Neither relay nor Wi-Fi: the phone would have no way in, open the Wi-Fi listener
	if !a.Link.LAN() && a.Link.RelayBase() == "" {
		a.setLAN(true)
	}
	code = a.Link.NewCode()
	// Relay only: the QR carries just c= and r=
	var hosts []string
	if a.Link.LAN() {
		hosts = phone.Addresses()
	}
	link = phone.PairLink(hosts, a.PhonePort, code, a.Link.RelayBase())
	return
}

func itoa(n int) string {
	if n == 0 {
		return "0"
	}
	neg := n < 0
	if neg {
		n = -n
	}
	var b []byte
	for n > 0 {
		b = append([]byte{byte('0' + n%10)}, b...)
		n /= 10
	}
	if neg {
		b = append([]byte{'-'}, b...)
	}
	return string(b)
}

// refreshAgents tells the phone which agents are linked on this PC (protocol 6 "agents").
func (a *App) refreshAgents() {
	var list []core.AgentLink
	for _, ag := range a.Agents() {
		if ag.Present || ag.Linked {
			list = append(list, core.AgentLink{Kind: ag.ID, Linked: ag.Linked})
		}
	}
	a.mu.Lock()
	wsl := append([]string(nil), a.S.WSL...)
	a.mu.Unlock()
	for _, d := range wsl {
		list = append(list, core.AgentLink{Kind: "wsl:" + d, Linked: true})
	}
	a.Mgr.SetAgents(list)
}
