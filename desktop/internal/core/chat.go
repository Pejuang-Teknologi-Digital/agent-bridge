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
			if t := hookText(text); t != "" {
				items = append(items, chatItem(at, 0, "phone", t, ms))
			}
			return items
		}
		if ojson.True(o, "isMeta") || skipUser(text) {
			return items
		}
		return append(items, chatItem(at, 0, "user", text, ms))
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

// skipUser: slash commands, their output, reminders and interruptions are not chat.
func skipUser(text string) bool {
	for _, p := range []string{"<command-", "<local-command-", "<system-reminder>", "<bash-", "<user-prompt-submit-hook>", "[Request interrupted", "Caveat: "} {
		if strings.HasPrefix(text, p) {
			return true
		}
	}
	return false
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
