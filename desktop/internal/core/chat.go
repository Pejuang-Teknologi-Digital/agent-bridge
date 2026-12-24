package core

import (
	"bytes"
	"io"
	"os"
	"strings"
	"sync"
	"time"

	"agentbridge/internal/ojson"
	"agentbridge/internal/textfmt"
)

// Claude Code transcript (jsonl) as the phone's chat page (protocol 5). Read-only: the tail only,
// nothing written or logged. Same mapping as the Windows build (windows/src/AgentChat.cs).
const (
	ChatTail = 256 * 1024
	// A first look with fewer lines than this reads chatTailFirst once
	chatFew       = 20
	chatTailFirst = 1024 * 1024
	ChatMaxItems  = 40
	chatTextMax   = 4000
	chatToolMax   = 60
	chatTaskMax   = 80
	chatCharsMax  = 64000
	hookLead      = "Stop hook feedback:"
)

// ChatItem is one line of the chat page.
type ChatItem struct {
	// Stable per transcript line: byte offset of the line + block index within it
	Seq int64
	// user, assistant, tool, phone
	Role, Text string
	At         int64
}

func (c ChatItem) JSON() *ojson.Object {
	return ojson.New("seq", c.Seq, "role", c.Role, "text", c.Text, "at", c.At)
}

var chatCache struct {
	sync.Mutex
	path  string
	size  int64
	mod   time.Time
	start int64
	tail  int64
	items []ChatItem
}

// ReadChat: items after `after` (seq; -1 = from the start), the newest ChatMaxItems; more = older ones
// exist that are not listed.
func ReadChat(path string, after int64) ([]ChatItem, bool) {
	items, more, _ := ReadChatReset(path, after)
	return items, more
}

// ReadChatReset also says when the transcript got shorter or was replaced (the phone starts over).
func ReadChatReset(path string, after int64) ([]ChatItem, bool, bool) {
	all, start, size, ok := loadChat(path, ChatTail)
	if !ok {
		return []ChatItem{}, false, false
	}
	reset := false
	if after >= 0 && after >= size {
		reset, after = true, -1
	}
	if after < 0 && start > 0 && len(all) < chatFew {
		if w, ws, _, ok := loadChat(path, chatTailFirst); ok {
			all, start = w, ws
		}
	}
	items, more := chatPage(all, start, after)
	return items, more, reset
}

func chatPage(all []ChatItem, start, after int64) ([]ChatItem, bool) {
	list := []ChatItem{}
	for _, x := range all {
		if x.Seq > after {
			list = append(list, x)
		}
	}
	// Lines before the tail are not read: older ones exist
	more := start > 0 && after < start
	if len(list) > ChatMaxItems {
		list = list[len(list)-ChatMaxItems:]
		more = true
	}
	chars := 0
	for _, x := range list {
		chars += textfmt.Len(x.Text)
	}
	for len(list) > 1 && chars > chatCharsMax {
		chars -= textfmt.Len(list[0].Text)
		list = list[1:]
		more = true
	}
	return list, more
}

func loadChat(path string, tail int64) ([]ChatItem, int64, int64, bool) {
	st, err := os.Stat(path)
	if err != nil || st.IsDir() {
		return nil, 0, 0, false
	}
	chatCache.Lock()
	if chatCache.path == path && chatCache.size == st.Size() && chatCache.mod.Equal(st.ModTime()) && chatCache.tail == tail && chatCache.items != nil {
		items, start := chatCache.items, chatCache.start
		chatCache.Unlock()
		return items, start, st.Size(), true
	}
	chatCache.Unlock()
	f, err := os.Open(path)
	if err != nil {
		return nil, 0, 0, false
	}
	defer f.Close()
	size := st.Size()
	start := size - tail
	if start < 0 {
		start = 0
	}
	if _, err := f.Seek(start, io.SeekStart); err != nil {
		return nil, 0, 0, false
	}
	data, err := io.ReadAll(io.LimitReader(f, size-start))
	if err != nil {
		return nil, 0, 0, false
	}
	items := ParseChat(data, start)
	chatCache.Lock()
	chatCache.path, chatCache.size, chatCache.mod, chatCache.start, chatCache.tail, chatCache.items = path, size, st.ModTime(), start, tail, items
	chatCache.Unlock()
	return items, start, size, true
}

// ParseChat maps transcript bytes read from `offset`. A first piece cut mid-line (offset > 0) is
// skipped, and so is a last line without its newline (still being written).
func ParseChat(data []byte, offset int64) []ChatItem {
	items := []ChatItem{}
	i := 0
	if offset > 0 {
		nl := bytes.IndexByte(data, '\n')
		if nl < 0 {
			return items
		}
		i = nl + 1
	}
	for i < len(data) {
		end := bytes.IndexByte(data[i:], '\n')
		if end < 0 {
			break
		}
		line := bytes.TrimSpace(data[i : i+end])
		if len(line) > 1 && line[0] == '{' {
			items = mapChatLine(line, offset+int64(i), items)
		}
		i += end + 1
	}
	return items
}

