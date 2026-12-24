package app

import (
	"crypto/rand"
	"crypto/subtle"
	_ "embed"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"net"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"runtime/debug"
	"strconv"
	"strings"
	"time"

	qrcode "github.com/skip2/go-qrcode"

	"agentbridge/internal/autostart"
	"agentbridge/internal/config"
	"agentbridge/internal/setup"
)

//go:embed page.html
var pageHTML string

// UI is the local settings page: loopback only, every request carries a random session key.
type UI struct {
	app  *App
	key  string
	port int
	srv  *http.Server
}

func NewUI(a *App) *UI {
	b := make([]byte, 24)
	rand.Read(b)
	return &UI{app: a, key: hex.EncodeToString(b)}
}

func (u *UI) Start() error {
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		return err
	}
	u.port = ln.Addr().(*net.TCPAddr).Port
	u.srv = &http.Server{Handler: u, ReadHeaderTimeout: 10 * time.Second}
	go u.srv.Serve(ln)
	return nil
}

func (u *UI) Stop() {
	if u.srv != nil {
		u.srv.Close()
	}
}

// URL opens the page; the key is in the URL so only this user's browser session gets in.
func (u *UI) URL() string { return "http://127.0.0.1:" + strconv.Itoa(u.port) + "/?k=" + u.key }

func (u *UI) ok(r *http.Request) bool {
	// DNS rebinding: only our own host name
	if r.Host != "127.0.0.1:"+strconv.Itoa(u.port) {
		return false
	}
	k := r.URL.Query().Get("k")
	if k == "" {
		k = r.Header.Get("X-UI-Key")
	}
	if subtle.ConstantTimeCompare([]byte(k), []byte(u.key)) != 1 {
		return false
	}
	// Actions: same-origin only
	if r.Method != http.MethodGet {
		if o := r.Header.Get("Origin"); o != "" && o != "http://"+r.Host {
			return false
		}
		if r.Header.Get("X-UI-Key") == "" {
			return false
		}
	}
	return true
}

func writeJSON(w http.ResponseWriter, v any) {
	w.Header().Set("Content-Type", "application/json")
	w.Header().Set("Cache-Control", "no-store")
	json.NewEncoder(w).Encode(v)
}

func (u *UI) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	w.Header().Set("X-Frame-Options", "DENY")
	w.Header().Set("Referrer-Policy", "no-referrer")
	if !u.ok(r) {
		http.Error(w, "forbidden", 403)
		return
	}
	// Everything that changes something is POST with the X-UI-Key header
	if p := r.URL.Path; r.Method != http.MethodPost && p != "/" && p != "/api/status" && p != "/api/wsl" {
		http.Error(w, "method", 405)
		return
	}
	var in map[string]any
	if r.Method == http.MethodPost {
		body, _ := io.ReadAll(io.LimitReader(r.Body, 64*1024))
		json.Unmarshal(body, &in)
	}
	str := func(k string) string { s, _ := in[k].(string); return s }
	boolean := func(k string) bool { b, _ := in[k].(bool); return b }
	fail := func(err error) {
		writeJSON(w, map[string]any{"ok": false, "error": err.Error()})
	}
	a := u.app
	switch r.URL.Path {
	case "/":
		w.Header().Set("Content-Type", "text/html; charset=utf-8")
		w.Header().Set("Cache-Control", "no-store")
		w.Header().Set("Content-Security-Policy", "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; connect-src 'self'")
		io.WriteString(w, pageFor(loadPrefs()))
	case "/api/status":
		st := a.Status()
		writeJSON(w, map[string]any{"ok": true, "status": st, "autostart": autostart.Enabled(), "os": runtime.GOOS, "code": a.Link.Code(), "version": version()})
	case "/api/prefs":
		if err := savePrefs(uiPrefs{Theme: str("theme"), Lang: str("lang")}); err != nil {
			fail(err)
			return
		}
		writeJSON(w, map[string]any{"ok": true})
	case "/api/pair":
		code, link := a.Pair()
		png, err := qrcode.Encode(link, qrcode.Medium, 320)
		if err != nil {
			fail(err)
			return
		}
		writeJSON(w, map[string]any{"ok": true, "code": code, "link": link, "qr": "data:image/png;base64," + base64.StdEncoding.EncodeToString(png)})
	case "/api/forget":
		a.Link.Forget()
		a.changed()
		writeJSON(w, map[string]any{"ok": true})
	case "/api/agent":
		id := str("id")
		var msg string
		var err error
		if boolean("on") {
			msg, err = a.Connect(id)
		} else {
			err = a.Disconnect(id)
			msg = "hook dihapus"
		}
		a.changed()
		if err != nil {
			fail(err)
			return
		}
		writeJSON(w, map[string]any{"ok": true, "msg": msg})
	case "/api/relay":
		var team *string
		if t, ok := in["team"].(string); ok {
			team = &t
		}
		if err := a.SetRelay(boolean("on"), str("url"), team); err != nil {
			fail(err)
			return
		}
		writeJSON(w, map[string]any{"ok": true})
	case "/api/join":
		if err := a.JoinInvite(str("code")); err != nil {
			fail(err)
			return
		}
		writeJSON(w, map[string]any{"ok": true})
	case "/api/invite":
		code := a.InviteCode()
		if code == "" {
			fail(errors.New("isi alamat relay dan kode tim dulu"))
			return
		}
		writeJSON(w, map[string]any{"ok": true, "code": code})
	case "/api/reply":
		wait, _ := in["wait"].(float64)
		a.SetReply(boolean("on"), int(wait))
		writeJSON(w, map[string]any{"ok": true})
	case "/api/connect-all":
		done, failed := a.ConnectAll()
		a.changed()
		writeJSON(w, map[string]any{"ok": len(failed) == 0, "done": done, "failed": failed})
	case "/api/lan":
		a.SetLAN(boolean("on"))
		writeJSON(w, map[string]any{"ok": true})
	case "/api/queue":
		a.SetQueue(boolean("on"))
		writeJSON(w, map[string]any{"ok": true})
	case "/api/chat":
		a.SetChat(boolean("on"))
		writeJSON(w, map[string]any{"ok": true})
	case "/api/discover":
		a.SetDiscover(boolean("on"))
		writeJSON(w, map[string]any{"ok": true})
	case "/api/autostart":
		if err := autostart.Set(boolean("on")); err != nil {
			fail(err)
			return
		}
		writeJSON(w, map[string]any{"ok": true})
	case "/api/wsl":
		if r.Method == http.MethodGet {
			type row struct {
				Name, Linked string
			}
			var rows []row
			for _, d := range setup.Distros() {
				rows = append(rows, row{d, setup.WSLStatus(d)})
			}
			writeJSON(w, map[string]any{"ok": true, "distros": rows})
			return
		}
		var msg string
		var err error
		if boolean("on") {
			msg, err = a.WSLInstall(str("distro"))
		} else {
			err = a.WSLRemove(str("distro"))
		}
		if err != nil {
			fail(err)
			return
		}
		writeJSON(w, map[string]any{"ok": true, "msg": msg})
	case "/api/ssh":
		dir, err := setup.SSHMake(filepath.Join(config.Dir(), "ssh"), a.S.HookPort, a.S.HookToken)
		if err != nil {
			fail(err)
			return
		}
		OpenPath(dir)
		writeJSON(w, map[string]any{"ok": true, "dir": dir})
	default:
		http.NotFound(w, r)
	}
}

