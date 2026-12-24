package core

import (
	"crypto/sha256"
	"encoding/hex"
	"strings"
	"unicode"

	"agentbridge/internal/ojson"
	"agentbridge/internal/textfmt"
)

// Ported from Tepi's AgentAsk.cs: AskUserQuestion and ExitPlanMode get real answers, not allow/deny.

const (
	// Phone protocol: 2 = kind, questions, plan, answers; 3 = finished, reply, similar; 4 = command queue;
	// 5 = sessions[].wait/waitUntil, queue[].state/sentAt, decide {chat}; 6 = sessions[].model/ctx/cost, quota, agents
	Protocol = 6
	// Plan text sent to the phone
	PlanPhoneMax = 6 * 1024
	// Free text answer, feedback
	AnswerMax    = 2000
	questionsMax = 4
	optionsMax   = 6
)

type AskOption struct{ Label, Description string }

type AskQuestion struct {
	Question, Header string
	Multi            bool
	Options          []AskOption
}

func Rich(tool string) bool { return tool == "AskUserQuestion" || tool == "ExitPlanMode" }

func KindOf(tool string) string {
	switch tool {
	case "AskUserQuestion":
		return "question"
	case "ExitPlanMode":
		return "plan"
	}
	return "permission"
}

func Questions(input *ojson.Object) []AskQuestion {
	var list []AskQuestion
	for _, o := range ojson.Arr(input, "questions") {
		d, ok := o.(*ojson.Object)
		if !ok {
			continue
		}
		q := AskQuestion{Question: ojson.Str(d, "question"), Header: ojson.Str(d, "header"), Multi: ojson.Str(d, "multiSelect") == "True"}
		if q.Question == "" {
			continue
		}
		for _, x := range ojson.Arr(d, "options") {
			od, _ := x.(*ojson.Object)
			label := ""
			if od != nil {
				label = ojson.Str(od, "label")
			} else if s, ok := x.(string); ok {
				label = s
			}
			if label == "" {
				continue
			}
			desc := ""
			if od != nil {
				desc = ojson.Str(od, "description")
			}
			q.Options = append(q.Options, AskOption{Label: label, Description: desc})
			if len(q.Options) >= optionsMax {
				break
			}
		}
		list = append(list, q)
		if len(list) >= questionsMax {
			break
		}
	}
	return list
}

// Prepare fills an approval from the raw tool input.
func Prepare(a *Approval, tool string, input *ojson.Object) {
	a.Kind = KindOf(tool)
	a.Input = input
	if a.Input == nil {
		a.Input = ojson.New()
	}
	if a.Kind == "question" {
		a.Questions = Questions(a.Input)
		// Nothing to show: plain allow/deny card
		if len(a.Questions) == 0 {
			a.Kind = "permission"
			a.Questions = nil
		}
	} else if a.Kind == "plan" {
		a.Plan = strings.ReplaceAll(ojson.Str(a.Input, "plan"), "\r", "")
	}
}

// Joined is the multi-select and "Other" format, in one place.
func Joined(labels []string, other string) string {
	parts := append([]string(nil), labels...)
	if other != "" {
		parts = append(parts, other)
	}
	return strings.Join(parts, ", ")
}

// Value is the answer for one question given picked option indexes and "Other" text; ok=false while unanswered.
func Value(q AskQuestion, picked []int, other string) (string, bool) {
	other = Clean(other)
	if !q.Multi {
		if other != "" {
			return other, true
		}
		if len(picked) > 0 && picked[0] >= 0 && picked[0] < len(q.Options) {
			return q.Options[picked[0]].Label, true
		}
		return "", false
	}
	var labels []string
	for i, op := range q.Options {
		for _, p := range picked {
			if p == i {
				labels = append(labels, op.Label)
				break
			}
		}
	}
	if len(labels) == 0 && other == "" {
		return "", false
	}
	return Joined(labels, other), true
}

// FromPhone takes the phone's answers by question text; nil unless every question has one.
func FromPhone(a *Approval, given *ojson.Object) *ojson.Object {
	if a.Questions == nil || given == nil {
		return nil
	}
	m := ojson.New()
	for _, q := range a.Questions {
		v := Clean(ojson.Str(given, q.Question))
		if v == "" {
			return nil
		}
		m.Set(q.Question, v)
	}
	return m
}

func capRunes(s string, max int) string { return textfmt.Cut(s, max) }

// Clean: one line, no hidden characters, capped.
func Clean(s string) string {
	var b strings.Builder
	for _, c := range textfmt.StripHidden(s) {
		if unicode.IsControl(c) {
			b.WriteRune(' ')
		} else {
			b.WriteRune(c)
		}
	}
	return capRunes(strings.TrimSpace(b.String()), AnswerMax)
}

