package core

import (
	"net/url"
	"strconv"
	"strings"
	"time"

	"agentbridge/internal/ojson"
	"agentbridge/internal/textfmt"
)

func itoa(n int) string { return strconv.Itoa(n) }

// Describe is a short line for a tool call (Tepi's AgentHub.Describe).
func Describe(tool string, input *ojson.Object) string {
	if input == nil {
		return tool
	}
	switch tool {
	case "Bash", "PowerShell":
		return textfmt.OneLine(ojson.Str(input, "command"), 400)
	case "Read", "Write", "Edit", "NotebookEdit":
		return LastPart(ojson.Str(input, "file_path"))
	case "Grep", "Glob":
		return ojson.Str(input, "pattern")
	case "WebFetch":
		raw := ojson.Str(input, "url")
		if u, err := url.Parse(raw); err == nil && u.IsAbs() && u.Host != "" {
			p := u.EscapedPath()
			if p == "" {
				p = "/"
			}
			return u.Hostname() + p
		}
		return raw
	case "WebSearch":
		return ojson.Str(input, "query")
	case "Agent", "Task":
		return textfmt.OneLine(ojson.Str(input, "description"), 120)
	case "Skill":
		return ojson.Str(input, "skill")
	case "AskUserQuestion":
		qs := ojson.Arr(input, "questions")
		if len(qs) > 0 {
			return textfmt.OneLine(ojson.Str(qs[0], "question"), 160)
		}
		return ""
	case "ExitPlanMode":
		first := strings.Split(strings.TrimSpace(ojson.Str(input, "plan")), "\n")[0]
		return textfmt.OneLine(strings.TrimLeft(first, "# "), 120)
	}
	if strings.HasPrefix(tool, "mcp__") {
		bits := strings.Split(tool, "__")
		if len(bits) >= 3 {
			return bits[1] + " · " + bits[2]
		}
		return tool
	}
	return ""
}

// LastPart is the last path segment.
func LastPart(path string) string {
	p := strings.TrimRight(path, `\/`)
	return p[strings.LastIndexAny(p, `\/`)+1:]
}

func ToolLabel(tool string) string {
	switch tool {
	case "Bash", "PowerShell", "Edit":
		return tool
	case "Read":
		return "Baca"
	case "Write":
		return "Tulis"
	case "Grep":
		return "Cari"
	case "Glob":
		return "Cari berkas"
	case "WebFetch":
		return "Buka web"
	case "WebSearch":
		return "Cari web"
	case "Agent", "Task":
		return "Subagent"
	case "TodoWrite":
		return "Todo"
	case "AskUserQuestion":
		return "Pertanyaan"
	case "ExitPlanMode":
		return "Rencana"
	}
	if strings.HasPrefix(tool, "mcp__") {
		return "MCP"
	}
	return tool
}

func lineCount(s string) int {
	if s == "" {
		return 0
	}
	return strings.Count(s, "\n") + 1
}

func duration(d time.Duration) string {
	switch {
	case d < time.Minute:
		s := int(d.Seconds())
		if s < 1 {
			s = 1
		}
		return itoa(s) + " dtk"
	case d < time.Hour:
		return itoa(int(d.Minutes())) + " mnt"
	}
	return itoa(int(d.Hours())) + " jam " + itoa(int(d.Minutes())%60) + " mnt"
}

func plain(input *ojson.Object, key string) (string, bool) {
	v, ok := input.Get(key)
	s, isStr := v.(string)
	return s, ok && isStr
}

func prefixLines(mark, text string) string {
	return mark + strings.ReplaceAll(strings.ReplaceAll(text, "\r", ""), "\n", "\n"+mark)
}