// Version is set at build time (-ldflags "-X agentbridge/internal/app.Version=1.2.3"); else the module version.
var Version = "0.1.0"

func version() string {
	if Version != "" {
		return Version
	}
	if bi, ok := debug.ReadBuildInfo(); ok && bi.Main.Version != "" && bi.Main.Version != "(devel)" {
		return bi.Main.Version
	}
	return "dev"
}

// uiPrefs: the page's own look, kept beside config.json (the page's port, and so its browser storage, changes every run).
type uiPrefs struct {
	Theme string `json:"theme"` // system, dark, light
	Lang  string `json:"lang"`  // id, en
}

func prefsFile() string { return filepath.Join(config.Dir(), "ui.json") }

func (p uiPrefs) clean() uiPrefs {
	if p.Theme != "dark" && p.Theme != "light" {
		p.Theme = "system"
	}
	if p.Lang != "en" {
		p.Lang = "id"
	}
	return p
}

func loadPrefs() uiPrefs {
	var p uiPrefs
	if b, err := os.ReadFile(prefsFile()); err == nil {
		json.Unmarshal(b, &p)
	}
	return p.clean()
}

func savePrefs(p uiPrefs) error {
	b, _ := json.Marshal(p.clean())
	if err := os.MkdirAll(config.Dir(), 0o700); err != nil {
		return err
	}
	return os.WriteFile(prefsFile(), b, 0o600)
}

// pageHead is the page's root tag; theme and language go in before it is served (no flash).
const pageHead = `<html lang="id" data-theme="system">`

func pageFor(p uiPrefs) string {
	p = p.clean()
	return strings.Replace(pageHTML, pageHead, `<html lang="`+p.Lang+`" data-theme="`+p.Theme+`">`, 1)
}

// OpenPage shows the settings page. On Windows it opens as its own app window in Edge or Chrome
// (--app: no tabs or address bar); elsewhere, or when neither is found, in the default browser.
func OpenPage(url string) {
	if exe := appBrowser(); exe != "" {
		c := exec.Command(exe, "--app="+url, "--window-size=980,700")
		c.Env = os.Environ()
		if err := c.Start(); err == nil {
			go c.Wait()
			return
		}
	}
	OpenPath(url)
}

func appBrowser() string {
	if runtime.GOOS != "windows" {
		return ""
	}
	var bases []string
	for _, v := range []string{"ProgramFiles(x86)", "ProgramFiles", "LocalAppData"} {
		if d := os.Getenv(v); d != "" {
			bases = append(bases, d)
		}
	}
	for _, rel := range []string{`Microsoft\Edge\Application\msedge.exe`, `Google\Chrome\Application\chrome.exe`} {
		for _, b := range bases {
			p := filepath.Join(b, rel)
			if st, err := os.Stat(p); err == nil && !st.IsDir() {
				return p
			}
		}
	}
	return ""
}

// OpenPath opens a URL or folder with the OS default handler.
func OpenPath(target string) {
	var c *exec.Cmd
	switch runtime.GOOS {
	case "windows":
		c = exec.Command("rundll32", "url.dll,FileProtocolHandler", target)
	case "darwin":
		c = exec.Command("open", target)
	default:
		c = exec.Command("xdg-open", target)
	}
	c.Env = os.Environ()
	if err := c.Start(); err == nil {
		go c.Wait()
	}
}
