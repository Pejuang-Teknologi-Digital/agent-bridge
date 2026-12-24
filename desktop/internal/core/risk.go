package core

import (
	"regexp"
	"strings"

	"agentbridge/internal/ojson"
)

// Ported from Tepi's AgentRisk.cs: requests that always need a fresh yes (never "always"/"similar").
// RE2 has no lookaround, so the two lookarounds of the .NET patterns are checked in code.

var (
	riskRm       = regexp.MustCompile(`(?i)\brm\s+(-\w*[rR]\w*|--recursive)\b`)
	riskGitTail  = regexp.MustCompile(`(?i)\bgit\s+$`)
	riskWipeRest = regexp.MustCompile(`(?i)\bremove-item\b[^|;&\n]*-recurse|\b(rmdir|rd)\s+/s\b|\bdel\s+(/\w\s+)*/s\b|\bgit\s+clean\s+-\w*f|\bgit\s+reset\s+--hard\b|\bformat(-volume)?\s+[a-z]:|\bdiskpart\b|\bmkfs\b|\bdd\s+if=`)
	riskFetchRun = regexp.MustCompile(`(?i)\b(curl|wget|iwr|irm|invoke-webrequest|invoke-restmethod)\b[^|;&\n]*\|\s*(sudo\s+)?((sh|bash|zsh|iex|invoke-expression|pwsh|powershell)\b|(python3?|node)(\s+-)?\s*($|[;&|]))|\biex\s*\(\s*(new-object|iwr|irm|invoke-)|\b(pwsh|powershell)(\.exe)?\b[^|;&\n]*\s-e(nc|ncodedcommand)?\s`)
	riskEnvOK    = regexp.MustCompile(`(?i)^\.(example|sample|template|dist)\b`)
	riskSecret   = regexp.MustCompile(`(?i)(^|[\\/\s"'=])(id_rsa|id_ed25519|id_ecdsa|[\w-]+\.pem|[\w-]+\.key|\.npmrc|\.pypirc|\.netrc|\.git-credentials|credentials\.json)($|[\s"';|&])|[\\/]\.ssh[\\/]|[\\/]\.aws[\\/]`)
	riskPush     = regexp.MustCompile(`(?i)\bgit\s+push\b[^|;&\n]*(--force\b|-f\b|--force-with-lease\b)`)
)

func wipe(cmd string) bool {
	for _, m := range riskRm.FindAllStringIndex(cmd, -1) {
		// (?<!\bgit\s+): "git rm -r" is not a wipe
		if !riskGitTail.MatchString(cmd[:m[0]]) {
			return true
		}
	}
	return riskWipeRest.MatchString(cmd)
}

func secretPath(s string) bool {
	if riskSecret.MatchString(s) {
		return true
	}
	// (^|[\\/\s"'=])\.env(?!\.(example|sample|template|dist)\b)(\.[\w-]+)?($|[\s"';|&]), by hand
	low := strings.ToLower(s)
	for i := 0; ; {
		j := strings.Index(low[i:], ".env")
		if j < 0 {
			return false
		}
		at := i + j
		i = at + 1
		if at > 0 && !strings.ContainsRune("\\/ \t\r\n\"'=", rune(s[at-1])) {
			continue
		}
		rest := s[at+4:]
		if riskEnvOK.MatchString(rest) {
			continue
		}
		end := 0
		if strings.HasPrefix(rest, ".") {
			k := 1
			for k < len(rest) && (isWord(rest[k]) || rest[k] == '-') {
				k++
			}
			if k > 1 {
				end = k
			}
		}
		if end == len(rest) || strings.ContainsRune(" \t\r\n\"';|&", rune(rest[end])) {
			return true
		}
	}
}

func isWord(b byte) bool {
	return b == '_' || (b >= '0' && b <= '9') || (b >= 'a' && b <= 'z') || (b >= 'A' && b <= 'Z')
}

// RiskOf is a short reason, or "" when ordinary.
func RiskOf(tool string, input *ojson.Object) string {
	if input == nil {
		return ""
	}
	if tool == "Bash" || tool == "PowerShell" {
		cmd := ojson.Str(input, "command")
		switch {
		case wipe(cmd):
			return "hapus massal"
		case riskFetchRun.MatchString(cmd):
			return "unduh lalu jalankan"
		case secretPath(cmd):
			return "menyentuh rahasia"
		case riskPush.MatchString(cmd):
			return "push paksa"
		}
		return ""
	}
	path := ojson.Str(input, "file_path")
	if path != "" && secretPath(" "+path+" ") {
		if tool == "Read" {
			return "membaca rahasia"
		}
		return "menyentuh rahasia"
	}
	return ""
}
