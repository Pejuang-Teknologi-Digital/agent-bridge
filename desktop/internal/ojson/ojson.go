// Package ojson is a small JSON model that keeps object key order.
// Agent config files are rewritten by hand-edited users; keeping order keeps diffs small.
// Values: nil, bool, string, json.Number, []any, *Object (plus int/int64/float64 when built in code).
package ojson

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"sort"
	"strconv"
	"strings"
)

// Object is an insertion-ordered JSON object.
type Object struct {
	keys []string
	vals map[string]any
}

// New builds an object from key, value pairs.
func New(kv ...any) *Object {
	o := &Object{vals: map[string]any{}}
	for i := 0; i+1 < len(kv); i += 2 {
		o.Set(kv[i].(string), kv[i+1])
	}
	return o
}

func (o *Object) Get(k string) (any, bool) {
	if o == nil {
		return nil, false
	}
	v, ok := o.vals[k]
	return v, ok
}

func (o *Object) Has(k string) bool { _, ok := o.Get(k); return ok }

// Set keeps the key's place when it already exists.
func (o *Object) Set(k string, v any) {
	if o.vals == nil {
		o.vals = map[string]any{}
	}
	if _, ok := o.vals[k]; !ok {
		o.keys = append(o.keys, k)
	}
	o.vals[k] = v
}

func (o *Object) Delete(k string) {
	if o == nil {
		return
	}
	if _, ok := o.vals[k]; !ok {
		return
	}
	delete(o.vals, k)
	for i, x := range o.keys {
		if x == k {
			o.keys = append(o.keys[:i:i], o.keys[i+1:]...)
			break
		}
	}
}

func (o *Object) Keys() []string {
	if o == nil {
		return nil
	}
	return append([]string(nil), o.keys...)
}

func (o *Object) Len() int {
	if o == nil {
		return 0
	}
	return len(o.keys)
}

// Copy is shallow, like new Dictionary(d) in C#.
func (o *Object) Copy() *Object {
	c := &Object{vals: map[string]any{}}
	if o == nil {
		return c
	}
	for _, k := range o.keys {
		c.Set(k, o.vals[k])
	}
	return c
}

func (o *Object) MarshalJSON() ([]byte, error) { return Marshal(o), nil }

// Parse reads one JSON value; trailing data is an error.
func Parse(data []byte) (any, error) {
	d := json.NewDecoder(bytes.NewReader(data))
	d.UseNumber()
	v, err := parseValue(d)
	if err != nil {
		return nil, err
	}
	if _, err := d.Token(); err != io.EOF {
		return nil, errors.New("ojson: trailing data")
	}
	return v, nil
}

// ParseObject returns nil unless data is a JSON object.
func ParseObject(data []byte) *Object {
	v, err := Parse(data)
	if err != nil {
		return nil
	}
	o, _ := v.(*Object)
	return o
}

func parseValue(d *json.Decoder) (any, error) {
	t, err := d.Token()
	if err != nil {
		return nil, err
	}
	switch x := t.(type) {
	case json.Delim:
		switch x {
		case '{':
			o := New()
			for d.More() {
				kt, err := d.Token()
				if err != nil {
					return nil, err
				}
				k, ok := kt.(string)
				if !ok {
					return nil, errors.New("ojson: bad key")
				}
				v, err := parseValue(d)
				if err != nil {
					return nil, err
				}
				o.Set(k, v)
			}
			if _, err := d.Token(); err != nil {
				return nil, err
			}
			return o, nil
		case '[':
			list := []any{}
			for d.More() {
				v, err := parseValue(d)
				if err != nil {
					return nil, err
				}
				list = append(list, v)
			}
			if _, err := d.Token(); err != nil {
				return nil, err
			}
			return list, nil
		}
		return nil, errors.New("ojson: bad delimiter")
	default:
		return x, nil
	}
}

// Marshal writes compact JSON.
func Marshal(v any) []byte {
	var b bytes.Buffer
	write(&b, v, -1, 0)
	return b.Bytes()
}

// String is Marshal as a string.
func String(v any) string { return string(Marshal(v)) }

// Indent writes two-space JSON, the way Claude Code writes settings.json.
func Indent(v any) []byte {
	var b bytes.Buffer
	write(&b, v, 0, 0)
	return b.Bytes()
}

