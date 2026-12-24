package setup

import (
	"bufio"
	"context"
	"errors"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"
	"time"
	"unicode"
	"unicode/utf16"

	"agentbridge/internal/agents"
	"agentbridge/internal/core"
)

// Agents inside WSL call agent-bridge.exe through WSL interop (Tepi's AgentWsl);
// agents on a Linux server use a small sh script over ssh -R (Tepi's AgentSsh).

// WSLRoot is \\wsl$\<distro>; tests point it at a folder.
var WSLRoot = func(distro string) string { return `\\wsl$\` + distro }

// WSLList runs "wsl -l -q"; tests replace it.
var WSLList = func() string {
	if runtime.GOOS != "windows" {
		return ""
	}
	exe := filepath.Join(os.Getenv("SystemRoot"), "System32", "wsl.exe")
	if !exists(exe) {
		return ""
	}
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	cmd := exec.CommandContext(ctx, exe, "-l", "-q")
	hideWindow(cmd)
	out, err := cmd.Output()
	if err != nil {
		return ""
	}
	// wsl.exe prints UTF-16LE
	if len(out) >= 2 && len(out)%2 == 0 {
		u := make([]uint16, len(out)/2)
		for i := range u {
			u[i] = uint16(out[2*i]) | uint16(out[2*i+1])<<8
		}
		return string(utf16.Decode(u))
	}
	return string(out)
}

func ValidName(d string) bool {
	if d == "" || len(d) > 64 || d[0] == '.' {
		return false
	}
	for _, c := range d {
		if !unicode.IsLetter(c) && !unicode.IsDigit(c) && c != '.' && c != '-' && c != '_' {
			return false
		}
	}
	return true
}

// Distros lists installed WSL distros (off the UI thread: runs wsl.exe).
func Distros() []string {
	var list []string
	for _, raw := range strings.Split(WSLList(), "\n") {
		d := strings.Trim(strings.TrimSpace(raw), "\x00")
		if ValidName(d) && !strings.HasPrefix(strings.ToLower(d), "docker-desktop") {
			dup := false
			for _, x := range list {
				dup = dup || x == d
			}
			if !dup {
				list = append(list, d)
			}
		}
	}
	return list
}

// wslConf reads one [section] key from /etc/wsl.conf.
func wslConf(root, section, key string) (string, bool) {
	f, err := os.Open(filepath.Join(root, "etc", "wsl.conf"))
	if err != nil {
		return "", false
	}
	defer f.Close()
	at := ""
	sc := bufio.NewScanner(f)
	for sc.Scan() {
		line := strings.TrimSpace(sc.Text())
		if strings.HasPrefix(line, "[") && strings.HasSuffix(line, "]") {
			at = strings.ToLower(strings.TrimSpace(line[1 : len(line)-1]))
			continue
		}
		eq := strings.Index(line, "=")
		if at == section && eq > 0 && strings.ToLower(strings.TrimSpace(line[:eq])) == key {
			v := strings.SplitN(line[eq+1:], "#", 2)[0]
			return strings.Trim(strings.TrimSpace(v), `"`), true
		}
	}
	return "", false
}

// wslHome: default user's home, else the only one, else one with an agent folder.
func wslHome(root string) string {
	if user, ok := wslConf(root, "user", "default"); ok && ValidName(user) && isDir(filepath.Join(root, "home", user)) {
		return filepath.Join(root, "home", user)
	}
	entries, _ := os.ReadDir(filepath.Join(root, "home"))
	var dirs []string
	for _, e := range entries {
		if e.IsDir() {
			dirs = append(dirs, filepath.Join(root, "home", e.Name()))
		}
	}
	if len(dirs) == 1 {
		return dirs[0]
	}
	for _, d := range dirs {
		for _, k := range agents.All {
			if k.Linux && isDir(filepath.Join(d, k.Dir)) {
				return d
			}
		}
	}
	if len(dirs) > 0 {
		return dirs[0]
	}
	return ""
}

