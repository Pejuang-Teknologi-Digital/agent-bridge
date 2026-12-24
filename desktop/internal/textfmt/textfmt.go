// Package textfmt has the text helpers ported from Tepi's Fmt class.
package textfmt

import (
	"fmt"
	"strings"
)

// Hidden: controls (except tab/newline/CR), bidi and zero-width marks.
func Hidden(c rune) bool {
	return (c < 0x20 && c != '\n' && c != '\t' && c != '\r') || (c >= 0x7F && c <= 0x9F) || c == 0x00AD || c == 0x061C || c == 0x180E ||
		(c >= 0x200B && c <= 0x200F) || (c >= 0x202A && c <= 0x202E) || (c >= 0x2060 && c <= 0x2069) || c == 0xFEFF
}

// Visible shows hidden characters as <U+XXXX> and drops CR: shown, never obeyed.
func Visible(s string) string {
	var b strings.Builder
	for _, c := range s {
		if Hidden(c) {
			fmt.Fprintf(&b, "<U+%04X>", c)
			continue
		}
		if c == '\r' {
			continue
		}
		b.WriteRune(c)
	}
	return b.String()
}

// StripHidden drops the same set silently.
func StripHidden(s string) string {
	var b strings.Builder
	for _, c := range s {
		if !Hidden(c) {
			b.WriteRune(c)
		}
	}
	return b.String()
}

// OneLine folds whitespace runs to single spaces and caps at max runes.
func OneLine(s string, max int) string {
	if s == "" {
		return ""
	}
	var b strings.Builder
	last := ' '
	started := false
	for _, c := range s {
		gap := c == ' ' || c == '\r' || c == '\n' || c == '\t'
		if !gap {
			b.WriteRune(c)
			last = c
			started = true
		} else if started && last != ' ' {
			b.WriteByte(' ')
			last = ' '
		}
	}
	return Cut(strings.TrimSpace(b.String()), max)
}

// Cut keeps the first max runes.
func Cut(s string, max int) string {
	if max < 0 {
		return s
	}
	n := 0
	for i := range s {
		if n == max {
			return s[:i]
		}
		n++
	}
	return s
}

// Len counts runes.
func Len(s string) int { return len([]rune(s)) }
