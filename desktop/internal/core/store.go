package core

import (
	"bytes"
	"encoding/json"
	"io"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"time"

	"agentbridge/internal/textfmt"
)

// sessions.json: the session list across restarts, the same format as Tepi and the Windows island:
//
//	{"v":1,"sessions":[{agent,id,cwd,project,profile,transcript,activity,last,started,handle}],"ended":[{id,at}]}
//
// Never prompts, tokens, approvals, held Stops or the phone queue.
const (
	StoreFile = "sessions.json"
	// Restored and found sessions live this long after their last sign of life
	KeepFor = 2 * time.Hour
	// Transcripts touched this recently count as running
	DiscoverWithin = 30 * time.Minute
	tailBytes      = 8 * 1024
	tailMax        = 64 * 1024
	activityMax    = 160
	maxStored      = 64
)

// Record is one remembered session.
type Record struct {
	Agent      string `json:"agent"`
	ID         string `json:"id"`
	Cwd        string `json:"cwd"`
	Project    string `json:"project"`
	Profile    string `json:"profile"`
	Transcript string `json:"transcript"`
	Activity   string `json:"activity"`
	Last       int64  `json:"last"`
	Started    int64  `json:"started"`
	Handle     int    `json:"handle"`
}

type endedRec struct {
	ID string `json:"id"`
	At int64  `json:"at"`
}

type storeFile struct {
	V        int        `json:"v"`
	Sessions []Record   `json:"sessions"`
	Ended    []endedRec `json:"ended"`
}

func fromMs(ms int64) time.Time {
	if ms <= 0 || ms > 1e14 {
		return time.Time{}
	}
	return time.UnixMilli(ms)
}

func msOf(t time.Time) int64 {
	if t.IsZero() {
		return 0
	}
	return t.UnixMilli()
}

// EncodeStore: same input, same bytes (compared to skip writes).
func EncodeStore(list []Record, ended map[string]time.Time) []byte {
	f := storeFile{V: 1, Sessions: []Record{}, Ended: []endedRec{}}
	for _, r := range list {
		if len(f.Sessions) >= maxStored {
			break
		}
		r.Activity = textfmt.OneLine(r.Activity, activityMax)
		f.Sessions = append(f.Sessions, r)
	}
	ids := make([]string, 0, len(ended))
	for id := range ended {
		ids = append(ids, id)
	}
	sort.Strings(ids)
	for _, id := range ids {
		f.Ended = append(f.Ended, endedRec{ID: id, At: msOf(ended[id])})
	}
	b, _ := json.Marshal(f)
	return b
}

// SaveStore writes atomically (temp file, then rename).
func SaveStore(path string, data []byte) error {
	if err := os.MkdirAll(filepath.Dir(path), 0o700); err != nil {
		return err
	}
	tmp := path + ".tmp"
	if err := os.WriteFile(tmp, data, 0o600); err != nil {
		return err
	}
	return os.Rename(tmp, path)
}

// LoadStore drops entries older than KeepFor; ended ids fill ended (kept as long).
func LoadStore(path string, now time.Time, ended map[string]time.Time) []Record {
	b, err := os.ReadFile(path)
	if err != nil {
		return nil
	}
	var f storeFile
	if json.Unmarshal(b, &f) != nil {
		return nil
	}
	cut := now.Add(-KeepFor)
	for _, e := range f.Ended {
		if at := fromMs(e.At); ValidID(e.ID) && at.After(cut) && ended != nil {
			ended[e.ID] = at
		}
	}
	var out []Record
	seen := map[string]bool{}
	for _, r := range f.Sessions {
		last := fromMs(r.Last)
		if !ValidID(r.ID) || r.Agent == "" || len(r.Agent) > 32 || !last.After(cut) || seen[r.ID] {
			continue
		}
		if _, gone := ended[r.ID]; gone {
			continue
		}
		seen[r.ID] = true
		if last.After(now) {
			r.Last = msOf(now)
		}
		if s := fromMs(r.Started); s.IsZero() || r.Started > r.Last {
			r.Started = r.Last
		}
		if !LocalTranscript(r.Transcript) {
			r.Transcript = ""
		}
		if r.Project == "" {
			r.Project = projectOf(r.Cwd, "")
		}
		if r.Handle < 0 {
			r.Handle = 0
		}
		r.Activity = textfmt.OneLine(r.Activity, activityMax)
		out = append(out, r)
		if len(out) >= maxStored {
			break
		}
	}
	return out
}

// ValidID: agent session ids are uuids or similar; nothing that could be a path.
func ValidID(id string) bool {
	if id == "" || len(id) > 128 {
		return false
	}
	for _, c := range id {
		if !(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '-' || c == '_' || c == '.') {
			return false
		}
	}
	return true
}

// LocalTranscript: a plain local .jsonl path, never a share (no network lookups from a stored path).
func LocalTranscript(p string) bool {
	if p == "" || len(p) > 1024 || strings.HasPrefix(p, `\\`) || strings.HasPrefix(p, "//") {
		return false
	}
	return (filepath.IsAbs(p) || strings.HasPrefix(p, "/")) && strings.HasSuffix(strings.ToLower(p), ".jsonl")
}