// detail is everything that will run or be written.
func detail(tool string, input *ojson.Object) string {
	if input == nil {
		return ""
	}
	d, has := "", false
	if tool == "Bash" || tool == "PowerShell" {
		d, has = plain(input, "command")
	}
	if path, ok := plain(input, "file_path"); !has && ok {
		switch tool {
		case "Edit":
			all := ""
			if ojson.True(input, "replace_all") {
				all = " · semua kemunculan"
			}
			o, _ := plain(input, "old_string")
			n, _ := plain(input, "new_string")
			d, has = path+all+"\n"+prefixLines("- ", o)+"\n"+prefixLines("+ ", n), true
		case "MultiEdit":
			var b strings.Builder
			b.WriteString(path)
			edits := ojson.Arr(input, "edits")
			for i, e := range edits {
				eo, ok := e.(*ojson.Object)
				if !ok {
					continue
				}
				b.WriteString("\n@@ " + itoa(i+1) + "/" + itoa(len(edits)))
				if ojson.True(eo, "replace_all") {
					b.WriteString(" · semua kemunculan")
				}
				o, _ := plain(eo, "old_string")
				n, _ := plain(eo, "new_string")
				b.WriteString("\n" + prefixLines("- ", o) + "\n" + prefixLines("+ ", n))
			}
			d, has = b.String(), true
		case "Write":
			c, _ := plain(input, "content")
			d, has = path+"\n"+c, true
		case "Read":
			d, has = path, true
		}
	}
	if !has && tool == "NotebookEdit" {
		d, has = ojson.Str(input, "notebook_path")+" · "+ojson.Str(input, "edit_mode")+" "+ojson.Str(input, "cell_id")+"\n"+ojson.Str(input, "new_source"), true
	}
	if !has && tool == "WebFetch" {
		d, has = plain(input, "url")
	}
	if !has {
		d = ojson.String(input)
	}
	return strings.ReplaceAll(d, "\r", "")
}

// hasDiff: Tepi shows a scrollable diff for these, never "truncated".
func hasDiff(tool string) bool {
	return tool == "Edit" || tool == "MultiEdit" || tool == "Write" || tool == "apply_patch"
}

func changeSummary(tool string, input *ojson.Object) string {
	if input == nil {
		return ""
	}
	switch tool {
	case "Edit":
		return "ganti " + itoa(lineCount(ojson.Str(input, "old_string"))) + " baris jadi " + itoa(lineCount(ojson.Str(input, "new_string"))) + " baris"
	case "Write":
		return "tulis " + itoa(lineCount(ojson.Str(input, "content"))) + " baris"
	case "MultiEdit":
		return itoa(len(ojson.Arr(input, "edits"))) + " perubahan"
	case "NotebookEdit":
		return "ubah sel notebook"
	}
	return ""
}

// Phone card limits: its confirmation prints 120 characters.
const (
	phoneDetail = 1500
	phoneShown  = 120
	phoneRows   = 4
	phoneCols   = 36
	planMax     = 30000
	detailMax   = 8000
)

// phoneCut: the phone shows only part.
func phoneCut(a *Approval, whole bool) bool {
	return a.Truncated || textfmt.Len(a.Detail) > phoneDetail || (!whole && (textfmt.Len(a.Line) > phoneShown || phoneWrap(a.Line) > phoneRows))
}

// phoneWrap counts rows on the narrowest phone card.
func phoneWrap(line string) int {
	rows, at := 1, 0
	for _, word := range strings.Split(line, " ") {
		n := textfmt.Len(word)
		if at > 0 && at+1+n > phoneCols {
			rows++
			at = 0
		}
		if at > 0 {
			at++
		}
		at += n
		for ; at > phoneCols; at -= phoneCols {
			rows++
		}
	}
	return rows
}

// phoneLine: file changes show place and size; others everything.
func phoneLine(tool string, input *ojson.Object, det string) string {
	if tool == "Edit" || tool == "Write" || tool == "MultiEdit" || tool == "NotebookEdit" {
		return textfmt.OneLine(strings.Split(det, "\n")[0], 300)
	}
	all := textfmt.OneLine(strings.ReplaceAll(strings.TrimSpace(det), "\n", " ¶ "), 300)
	key := Describe(tool, input)
	if strings.HasPrefix(tool, "mcp__") {
		if all == "{}" {
			return key
		}
		return key + " " + all
	}
	if all == "" || (input != nil && input.Len() == 1 && containsValue(input, key)) {
		return textfmt.Visible(key)
	}
	return all
}

func containsValue(o *ojson.Object, s string) bool {
	for _, k := range o.Keys() {
		v, _ := o.Get(k)
		if x, ok := v.(string); ok && x == s {
			return true
		}
	}
	return false
}

func cutRunes(s string, n int) string { return textfmt.Cut(s, n) }