// WSLPrefix: C:\x\agent-bridge.exe -> '/mnt/c/x/agent-bridge.exe' --ab-relay
func WSLPrefix(root, exe string) string {
	if len(exe) < 3 || exe[1] != ':' || exe[2] != '\\' || !unicode.IsLetter(rune(exe[0])) || strings.Contains(exe, "'") {
		return ""
	}
	mount, ok := wslConf(root, "automount", "root")
	if !ok {
		mount = "/mnt/"
	}
	if !strings.HasSuffix(mount, "/") {
		mount += "/"
	}
	if strings.Contains(mount, "'") {
		return ""
	}
	return "'" + mount + strings.ToLower(exe[:1]) + strings.ReplaceAll(exe[2:], `\`, "/") + "' " + RelayFlag
}

// WSLInstall writes hooks for each Linux-capable agent found in the distro; returns their names.
func WSLInstall(distro string) (string, error) {
	if !ValidName(distro) {
		return "", errors.New("nama distro tidak valid")
	}
	root := WSLRoot(distro)
	if !isDir(root) {
		return "", errors.New(distro + " tidak bisa dibuka")
	}
	if on, ok := wslConf(root, "interop", "enabled"); ok && strings.EqualFold(on, "false") {
		return "", errors.New("interop WSL mati di " + distro)
	}
	prefix := WSLPrefix(root, Exe())
	if prefix == "" {
		return "", errors.New("pindahkan agent-bridge.exe ke drive lokal tanpa tanda kutip")
	}
	home := wslHome(root)
	if home == "" {
		return "", errors.New("folder home di " + distro + " tidak ditemukan")
	}
	var names []string
	for _, k := range agents.All {
		if !k.Linux || !isDir(filepath.Join(home, k.Dir)) {
			continue
		}
		if err := Write(k, filepath.Join(home, k.Dir, k.File), prefix); err != nil {
			return "", err
		}
		names = append(names, k.Label)
	}
	if len(names) == 0 {
		return "", errors.New("tidak ada agen di " + distro)
	}
	return strings.Join(names, ", "), nil
}

func WSLRemove(distro string) error {
	if !ValidName(distro) {
		return nil
	}
	home := wslHome(WSLRoot(distro))
	if home == "" {
		return nil
	}
	for _, k := range agents.All {
		if k.Linux {
			if err := Erase(k, filepath.Join(home, k.Dir, k.File)); err != nil {
				return err
			}
		}
	}
	return nil
}

// WSLStatus: agents whose WSL hooks are in place.
func WSLStatus(distro string) string {
	root := WSLRoot(distro)
	if !isDir(root) {
		return ""
	}
	home, prefix := wslHome(root), WSLPrefix(root, Exe())
	if home == "" || prefix == "" {
		return ""
	}
	var names []string
	for _, k := range agents.All {
		if k.Linux && Installed(k, filepath.Join(home, k.Dir, k.File), prefix) {
			names = append(names, k.Label)
		}
	}
	return strings.Join(names, ", ")
}

// SSH

const sshScript = `#!/bin/sh
# agent-bridge relay: sh ab-relay.sh [--ab-relay] <agent> [--reply] [--json] [--event NAME] < event.json
[ "$1" = "--ab-relay" ] && shift
agent=$1
[ $# -gt 0 ] && shift
reply=
json=
event=
while [ $# -gt 0 ]; do
  case $1 in
    --reply) reply=1 ;;
    --json) json=1 ;;
    --event) shift; event=$1 ;;
  esac
  [ $# -gt 0 ] && shift
done
case $agent in ''|*[!a-z]*) exit 0 ;; esac
case $event in *[!A-Za-z]*) exit 0 ;; esac
dir=$(dirname "$0")
[ -r "$dir/ab-header" ] || exit 0
command -v curl >/dev/null 2>&1 || exit 0
body=$(cat)
[ -n "$body" ] || exit 0
if [ -n "$event" ]; then
  rest=${body#*\{}
  case $(printf '%s' "$rest" | tr -d ' \t\r\n' | cut -c1) in
    '}') body="{\"hook_event_name\":\"$event\"$rest" ;;
    *) body="{\"hook_event_name\":\"$event\",$rest" ;;
  esac
fi
max=3
[ -n "$reply" ] && max=125
# Token stays in a file, off the process list
out=$(printf '%s' "$body" | curl -s -m "$max" --connect-timeout 1 -H 'Expect:' -H @"$dir/ab-header" -H 'Content-Type: application/json' --data-binary @- "http://127.0.0.1:${AGENT_BRIDGE_PORT:-@PORT@}/hook/$agent" 2>/dev/null)
[ -n "$reply" ] || out=
[ -n "$json" ] && [ -z "$out" ] && out='{}'
printf '%s' "$out"
exit 0
`

// SSHScript is the relay script for a port.
func SSHScript(port int) string { return strings.ReplaceAll(sshScript, "@PORT@", strconv.Itoa(port)) }

// SSHMake writes the script, token header, hook files and a how-to into dir; returns dir.
func SSHMake(dir string, port int, token string) (string, error) {
	ab := filepath.Join(dir, ".agent-bridge")
	if err := os.MkdirAll(ab, 0o700); err != nil {
		return "", err
	}
	if err := os.WriteFile(filepath.Join(ab, "ab-relay.sh"), []byte(SSHScript(port)), 0o700); err != nil {
		return "", err
	}
	if err := os.WriteFile(filepath.Join(ab, "ab-header"), []byte(core.TokenHeader+": "+token+"\n"), 0o600); err != nil {
		return "", err
	}
	var made []string
	for _, k := range agents.All {
		if !k.Linux {
			continue
		}
		file := filepath.Join(dir, "hooks", k.Dir, k.File)
		os.Remove(file)
		if err := Write(k, file, "sh ~/.agent-bridge/ab-relay.sh "+RelayFlag); err != nil {
			return "", err
		}
		os.Remove(file + BackupSuffix)
		made = append(made, "~/"+k.Dir+"/"+k.File)
	}
	var b strings.Builder
	nl := "\n"
	if runtime.GOOS == "windows" {
		nl = "\r\n"
	}
	b.WriteString("1. Di laptop, salin folder .agent-bridge ke server:" + nl)
	b.WriteString("   scp -r \"" + ab + "\" user@server:~/" + nl)
	b.WriteString("   ssh user@server \"chmod 700 ~/.agent-bridge && chmod 600 ~/.agent-bridge/ab-header\"" + nl + nl)
	b.WriteString("2. Gabungkan hook dari folder hooks ke berkas yang sama di server:" + nl)
	for _, m := range made {
		b.WriteString("   " + m + nl)
	}
	b.WriteString(nl + "3. Sambungkan dengan port agent-bridge diteruskan balik:" + nl)
	p := strconv.Itoa(port)
	b.WriteString("   ssh -R " + p + ":127.0.0.1:" + p + " user@server" + nl + nl)
	b.WriteString("Tanpa ssh -R, skrip diam dan agen jalan seperti biasa. Port berganti: buat skrip lagi." + nl)
	if err := os.WriteFile(filepath.Join(dir, "cara-pakai.txt"), []byte(b.String()), 0o600); err != nil {
		return "", err
	}
	return dir, nil
}
