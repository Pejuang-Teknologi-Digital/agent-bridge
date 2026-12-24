package app

import (
	"strings"
	"testing"
)

func TestPageHeadReplaced(t *testing.T) {
	if !strings.Contains(pageHTML, pageHead) {
		t.Fatal("page.html lost its root tag; theme and language would not be applied")
	}
	got := pageFor(uiPrefs{Theme: "light", Lang: "en"})
	if !strings.Contains(got, `<html lang="en" data-theme="light">`) || strings.Contains(got, pageHead) {
		t.Fatal("prefs not put into the page")
	}
	// Anything unknown falls back, never reaches the HTML
	got = pageFor(uiPrefs{Theme: `"><script>`, Lang: "xx"})
	if !strings.Contains(got, `<html lang="id" data-theme="system">`) {
		t.Fatal("bad prefs not cleaned")
	}
}

func TestPrefsSaveLoad(t *testing.T) {
	t.Setenv("AGENT_BRIDGE_HOME", t.TempDir())
	if p := loadPrefs(); p.Theme != "system" || p.Lang != "id" {
		t.Fatalf("defaults: %+v", p)
	}
	if err := savePrefs(uiPrefs{Theme: "dark", Lang: "en"}); err != nil {
		t.Fatal(err)
	}
	if p := loadPrefs(); p.Theme != "dark" || p.Lang != "en" {
		t.Fatalf("loaded: %+v", p)
	}
}
