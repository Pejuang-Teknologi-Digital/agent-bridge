package invite

import (
	"errors"
	"testing"
)

// Same vectors as the Windows harness (windows/tests/Harness.cs InviteCodes)
const (
	plain = "ab1-eyJyIjoiaHR0cHM6Ly9yZWxheS5leGFtcGxlLmNvbSIsInQiOiJ0aW0tcGVqdWFuZy0wMSJ9"
	named = "ab1-eyJyIjoiaHR0cHM6Ly9yZWxheS5leGFtcGxlLmNvbS9hYiIsInQiOiJ0aW0tcGVqdWFuZy0wMSIsIm4iOiJUaW0gSW50aSJ9"
)

func TestEncodeVectors(t *testing.T) {
	if got := Encode("https://relay.example.com/", " tim-pejuang-01 ", ""); got != plain {
		t.Fatalf("plain: %s", got)
	}
	if got := Encode("https://relay.example.com/ab", "tim-pejuang-01", "Tim Inti"); got != named {
		t.Fatalf("named: %s", got)
	}
}

func TestRoundTrip(t *testing.T) {
	d, err := Parse(named)
	if err != nil || d.Relay != "https://relay.example.com/ab" || d.Team != "tim-pejuang-01" || d.Name != "Tim Inti" {
		t.Fatal(d, err)
	}
	odd := Encode("https://relay.example.com", `a"b\c{}:,=/+x<&>`, `Tim "A"`)
	if d, err = Parse(odd); err != nil || d.Team != `a"b\c{}:,=/+x<&>` || d.Name != `Tim "A"` {
		t.Fatal(d, err)
	}
	if d, err = Parse("ab1-eyJyIjoiaHR0cDovL2xvY2FsaG9zdDo4Nzg3IiwidCI6InRpbS1wZWp1YW5nLTAxIn0"); err != nil || d.Relay != "http://localhost:8787" {
		t.Fatal("http localhost", d, err)
	}
}

func TestEmbeddedAndTrimmed(t *testing.T) {
	for _, in := range []string{
		"Halo, ini kode tim kita:\r\n  " + plain + ".\r\nJangan disebar ya",
		"\n\t" + plain + "\r\n",
		plain + "==",
		`"` + plain + `"`,
	} {
		if d, err := Parse(in); err != nil || d.Team != "tim-pejuang-01" {
			t.Fatalf("%q: %v %v", in, d, err)
		}
	}
}

func TestBadInputs(t *testing.T) {
	cases := map[string]error{
		"":            ErrEmpty,
		"   \n":       ErrEmpty,
		"hello world": ErrPrefix,
		"ab1-!!!!":    ErrPrefix,
		"ab2-eyJyIjoiaHR0cHM6Ly9yZWxheS5leGFtcGxlLmNvbSIsInQiOiJ0aW0tcGVqdWFuZy0wMSJ9": ErrPrefix,
		"ab1-abcde": ErrBroken,
		"ab1-eyJyIjoiaHR0cHM6Ly9yZWxheS5leGFtcGxl": ErrBroken,
		"ab1-WzEsMl0": ErrBroken, // [1,2]
		"ab1-eyJyIjoiaHR0cDovL3JlbGF5LmV4YW1wbGUuY29tIiwidCI6InRpbS1wZWp1YW5nLTAxIn0": ErrRelay, // http remote
		"ab1-eyJyIjoiaHR0cHM6Ly9yZWxheS5leGFtcGxlLmNvbSIsInQiOiJzaG9ydCJ9":            ErrTeam,  // short
	}
	for in, want := range cases {
		if _, err := Parse(in); !errors.Is(err, want) {
			t.Errorf("%q: got %v, want %v", in, err, want)
		}
	}
	for _, c := range [][2]string{
		{"http://relay.example.com", "tim-pejuang-01"},
		{"https://relay.example.com", "short"},
		{"https://relay.example.com", "has space in it"},
		{"https://relay.example.com?x=1", "tim-pejuang-01"},
		{"", "tim-pejuang-01"},
	} {
		if got := Encode(c[0], c[1], ""); got != "" {
			t.Errorf("encode %v: %s", c, got)
		}
	}
}