func mapChatLine(line []byte, at int64, items []ChatItem) []ChatItem {
	o := ojson.ParseObject(line)
	if o == nil || ojson.True(o, "isSidechain") || ojson.True(o, "isCompactSummary") || ojson.True(o, "isVisibleInTranscriptOnly") || ojson.True(o, "isApiErrorMessage") {
		return items
	}
	typ := ojson.Str(o, "type")
	if typ != "user" && typ != "assistant" {
		return items
	}
	msg := ojson.Obj(o, "message")
	if msg == nil {
		return items
	}
	ms := chatTime(ojson.Str(o, "timestamp"))
	if typ == "user" {
		text, ok := userText(msg)
		if !ok {
			return items
		}
		// How a phone reply or queued command comes back: the Stop hook's reason
		if strings.HasPrefix(text, hookLead) || ojson.Str(ojson.Obj(o, "hookFeedback"), "event") == "Stop" {
			if t := hookText(stripReminders(text)); t != "" {
				items = append(items, chatItem(at, 0, "phone", t, ms))
			}
			return items
		}
		role, t := userChat(text)
		if role == "" || (role == "user" && ojson.True(o, "isMeta")) {
			return items
		}
		return append(items, chatItem(at, 0, role, t, ms))
	}
	for k, v := range ojson.Arr(msg, "content") {
		b, _ := v.(*ojson.Object)
		if b == nil {
			continue
		}
		switch ojson.Str(b, "type") {
		case "text":
			if t := strings.TrimSpace(ojson.Str(b, "text")); t != "" {
				items = append(items, chatItem(at, k, "assistant", t, ms))
			}
		case "tool_use":
			items = append(items, chatItem(at, k, "tool", ToolLine(ojson.Str(b, "name"), ojson.Obj(b, "input")), ms))
		}
		// thinking, redacted_thinking, others: not shown
	}
	return items
}

func chatItem(at int64, k int, role, text string, ms int64) ChatItem {
	text = textfmt.Visible(strings.ReplaceAll(text, "\r\n", "\n"))
	if textfmt.Len(text) > chatTextMax {
		text = textfmt.Cut(text, chatTextMax) + "…"
	}
	return ChatItem{Seq: at + int64(k), Role: role, Text: text, At: ms}
}

// userText: plain text of a user message; false for tool results, images only, or nothing.
func userText(msg *ojson.Object) (string, bool) {
	switch c := ojson.Get(msg, "content").(type) {
	case string:
		t := strings.TrimSpace(c)
		return t, t != ""
	case []any:
		var parts []string
		for _, x := range c {
			b, _ := x.(*ojson.Object)
			if b == nil {
				continue
			}
			switch ojson.Str(b, "type") {
			case "tool_result":
				return "", false
			case "text":
				parts = append(parts, ojson.Str(b, "text"))
			}
		}
		t := strings.TrimSpace(strings.Join(parts, "\n"))
		return t, t != ""
	}
	return "", false
}

// userChat: what a user line shows. role "user"; "tool" for a background task that ended; "" when it
// is not chat (harness tags, command output, interruptions, images only).
func userChat(text string) (string, string) {
	t := strings.TrimSpace(stripReminders(text))
	switch {
	case strings.HasPrefix(t, "<task-notification>"):
		return "tool", taskLine(t)
	case strings.HasPrefix(t, "<command-"):
		if s := slashLine(t); s != "" {
			return "user", s
		}
		return "", ""
	case skipUser(t):
		return "", ""
	}
	t = strings.TrimSpace(stripImages(t))
	if t == "" {
		return "", ""
	}
	return "user", t
}

// skipUser: command output, reminders, hook blocks and interruptions are not chat.
func skipUser(text string) bool {
	for _, p := range []string{"<command-", "<local-command-", "<system-reminder>", "<bash-", "<user-prompt-submit-hook>", "[Request interrupted", "Caveat: "} {
		if strings.HasPrefix(text, p) {
			return true
		}
	}
	return harnessTag(text)
}

// harnessTag: starts with a hyphenated lowercase tag such as <task-notification> or <local-command-stdout>.
func harnessTag(t string) bool {
	if !strings.HasPrefix(t, "<") {
		return false
	}
	end := strings.IndexByte(t, '>')
	if end < 4 {
		return false
	}
	name := t[1:end]
	if strings.HasPrefix(name, "-") || strings.HasSuffix(name, "-") || !strings.Contains(name, "-") {
		return false
	}
	for _, c := range name {
		if !(c >= 'a' && c <= 'z' || c == '-') {
			return false
		}
	}
	return true
}

// stripReminders drops <system-reminder>…</system-reminder> blocks (an unclosed one: to the end).
func stripReminders(s string) string {
	const open, closeTag = "<system-reminder>", "</system-reminder>"
	for {
		i := strings.Index(s, open)
		if i < 0 {
			return s
		}
		j := strings.Index(s[i:], closeTag)
		if j < 0 {
			return s[:i]
		}
		s = s[:i] + s[i+j+len(closeTag):]
	}
}

