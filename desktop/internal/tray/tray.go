// Package tray is the tray icon (Windows) / menu bar item (macOS).
package tray

import (
	"image/color"
	"runtime"
	"strconv"
	"sync"
	"time"

	"fyne.io/systray"

	"agentbridge/internal/app"
	"agentbridge/internal/autostart"
)

type agentItem struct {
	id   string
	item *systray.MenuItem
}

type Tray struct {
	a  *app.App
	ui *app.UI

	phone, relay, agentsLine, pending *systray.MenuItem
	agents                            []agentItem
	start                             *systray.MenuItem
	iconIdle, iconBusy                []byte
	refresh                           chan struct{}
	mu                                sync.Mutex
}

// Run blocks until Quit; must be called on the main goroutine.
func Run(a *app.App, ui *app.UI) {
	t := &Tray{a: a, ui: ui, refresh: make(chan struct{}, 1)}
	a.Changed = t.kick
	systray.Run(t.ready, func() {})
}

func (t *Tray) kick() {
	select {
	case t.refresh <- struct{}{}:
	default:
	}
}

func (t *Tray) icons() {
	if runtime.GOOS == "darwin" {
		black := color.NRGBA{0, 0, 0, 255}
		t.iconIdle = drawIcon(44, black, black, false)
		t.iconBusy = drawIcon(44, black, black, true)
		return
	}
	white := color.NRGBA{235, 238, 245, 255}
	orange := color.NRGBA{255, 149, 0, 255}
	t.iconIdle = toICO(drawIcon(32, white, orange, false), 32)
	t.iconBusy = toICO(drawIcon(32, white, orange, true), 32)
}

func (t *Tray) setIcon(busy bool) {
	ic := t.iconIdle
	if busy {
		ic = t.iconBusy
	}
	if runtime.GOOS == "darwin" {
		systray.SetTemplateIcon(ic, ic)
	} else {
		systray.SetIcon(ic)
	}
}

func (t *Tray) ready() {
	t.icons()
	t.setIcon(false)
	if runtime.GOOS != "darwin" {
		systray.SetTitle("agent-bridge")
	}
	systray.SetTooltip("agent-bridge")

	t.phone = systray.AddMenuItem("HP: -", "")
	t.phone.Disable()
	t.relay = systray.AddMenuItem("Relay: mati", "")
	t.relay.Disable()
	t.agentsLine = systray.AddMenuItem("Agen: -", "")
	t.agentsLine.Disable()
	t.pending = systray.AddMenuItem("", "")
	t.pending.Disable()
	t.pending.Hide()
	systray.AddSeparator()

	pair := systray.AddMenuItem("Pasangkan HP", "Tampilkan QR dan kode")
	settings := systray.AddMenuItem("Pengaturan…", "Relay, kode tim, WSL, SSH")
	systray.AddSeparator()
	for _, ag := range t.a.Agents() {
		it := systray.AddMenuItem(ag.Label, "")
		t.agents = append(t.agents, agentItem{ag.ID, it})
		go t.agentClicks(ag.ID, it)
	}
	systray.AddSeparator()
	t.start = systray.AddMenuItemCheckbox("Mulai saat login", "", autostart.Enabled())
	quit := systray.AddMenuItem("Keluar", "")

	go func() {
		for {
			select {
			case <-pair.ClickedCh:
				app.OpenPage(t.ui.URL() + "#pair")
			case <-settings.ClickedCh:
				app.OpenPage(t.ui.URL())
			case <-t.start.ClickedCh:
				on := !t.start.Checked()
				if autostart.Set(on) == nil {
					if on {
						t.start.Check()
					} else {
						t.start.Uncheck()
					}
				}
			case <-quit.ClickedCh:
				systray.Quit()
				return
			}
		}
	}()
	go func() {
		tick := time.NewTicker(5 * time.Second)
		defer tick.Stop()
		t.update()
		for {
			select {
			case <-t.refresh:
			case <-tick.C:
			}
			t.update()
		}
	}()
}

func (t *Tray) agentClicks(id string, it *systray.MenuItem) {
	for range it.ClickedCh {
		linked := false
		for _, ag := range t.a.Agents() {
			if ag.ID == id {
				linked = ag.Linked
			}
		}
		// Hooks change only here, on the user's click
		if linked {
			t.a.Disconnect(id)
		} else {
			t.a.Connect(id)
		}
		t.update()
	}
}

func (t *Tray) update() {
	t.mu.Lock()
	defer t.mu.Unlock()
	st := t.a.Status()
	switch {
	case !st.Paired:
		t.phone.SetTitle("HP: belum dipasangkan")
	case st.Online:
		t.phone.SetTitle("HP: " + nonEmpty(st.Device, "tersambung") + " · online")
	default:
		t.phone.SetTitle("HP: " + nonEmpty(st.Device, "tersambung") + " · offline")
	}
	switch {
	case !st.RelayOn:
		t.relay.SetTitle("Relay: mati")
	case st.RelayUp:
		t.relay.SetTitle("Relay: tersambung")
	default:
		t.relay.SetTitle("Relay: terputus")
	}
	var names []string
	for _, ag := range st.Agents {
		if ag.Linked {
			names = append(names, ag.Label)
		}
		for _, it := range t.agents {
			if it.id != ag.ID {
				continue
			}
			if ag.Linked {
				it.item.SetTitle("Lepas " + ag.Label)
			} else {
				it.item.SetTitle("Hubungkan " + ag.Label)
			}
		}
	}
	if len(names) == 0 {
		t.agentsLine.SetTitle("Agen: belum terhubung")
	} else {
		t.agentsLine.SetTitle("Agen: " + join(names))
	}
	if st.Pending > 0 {
		t.pending.SetTitle(strconv.Itoa(st.Pending) + " menunggu jawaban HP")
		t.pending.Show()
	} else {
		t.pending.Hide()
	}
	t.setIcon(st.Pending > 0)
	tip := "agent-bridge"
	if len(st.Errors) > 0 {
		tip += " · " + st.Errors[0]
	}
	systray.SetTooltip(tip)
}

func nonEmpty(s, d string) string {
	if s == "" {
		return d
	}
	return s
}

func join(list []string) string {
	out := ""
	for i, s := range list {
		if i > 0 {
			out += ", "
		}
		out += s
	}
	return out
}