func write(b *bytes.Buffer, v any, indent, depth int) {
	pretty := indent >= 0
	pad := func(d int) {
		if pretty {
			b.WriteByte('\n')
			b.WriteString(strings.Repeat("  ", d))
		}
	}
	switch x := v.(type) {
	case nil:
		b.WriteString("null")
	case *Object:
		if x == nil {
			b.WriteString("null")
			return
		}
		if x.Len() == 0 {
			b.WriteString("{}")
			return
		}
		b.WriteByte('{')
		for i, k := range x.keys {
			if i > 0 {
				b.WriteByte(',')
			}
			pad(depth + 1)
			writeString(b, k)
			b.WriteByte(':')
			if pretty {
				b.WriteByte(' ')
			}
			write(b, x.vals[k], indent, depth+1)
		}
		pad(depth)
		b.WriteByte('}')
	case []any:
		if len(x) == 0 {
			b.WriteString("[]")
			return
		}
		b.WriteByte('[')
		for i, e := range x {
			if i > 0 {
				b.WriteByte(',')
			}
			pad(depth + 1)
			write(b, e, indent, depth+1)
		}
		pad(depth)
		b.WriteByte(']')
	case []string:
		list := make([]any, len(x))
		for i, s := range x {
			list[i] = s
		}
		write(b, list, indent, depth)
	case string:
		writeString(b, x)
	case bool:
		if x {
			b.WriteString("true")
		} else {
			b.WriteString("false")
		}
	case json.Number:
		b.WriteString(string(x))
	case int:
		b.WriteString(strconv.Itoa(x))
	case int64:
		b.WriteString(strconv.FormatInt(x, 10))
	case float64:
		b.WriteString(strconv.FormatFloat(x, 'f', -1, 64))
	default:
		// Fallback for plain Go values
		raw, err := json.Marshal(x)
		if err != nil {
			b.WriteString("null")
			return
		}
		b.Write(raw)
	}
}

func writeString(b *bytes.Buffer, s string) {
	b.WriteByte('"')
	for _, r := range s {
		switch r {
		case '"':
			b.WriteString(`\"`)
		case '\\':
			b.WriteString(`\\`)
		case '\n':
			b.WriteString(`\n`)
		case '\r':
			b.WriteString(`\r`)
		case '\t':
			b.WriteString(`\t`)
		case 0x2028, 0x2029:
			fmt.Fprintf(b, `\u%04x`, r)
		default:
			if r < 0x20 {
				fmt.Fprintf(b, `\u%04x`, r)
			} else {
				b.WriteRune(r)
			}
		}
	}
	b.WriteByte('"')
}

// Canonical is compact JSON with sorted keys: same request, same text.
func Canonical(v any) string {
	var b bytes.Buffer
	canon(&b, v)
	return b.String()
}

func canon(b *bytes.Buffer, v any) {
	switch x := v.(type) {
	case *Object:
		keys := x.Keys()
		sort.Strings(keys)
		b.WriteByte('{')
		for i, k := range keys {
			if i > 0 {
				b.WriteByte(',')
			}
			writeString(b, k)
			b.WriteByte(':')
			canon(b, x.vals[k])
		}
		b.WriteByte('}')
	case []any:
		b.WriteByte('[')
		for i, e := range x {
			if i > 0 {
				b.WriteByte(',')
			}
			canon(b, e)
		}
		b.WriteByte(']')
	default:
		write(b, v, -1, 0)
	}
}

// Obj is o[key] as an object, or nil.
func Obj(o any, key string) *Object {
	d, _ := o.(*Object)
	v, _ := d.Get(key)
	r, _ := v.(*Object)
	return r
}

// Arr is o[key] as a list, never nil.
func Arr(o any, key string) []any {
	d, _ := o.(*Object)
	v, _ := d.Get(key)
	r, _ := v.([]any)
	if r == nil {
		return []any{}
	}
	return r
}

// Str mirrors Tepi's Json.Str: strings as is, numbers as text, booleans as "True"/"False",
// objects and arrays as "".
func Str(o any, key string) string {
	d, _ := o.(*Object)
	v, ok := d.Get(key)
	if !ok || v == nil {
		return ""
	}
	return Text(v)
}

// Text is one value as Str would show it.
func Text(v any) string {
	switch x := v.(type) {
	case string:
		return x
	case bool:
		if x {
			return "True"
		}
		return "False"
	case json.Number:
		return string(x)
	case int:
		return strconv.Itoa(x)
	case int64:
		return strconv.FormatInt(x, 10)
	case float64:
		return strconv.FormatFloat(x, 'f', -1, 64)
	}
	return ""
}

// True accepts JSON true (and "True"/"true" strings, as Tepi's Str comparison did).
func True(o any, key string) bool {
	s := Str(o, key)
	return s == "True" || s == "true"
}

// Num is o[key] as a number, or fallback.
func Num(o any, key string, fallback float64) float64 {
	d, _ := o.(*Object)
	v, ok := d.Get(key)
	if !ok || v == nil {
		return fallback
	}
	switch x := v.(type) {
	case json.Number:
		f, err := x.Float64()
		if err != nil {
			return fallback
		}
		return f
	case string:
		f, err := strconv.ParseFloat(strings.TrimSpace(x), 64)
		if err != nil {
			return fallback
		}
		return f
	case int:
		return float64(x)
	case int64:
		return float64(x)
	case float64:
		return x
	case bool:
		if x {
			return 1
		}
		return 0
	}
	return fallback
}

// Get is a nil-safe field read on any value.
func Get(o any, key string) any {
	d, _ := o.(*Object)
	v, _ := d.Get(key)
	return v
}