// CleanFeedback keeps line breaks.
func CleanFeedback(s string) string {
	var b strings.Builder
	for _, c := range textfmt.StripHidden(s) {
		switch {
		case c == '\n':
			b.WriteRune('\n')
		case unicode.IsControl(c):
			b.WriteRune(' ')
		default:
			b.WriteRune(c)
		}
	}
	return capRunes(strings.TrimSpace(b.String()), AnswerMax)
}

func sha(s string) string {
	h := sha256.Sum256([]byte(s))
	return hex.EncodeToString(h[:])
}

// AskKey: the same request across PreToolUse and PermissionRequest.
func AskKey(session, tool string, input *ojson.Object) string {
	c := input.Copy()
	c.Delete("answers")
	return sha(session + "\n" + tool + "\n" + ojson.Canonical(c))
}

// Messages sent back to the agent
const (
	MsgDenied       = "Ditolak dari HP."
	MsgPlanNo       = "Rencana belum disetujui. Lanjutkan merencanakan."
	MsgPlanFeedback = "Rencana belum disetujui. Masukan: "
)

// AskOutput is the hook stdout; "" = no decision, the terminal asks.
func AskOutput(ev, kind, decision string, input, answers *ojson.Object, feedback string) string {
	if decision == "" {
		return ""
	}
	pre := ev == "PreToolUse"
	var updated *ojson.Object
	message := ""
	switch decision {
	case "allow":
		if kind == "question" {
			// Never an empty submit
			if answers.Len() == 0 {
				return ""
			}
			updated = input.Copy()
			updated.Set("answers", answers.Copy())
		} else if kind == "plan" {
			updated = input.Copy()
		} else if pre {
			return ""
		}
	case "deny":
		if kind == "plan" {
			if feedback == "" {
				message = MsgPlanNo
			} else {
				message = MsgPlanFeedback + feedback
			}
		} else {
			message = MsgDenied
		}
	default:
		return ""
	}
	specific := ojson.New()
	if pre {
		specific.Set("hookEventName", "PreToolUse")
		specific.Set("permissionDecision", decision)
		if updated != nil {
			specific.Set("updatedInput", updated)
		}
		if message != "" {
			specific.Set("permissionDecisionReason", message)
		}
	} else {
		d := ojson.New("behavior", decision)
		if updated != nil {
			d.Set("updatedInput", updated)
		}
		if message != "" {
			d.Set("message", message)
		}
		specific.Set("hookEventName", "PermissionRequest")
		specific.Set("decision", d)
	}
	return ojson.String(ojson.New("hookSpecificOutput", specific))
}

// PermissionOutput is the plain PermissionRequest answer.
func PermissionOutput(decision string) string {
	switch decision {
	case "allow":
		return `{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":"allow"}}}`
	case "deny":
		return ojson.String(ojson.New("hookSpecificOutput", ojson.New("hookEventName", "PermissionRequest",
			"decision", ojson.New("behavior", "deny", "message", MsgDenied))))
	}
	return ""
}

// Summary is readable text for old phones and screen readers.
func Summary(a *Approval) string {
	if a.Kind == "plan" {
		return a.Plan
	}
	var b strings.Builder
	for _, q := range a.Questions {
		if b.Len() > 0 {
			b.WriteString("\n\n")
		}
		if q.Header != "" {
			b.WriteString("[" + q.Header + "] ")
		}
		b.WriteString(q.Question)
		if q.Multi {
			b.WriteString(" (pilih beberapa)")
		}
		for i, op := range q.Options {
			b.WriteString("\n")
			b.WriteString(itoa(i + 1))
			b.WriteString(". ")
			b.WriteString(op.Label)
			if op.Description != "" {
				b.WriteString(" — " + op.Description)
			}
		}
	}
	return b.String()
}

// PhoneFields adds kind, questions or plan to a phone approval item.
func PhoneFields(a *Approval, o *ojson.Object) {
	o.Set("kind", a.Kind)
	if a.Kind == "question" && a.Questions != nil {
		qs := []any{}
		for _, q := range a.Questions {
			opts := []any{}
			for _, op := range q.Options {
				opts = append(opts, ojson.New("label", op.Label, "description", op.Description))
			}
			qs = append(qs, ojson.New("question", q.Question, "header", q.Header, "multiSelect", q.Multi, "options", opts))
		}
		o.Set("questions", qs)
	} else if a.Kind == "plan" {
		cut := len(a.Plan) > PlanPhoneMax
		p := a.Plan
		if cut {
			p = truncBytes(a.Plan, PlanPhoneMax) + "…"
		}
		o.Set("plan", p)
		o.Set("planCut", cut)
	}
}

// truncBytes cuts at max bytes on a rune boundary.
func truncBytes(s string, max int) string {
	if len(s) <= max {
		return s
	}
	for max > 0 && !utf8Start(s[max]) {
		max--
	}
	return s[:max]
}

func utf8Start(b byte) bool { return b&0xC0 != 0x80 }
