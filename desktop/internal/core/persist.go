package core

import (
	"sort"
	"time"
)

// IdleNote is the phone activity of a restored session: commands wait for its next Stop hook.
const IdleNote = "diam — dikirim saat sesi dipakai lagi"

// Restore loads sessions.json (call before the hub starts). discover: also Claude Code
// sessions that started before this app (read-only scan, in the background).
func (m *Manager) Restore(discover bool) {
	if m.StorePath == "" {
		return
	}
	m.mu.Lock()
	list := LoadStore(m.StorePath, m.now(), m.ended)
	max := 0
	for _, r := range list {
		if r.Handle > max {
			max = r.Handle
		}
	}
	reserveHandles(max)
	for _, r := range list {
		m.adopt(r, true)
	}
	m.publish()
	m.mu.Unlock()
	m.changed()
	if discover {
		go m.Discover()
	}
}

// Discover adds Claude Code sessions whose transcripts moved in the last 30 minutes, as idle.
func (m *Manager) Discover() {
	m.mu.Lock()
	skip := map[string]bool{}
	for id := range m.sessions {
		skip[id] = true
	}
	for id := range m.ended {
		skip[id] = true
	}
	profiles := m.Profiles
	now := m.now()
	m.mu.Unlock()
	if profiles == nil {
		return
	}
	found := Discover(profiles(), now, skip)
	if len(found) == 0 {
		return
	}
	m.mu.Lock()
	for _, r := range found {
		m.adopt(r, false)
	}
	m.publish()
	m.mu.Unlock()
	m.changed()
}

// adopt (under mu): false when already known or ended.
func (m *Manager) adopt(r Record, keepHandle bool) bool {
	if _, ok := m.sessions[r.ID]; ok {
		return false
	}
	if _, ok := m.ended[r.ID]; ok {
		return false
	}
	s := newSession(r.ID)
	s.Agent, s.Cwd, s.Project, s.Profile, s.Transcript, s.Activity = r.Agent, r.Cwd, r.Project, r.Profile, r.Transcript, r.Activity
	s.Last, s.Started = fromMs(r.Last), fromMs(r.Started)
	s.State, s.Dormant = Ready, true
	if keepHandle && r.Handle > 0 {
		taken := false
		for _, x := range m.sessions {
			taken = taken || x.Handle == r.Handle
		}
		if !taken {
			s.Handle = r.Handle
		}
	}
	m.sessions[r.ID] = s
	return true
}

// snapshot (under mu): live sessions newest first, ended tombstones younger than KeepFor.
func (m *Manager) snapshot() []byte {
	now := m.now()
	for id, at := range m.ended {
		if now.Sub(at) > KeepFor {
			delete(m.ended, id)
		}
	}
	ss := make([]*Session, 0, len(m.sessions))
	for _, s := range m.sessions {
		if s.State != Ended && s.ID != "" {
			ss = append(ss, s)
		}
	}
	sort.SliceStable(ss, func(i, j int) bool {
		if !ss[i].Last.Equal(ss[j].Last) {
			return ss[i].Last.After(ss[j].Last)
		}
		return ss[i].ID < ss[j].ID
	})
	list := make([]Record, 0, len(ss))
	for _, s := range ss {
		list = append(list, Record{Agent: s.Agent, ID: s.ID, Cwd: s.Cwd, Project: s.Project, Profile: s.Profile, Transcript: s.Transcript,
			Activity: safeActivity(s), Last: msOf(s.Last), Started: msOf(s.Started), Handle: s.Handle})
	}
	return EncodeStore(list, m.ended)
}

// saveSoon (under mu): one write about a second after the first change.
func (m *Manager) saveSoon() {
	if m.StorePath == "" || m.saveTimer != nil {
		return
	}
	m.saveTimer = time.AfterFunc(time.Second, m.SaveNow)
}

// SaveNow writes sessions.json if it changed (timer, and at exit).
func (m *Manager) SaveNow() {
	if m.StorePath == "" {
		return
	}
	m.saveMu.Lock()
	defer m.saveMu.Unlock()
	m.mu.Lock()
	if m.saveTimer != nil {
		m.saveTimer.Stop()
		m.saveTimer = nil
	}
	b := m.snapshot()
	m.mu.Unlock()
	if string(b) == m.stored {
		return
	}
	if SaveStore(m.StorePath, b) == nil {
		m.stored = string(b)
	}
}

// safeActivity: shell commands can carry secrets, only the tool name is stored for them.
func safeActivity(s *Session) string {
	if s.Dormant {
		return s.Activity
	}
	if s.Tool == "Bash" || s.Tool == "PowerShell" {
		return s.Tool
	}
	return s.Activity
}
