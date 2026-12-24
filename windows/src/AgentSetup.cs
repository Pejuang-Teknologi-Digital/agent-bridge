using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AgentBridge
{
    // Command hooks from the AgentKinds table: "<exe> --ab-relay <agent>".
    // The marker is the same as the Go build's (RelayFlag), so either build's entries count as ours;
    // Tepi's "--relay <agent>" entries never match.
    static class AgentSetup
    {
        public const string RelayFlag = "--ab-relay";

        public static string[] Ids
        {
            get
            {
                var ids = new List<string>();
                foreach (var k in AgentKinds.All) if (k.Offered) ids.Add(k.Id);
                return ids.ToArray();
            }
        }

        public static string Label(string id) { var k = AgentKinds.Find(id); return k != null ? k.Label : id; }

        public static string ConfigFile(string id)
        {
            var k = AgentKinds.Find(id);
            if (k.HomeEnv != null)
            {
                string ch = Environment.GetEnvironmentVariable(k.HomeEnv);
                if (!string.IsNullOrEmpty(ch) && !Config.FakeHome) return Path.Combine(ch, k.File);
            }
            return Path.Combine(Path.Combine(Config.Home, k.Dir), k.File);
        }

        public static bool Present(string id)
        {
            var k = AgentKinds.Find(id);
            foreach (var p in k.Present)
            {
                if (p == "cfgdir" && Directory.Exists(Path.GetDirectoryName(ConfigFile(id)))) return true;
                if (p == "cfgfile" && File.Exists(ConfigFile(id))) return true;
                if (p.StartsWith("path:") && !Config.FakeHome && OnPath(p.Substring(5))) return true;
            }
            return false;
        }

        static bool OnPath(string name)
        {
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                if (dir.Trim().Length == 0) continue;
                foreach (var ext in new[] { ".cmd", ".exe", ".ps1" })
                {
                    try { if (File.Exists(Path.Combine(dir.Trim(), name + ext))) return true; }
                    catch (ArgumentException) { }
                }
            }
            return false;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern int GetShortPathName(string longPath, StringBuilder shortPath, int size);

        // Tests replace the path written into hooks
        public static string ExeOverride { get; set; }

        public static string ExePath { get { return ExeOverride ?? System.Reflection.Assembly.GetEntryAssembly().Location; } }

        // 8.3 path: no quotes for Codex
        internal static string Exe()
        {
            string path = ExePath;
            if (path.IndexOf(' ') < 0) return path;
            var sb = new StringBuilder(520);
            if (GetShortPathName(path, sb, sb.Capacity) > 0 && sb.ToString().IndexOf(' ') < 0) return sb.ToString();
            return "\"" + path + "\"";
        }

        // linux: relay prefix on Linux; null: Windows
        internal static string Command(AgentKind k, AgentHook h, string linux)
        {
            string exe = linux ?? Exe();
            var vars = new Dictionary<string, string>
            {
                { "exe", exe }, { "id", k.Id }, { "ev", h.Event },
                { "relay", exe + " " + RelayFlag + " " + k.Id }, { "reply", h.Reply ? " --reply" : "" },
            };
            return AgentKinds.Expand(linux != null ? k.LinuxCmd : k.Cmd, vars);
        }

        static Dictionary<string, object> Handler(AgentKind k, AgentHook h, string linux)
        {
            var d = new Dictionary<string, object>();
            for (int i = 0; i + 1 < k.Handler.Length; i += 2)
            {
                object v = k.Handler[i + 1];
                if ("$cmd".Equals(v)) v = Command(k, h, linux);
                else if ("$timeout".Equals(v)) v = h.Reply ? k.ReplyTimeout : k.Timeout;
                d[(string)k.Handler[i]] = v;
            }
            return d;
        }

        // Our relay command for this agent, from any install location
        public static bool IsOurs(object handler, string id) { return Json.Str(handler, "command").Contains(" " + RelayFlag + " " + id); }

        static Dictionary<string, object> Events(AgentKind k, Dictionary<string, object> root) { return k.Group.Length == 0 ? root : Json.Obj(root, k.Group); }

        public static bool Installed(string id) { return Installed(AgentKinds.Find(id), ConfigFile(id), null); }

        internal static bool Installed(AgentKind k, string file, string linux)
        {
            var root = HookSetup.Load(file);
            if (root == null) return false;
            var events = Events(k, root);
            if (events == null) return false;
            foreach (var h in k.Hooks)
            {
                bool found = false;
                foreach (var item in HookSetup.AsList(HookSetup.Get(events, h.Event)))
                    foreach (var x in HookSetup.AsList(HookSetup.Get(item, "hooks")))
                        if (Json.Str(x, "command") == Command(k, h, linux)) found = true;
                if (!found) return false;
            }
            return true;
        }

        // Hooks of this agent from any agent-bridge build (maybe stale)
        public static bool HasAny(string id)
        {
            var k = AgentKinds.Find(id);
            var events = Events(k, HookSetup.Load(ConfigFile(id)));
            if (events == null) return false;
            foreach (var h in k.Hooks)
                foreach (var gr in HookSetup.AsList(HookSetup.Get(events, h.Event)))
                    foreach (var x in HookSetup.AsList(HookSetup.Get(gr, "hooks")))
                        if (IsOurs(x, k.Id)) return true;
            return false;
        }

        public static string Install(string id)
        {
            var k = AgentKinds.Find(id);
            string file = ConfigFile(id);
            if (k.NeedDir != null && !Directory.Exists(Path.GetDirectoryName(file))) return Lang.T(k.NeedDir);
            // cmd would read these as operators
            if (Exe().IndexOfAny("&|<>^%".ToCharArray()) >= 0) return Lang.T("Pindahkan AgentBridge.exe ke folder tanpa & | < > ^ %");
            return Write(k, file, null);
        }

        internal static string Write(AgentKind k, string file, string linux)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            var root = File.Exists(file) ? HookSetup.Load(file) : new Dictionary<string, object>();
            if (root == null) return Path.GetFileName(file) + Lang.T(" tidak terbaca");
            HookSetup.Backup(file);
            var hooks = Events(k, root);
            if (hooks == null) root[k.Group] = hooks = new Dictionary<string, object>();
            foreach (var h in k.Hooks)
            {
                var groups = Strip(k, hooks, h.Event);
                var entry = new Dictionary<string, object>();
                if (h.Tool && k.Matcher != null) entry["matcher"] = k.Matcher;
                entry["hooks"] = new List<object> { Handler(k, h, linux) };
                groups.Add(entry);
                hooks[h.Event] = groups;
            }
            HookSetup.Save(file, root);
            return null;
        }

        public static void Remove(string id) { Erase(AgentKinds.Find(id), ConfigFile(id)); }

        internal static void Erase(AgentKind k, string file)
        {
            var root = HookSetup.Load(file);
            if (root == null) return;
            var hooks = Events(k, root);
            if (hooks == null) return;
            HookSetup.Backup(file);
            foreach (var h in k.Hooks)
            {
                if (!hooks.ContainsKey(h.Event)) continue;
                var groups = Strip(k, hooks, h.Event);
                if (groups.Count == 0) hooks.Remove(h.Event);
                else hooks[h.Event] = groups;
            }
            if (hooks.Count == 0 && k.Group.Length > 0) root.Remove(k.Group);
            // Leave shared settings files in place
            if (root.Count == 0 && !k.KeepFile) File.Delete(file);
            else HookSetup.Save(file, root);
        }

        static List<object> Strip(AgentKind k, Dictionary<string, object> hooks, string ev)
        {
            var kept = new List<object>();
            foreach (var gr in HookSetup.AsList(HookSetup.Get(hooks, ev)))
            {
                var others = new List<object>();
                bool ours = false;
                foreach (var x in HookSetup.AsList(HookSetup.Get(gr, "hooks"))) if (IsOurs(x, k.Id)) ours = true; else others.Add(x);
                if (!ours) { kept.Add(gr); continue; }
                // A group shared with another tool's handler keeps that handler
                if (others.Count == 0) continue;
                var copy = new Dictionary<string, object>();
                foreach (var kv in (Dictionary<string, object>)gr) copy[kv.Key] = kv.Value;
                copy["hooks"] = others;
                kept.Add(copy);
            }
            return kept;
        }
    }

    // Agents inside WSL call AgentBridge.exe through interop
    static class AgentWsl
    {
        static string Root(string distro)
        {
            string fake = Environment.GetEnvironmentVariable("AGENT_BRIDGE_WSL_ROOT");
            if (Config.FakeHome && !string.IsNullOrEmpty(fake)) return Path.Combine(fake, distro);
            return @"\\wsl$\" + distro;
        }

        public static bool ValidName(string d)
        {
            if (string.IsNullOrEmpty(d) || d.Length > 64 || d[0] == '.') return false;
            foreach (char c in d) if (!char.IsLetterOrDigit(c) && c != '.' && c != '-' && c != '_') return false;
            return true;
        }

        // Installed distros; runs wsl.exe, call off the UI thread
        public static List<string> Distros()
        {
            var list = new List<string>();
            if (Config.FakeHome) return list;
            string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wsl.exe");
            if (!File.Exists(exe)) return list;
            string text;
            var psi = new ProcessStartInfo(exe, "-l -q") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.Unicode };
            try
            {
                using (var p = Process.Start(psi))
                {
                    var read = p.StandardOutput.ReadToEndAsync();
                    if (!p.WaitForExit(5000)) { try { p.Kill(); } catch (Exception) { } return list; }
                    if (p.ExitCode != 0) return list;
                    text = read.Result;
                }
            }
            catch (Exception ex) { Log.Write("wsl list: " + ex.Message); return list; }
            foreach (var raw in text.Split('\n'))
            {
                string d = raw.Trim().Trim('\0');
                if (ValidName(d) && !d.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase) && !list.Contains(d)) list.Add(d);
            }
            return list;
        }

        static string Conf(string root, string section, string key)
        {
            string file = Path.Combine(root, @"etc\wsl.conf"), at = "";
            try
            {
                if (!File.Exists(file)) return null;
                foreach (var raw in File.ReadAllLines(file))
                {
                    string line = raw.Trim();
                    if (line.StartsWith("[") && line.EndsWith("]")) { at = line.Substring(1, line.Length - 2).Trim().ToLowerInvariant(); continue; }
                    int eq = line.IndexOf('=');
                    if (at == section && eq > 0 && line.Substring(0, eq).Trim().ToLowerInvariant() == key)
                        return line.Substring(eq + 1).Split('#')[0].Trim().Trim('"');
                }
            }
            catch (Exception) { }
            return null;
        }

        static string Home(string root)
        {
            string user = Conf(root, "user", "default");
            if (user != null && ValidName(user) && Directory.Exists(Path.Combine(root, @"home\" + user))) return Path.Combine(root, @"home\" + user);
            string homes = Path.Combine(root, "home");
            var dirs = Directory.Exists(homes) ? Directory.GetDirectories(homes) : new string[0];
            if (dirs.Length == 1) return dirs[0];
            foreach (var d in dirs)
                foreach (var k in AgentKinds.All)
                    if (k.Linux && Directory.Exists(Path.Combine(d, k.Dir))) return d;
            return dirs.Length > 0 ? dirs[0] : null;
        }

        // C:\x\AgentBridge.exe -> '/mnt/c/x/AgentBridge.exe' --ab-relay
        internal static string Prefix(string root, string exe)
        {
            if (exe.Length < 3 || exe[1] != ':' || exe[2] != '\\' || !char.IsLetter(exe[0]) || exe.IndexOf('\'') >= 0) return null;
            string mount = Conf(root, "automount", "root") ?? "/mnt/";
            if (!mount.EndsWith("/")) mount += "/";
            if (mount.IndexOf('\'') >= 0) return null;
            return "'" + mount + char.ToLowerInvariant(exe[0]) + exe.Substring(2).Replace('\\', '/') + "' " + AgentSetup.RelayFlag;
        }

        public static string Install(string distro, out string done)
        {
            done = "";
            if (!ValidName(distro)) return Lang.T("Nama distro tidak valid");
            string root = Root(distro);
            if (!Directory.Exists(root)) return string.Format(Lang.T("{0} tidak bisa dibuka"), distro);
            string on = Conf(root, "interop", "enabled");
            if (on != null && on.ToLowerInvariant() == "false") return string.Format(Lang.T("Interop WSL mati di {0}"), distro);
            string prefix = Prefix(root, AgentSetup.ExePath);
            if (prefix == null) return Lang.T("Pindahkan AgentBridge.exe ke drive lokal tanpa tanda kutip");
            string home = Home(root);
            if (home == null) return string.Format(Lang.T("Folder home di {0} tidak ditemukan"), distro);
            var names = new List<string>();
            foreach (var k in AgentKinds.All)
            {
                if (!k.Linux || !Directory.Exists(Path.Combine(home, k.Dir))) continue;
                string err = AgentSetup.Write(k, Path.Combine(Path.Combine(home, k.Dir), k.File), prefix);
                if (err != null) return err;
                names.Add(k.Label);
            }
            if (names.Count == 0) return string.Format(Lang.T("Tidak ada agen di {0}"), distro);
            done = string.Join(", ", names.ToArray());
            return null;
        }

        public static void Remove(string distro)
        {
            if (!ValidName(distro)) return;
            string home = Home(Root(distro));
            if (home == null) return;
            foreach (var k in AgentKinds.All)
                if (k.Linux) AgentSetup.Erase(k, Path.Combine(Path.Combine(home, k.Dir), k.File));
        }

        public static string Status(string distro)
        {
            string root = Root(distro), home = Directory.Exists(root) ? Home(root) : null, prefix = Prefix(root, AgentSetup.ExePath);
            if (home == null || prefix == null) return "";
            var names = new List<string>();
            foreach (var k in AgentKinds.All)
                if (k.Linux && AgentSetup.Installed(k, Path.Combine(Path.Combine(home, k.Dir), k.File), prefix)) names.Add(k.Label);
            return string.Join(", ", names.ToArray());
        }
    }

    // Agents on another machine: sh relay over ssh -R (same files as the Go build)
    static class AgentSsh
    {
        public static string Folder { get { return Path.Combine(Config.Dir, "ssh"); } }

        const string Script =
            "#!/bin/sh\n" +
            "# agent-bridge relay: sh ab-relay.sh [--ab-relay] <agent> [--reply] [--json] [--event NAME] < event.json\n" +
            "[ \"$1\" = \"--ab-relay\" ] && shift\n" +
            "agent=$1\n" +
            "[ $# -gt 0 ] && shift\n" +
            "reply=\n" +
            "json=\n" +
            "event=\n" +
            "while [ $# -gt 0 ]; do\n" +
            "  case $1 in\n" +
            "    --reply) reply=1 ;;\n" +
            "    --json) json=1 ;;\n" +
            "    --event) shift; event=$1 ;;\n" +
            "  esac\n" +
            "  [ $# -gt 0 ] && shift\n" +
            "done\n" +
            "case $agent in ''|*[!a-z]*) exit 0 ;; esac\n" +
            "case $event in *[!A-Za-z]*) exit 0 ;; esac\n" +
            "dir=$(dirname \"$0\")\n" +
            "[ -r \"$dir/ab-header\" ] || exit 0\n" +
            "command -v curl >/dev/null 2>&1 || exit 0\n" +
            "body=$(cat)\n" +
            "[ -n \"$body\" ] || exit 0\n" +
            "if [ -n \"$event\" ]; then\n" +
            "  rest=${body#*\\{}\n" +
            "  case $(printf '%s' \"$rest\" | tr -d ' \\t\\r\\n' | cut -c1) in\n" +
            "    '}') body=\"{\\\"hook_event_name\\\":\\\"$event\\\"$rest\" ;;\n" +
            "    *) body=\"{\\\"hook_event_name\\\":\\\"$event\\\",$rest\" ;;\n" +
            "  esac\n" +
            "fi\n" +
            "max=3\n" +
            "[ -n \"$reply\" ] && max=125\n" +
            "# Token stays in a file, off the process list\n" +
            "out=$(printf '%s' \"$body\" | curl -s -m \"$max\" --connect-timeout 1 -H 'Expect:' -H @\"$dir/ab-header\" -H 'Content-Type: application/json' --data-binary @- \"http://127.0.0.1:${AGENT_BRIDGE_PORT:-@PORT@}/hook/$agent\" 2>/dev/null)\n" +
            "[ -n \"$reply\" ] || out=\n" +
            "[ -n \"$json\" ] && [ -z \"$out\" ] && out='{}'\n" +
            "printf '%s' \"$out\"\n" +
            "exit 0\n";

        public static string Make(int port, string token)
        {
            string dir = Folder, ab = Path.Combine(dir, ".agent-bridge");
            Directory.CreateDirectory(ab);
            var utf8 = new UTF8Encoding(false);
            File.WriteAllText(Path.Combine(ab, "ab-relay.sh"), Script.Replace("@PORT@", port.ToString()), utf8);
            File.WriteAllText(Path.Combine(ab, "ab-header"), HookSetup.TokenHeader + ": " + token + "\n", utf8);
            var made = new List<string>();
            foreach (var k in AgentKinds.All)
            {
                if (!k.Linux) continue;
                string file = Path.Combine(Path.Combine(Path.Combine(dir, "hooks"), k.Dir), k.File);
                if (File.Exists(file)) File.Delete(file);
                AgentSetup.Write(k, file, "sh ~/.agent-bridge/ab-relay.sh " + AgentSetup.RelayFlag);
                if (File.Exists(file + HookSetup.BackupSuffix)) File.Delete(file + HookSetup.BackupSuffix);
                made.Add("~/" + k.Dir + "/" + k.File);
            }
            var sb = new StringBuilder();
            sb.Append("1. Di laptop, salin folder .agent-bridge ke server:\r\n");
            sb.Append("   scp -r \"").Append(ab).Append("\" user@server:~/\r\n");
            sb.Append("   ssh user@server \"chmod 700 ~/.agent-bridge && chmod 600 ~/.agent-bridge/ab-header\"\r\n\r\n");
            sb.Append("2. Gabungkan hook dari folder hooks ke berkas yang sama di server:\r\n");
            foreach (var m in made) sb.Append("   ").Append(m).Append("\r\n");
            sb.Append("\r\n3. Sambungkan dengan port agent-bridge diteruskan balik:\r\n");
            sb.Append("   ssh -R ").Append(port).Append(":127.0.0.1:").Append(port).Append(" user@server\r\n\r\n");
            sb.Append("Tanpa ssh -R, skrip diam dan agen jalan seperti biasa. Port berganti: buat skrip lagi.\r\n");
            File.WriteAllText(Path.Combine(dir, "cara-pakai.txt"), sb.ToString(), new UTF8Encoding(false));
            return dir;
        }
    }
}