func projectOf(cwd, folder string) string {
	if n := LastPart(cwd); n != "" {
		return n
	}
	if cwd != "" {
		return cwd
	}
	// Claude Code's folder name: the path with separators as '-', not reversible; the tail reads best
	f := strings.Trim(folder, "-")
	if i := strings.LastIndex(f, "-"); i >= 0 && i < len(f)-1 {
		return f[i+1:]
	}
	return f
}

// profileOf: "" for ~/.claude, "kerja" for ~/.claude-kerja.
func profileOf(transcript string) string {
	p := strings.ToLower(strings.ReplaceAll(transcript, `\`, "/"))
	i := strings.Index(p, "/.claude")
	if i < 0 {
		return ""
	}
	rest := p[i+1:]
	if j := strings.Index(rest, "/"); j >= 0 {
		rest = rest[:j]
	}
	if rest == ".claude" {
		return ""
	}
	return strings.TrimPrefix(rest, ".claude-")
}

// Discover lists Claude Code sessions in <profile>/projects/*/<id>.jsonl written within DiscoverWithin.
// Read-only, the tail of each file only; nothing is logged or sent.
func Discover(profiles []string, now time.Time, skip map[string]bool) []Record {
	var found []Record
	cut := now.Add(-DiscoverWithin)
	for _, prof := range profiles {
		dirs, err := os.ReadDir(filepath.Join(prof, "projects"))
		if err != nil {
			continue
		}
		for _, d := range dirs {
			if !d.IsDir() {
				continue
			}
			dir := filepath.Join(prof, "projects", d.Name())
			files, err := os.ReadDir(dir)
			if err != nil {
				continue
			}
			for _, f := range files {
				name := f.Name()
				if f.IsDir() || !strings.HasSuffix(name, ".jsonl") {
					continue
				}
				id := strings.TrimSuffix(name, ".jsonl")
				// Old builds kept subagent sidechains beside the session
				if !ValidID(id) || strings.HasPrefix(id, "agent-") || skip[id] {
					continue
				}
				info, err := f.Info()
				if err != nil {
					continue
				}
				m := info.ModTime()
				if m.Before(cut) || m.After(now.Add(5*time.Minute)) {
					continue
				}
				r, ok := FromTranscript(filepath.Join(dir, name), d.Name())
				if !ok {
					continue
				}
				if m.After(now) {
					m = now
				}
				r.Last, r.Started = msOf(m), msOf(m)
				found = append(found, r)
			}
		}
	}
	sort.SliceStable(found, func(i, j int) bool { return found[i].Last > found[j].Last })
	if len(found) > maxStored {
		found = found[:maxStored]
	}
	return found
}

// FromTranscript: cwd from the newest whole JSON line in the last few KB; false when not a session file.
func FromTranscript(file, folder string) (Record, bool) {
	cwd, parsed := "", false
	for _, size := range []int64{tailBytes, tailMax} {
		tail, whole, ok := readTail(file, size)
		if !ok {
			return Record{}, false
		}
		lines := bytes.Split(tail, []byte("\n"))
		low := 1
		if whole {
			low = 0
		}
		for i := len(lines) - 1; i >= low; i-- {
			l := bytes.TrimSpace(lines[i])
			if len(l) < 2 || l[0] != '{' {
				continue
			}
			var o map[string]any
			if json.Unmarshal(l, &o) != nil {
				continue
			}
			parsed = true
			if c, _ := o["cwd"].(string); c != "" && len(c) < 1024 {
				cwd = c
				break
			}
		}
		if cwd != "" || whole {
			break
		}
	}
	if !parsed {
		return Record{}, false
	}
	return Record{Agent: "claude", ID: strings.TrimSuffix(filepath.Base(file), ".jsonl"), Cwd: cwd, Project: projectOf(cwd, folder), Profile: profileOf(file), Transcript: file}, true
}

func readTail(file string, size int64) ([]byte, bool, bool) {
	f, err := os.Open(file)
	if err != nil {
		return nil, false, false
	}
	defer f.Close()
	info, err := f.Stat()
	if err != nil {
		return nil, false, false
	}
	start := info.Size() - size
	if start < 0 {
		start = 0
	}
	if _, err := f.Seek(start, io.SeekStart); err != nil {
		return nil, false, false
	}
	b, err := io.ReadAll(io.LimitReader(f, size))
	if err != nil {
		return nil, false, false
	}
	return b, start == 0, true
}

// Liveness of a transcript since last.
type Liveness int

const (
	Same Liveness = iota
	Newer
	Gone
)

// CheckTranscript: written since last (returns the new time), or deleted. One stat.
func CheckTranscript(path string, last, now time.Time) (Liveness, time.Time) {
	if !LocalTranscript(path) {
		return Same, last
	}
	info, err := os.Stat(path)
	if os.IsNotExist(err) {
		// Whole folder gone too (drive away): not a deletion we can trust
		if st, e := os.Stat(filepath.Dir(path)); e == nil && st.IsDir() {
			return Gone, last
		}
		return Same, last
	}
	if err != nil {
		return Same, last
	}
	m := info.ModTime()
	if m.After(now) {
		m = now
	}
	if m.After(last.Add(time.Second)) {
		return Newer, m
	}
	return Same, last
}