// stripImages drops "[Image #3]" and "[Image: source: …]" placeholders (and one space after).
func stripImages(s string) string {
	var b strings.Builder
	for {
		i := strings.Index(s, "[Image")
		if i < 0 {
			b.WriteString(s)
			return b.String()
		}
		end := strings.IndexByte(s[i:], ']')
		rest := s[i+6:]
		if end < 0 || !(strings.HasPrefix(rest, ":") || strings.HasPrefix(rest, " #") && allDigits(s[i+8:i+end])) {
			b.WriteString(s[:i+6])
			s = rest
			continue
		}
		b.WriteString(s[:i])
		s = strings.TrimPrefix(s[i+end+1:], " ")
	}
}

func allDigits(s string) bool {
	if s == "" {
		return false
	}
	for _, c := range s {
		if c < '0' || c > '9' {
			return false
		}
	}
	return true
}

// between: the text inside the first open…closeTag, "" without both.
func between(s, open, closeTag string) string {
	i := strings.Index(s, open)
	if i < 0 {
		return ""
	}
	s = s[i+len(open):]
	j := strings.Index(s, closeTag)
	if j < 0 {
		return ""
	}
	return s[:j]
}

// taskLine: "Tugas latar selesai: <summary>" from a <task-notification>.
func taskLine(t string) string {
	lead := "Tugas latar selesai"
	switch strings.TrimSpace(between(t, "<status>", "</status>")) {
	case "failed", "error":
		lead = "Tugas latar gagal"
	case "killed", "stopped", "cancelled", "canceled":
		lead = "Tugas latar dihentikan"
	}
	sum := textfmt.OneLine(between(t, "<summary>", "</summary>"), chatTaskMax+1)
	if textfmt.Len(sum) > chatTaskMax {
		sum = textfmt.Cut(sum, chatTaskMax) + "…"
	}
	if sum == "" {
		return lead
	}
	return lead + ": " + sum
}

// Built-in commands that only change the terminal: not chat
var quietCommands = map[string]bool{"clear": true, "exit": true, "quit": true, "model": true, "config": true, "status": true, "cost": true,
	"help": true, "context": true, "usage": true, "theme": true, "vim": true, "statusline": true, "doctor": true, "login": true, "logout": true,
	"resume": true, "mcp": true, "permissions": true, "hooks": true, "agents": true, "memory": true, "ide": true, "terminal-setup": true,
	"privacy-settings": true, "release-notes": true, "upgrade": true, "export": true, "add-dir": true, "todos": true, "bashes": true, "output-style": true}

// slashLine: "/review 12" from <command-name>/review</command-name>…<command-args>12</command-args>; "" without
// a name or for a built-in one.
func slashLine(t string) string {
	name := textfmt.OneLine(strings.TrimPrefix(strings.TrimSpace(between(t, "<command-name>", "</command-name>")), "/"), 60)
	if name == "" || quietCommands[name] {
		return ""
	}
	args := textfmt.OneLine(between(t, "<command-args>", "</command-args>"), chatToolMax+1)
	if textfmt.Len(args) > chatToolMax {
		args = textfmt.Cut(args, chatToolMax) + "…"
	}
	if args == "" {
		return "/" + name
	}
	return "/" + name + " " + args
}

// hookText: "Stop hook feedback:\n[curl …]: text" (older) or "Stop hook feedback:\ntext".
func hookText(text string) string {
	t := strings.TrimSpace(strings.TrimPrefix(text, hookLead))
	if strings.HasPrefix(t, "- ") {
		t = strings.TrimSpace(t[2:])
	}
	if strings.HasPrefix(t, "[") {
		closeAt := strings.Index(t, "]: ")
		nl := strings.IndexByte(t, '\n')
		if closeAt > 0 && (nl < 0 || closeAt < nl) {
			t = t[closeAt+3:]
		}
	}
	return strings.TrimSpace(t)
}

// ToolLine: "Bash · git status"; shell commands cut short (they can carry secrets).
func ToolLine(name string, input *ojson.Object) string {
	name = textfmt.OneLine(name, 60)
	if name == "" {
		name = "Tool"
	}
	if input == nil {
		input = ojson.New()
	}
	var what string
	switch {
	case name == "Bash" || name == "PowerShell":
		what = textfmt.OneLine(ojson.Str(input, "command"), chatToolMax+1)
		if textfmt.Len(what) > chatToolMax {
			what = textfmt.Cut(what, chatToolMax) + "…"
		}
	case strings.HasPrefix(name, "mcp__"):
		return textfmt.OneLine(Describe(name, input), 120)
	default:
		what = textfmt.OneLine(Describe(name, input), 80)
	}
	if what == "" {
		return name
	}
	return name + " · " + what
}

func chatTime(iso string) int64 {
	if iso == "" {
		return 0
	}
	t, err := time.Parse(time.RFC3339Nano, iso)
	if err != nil {
		return 0
	}
	return t.UnixMilli()
}
