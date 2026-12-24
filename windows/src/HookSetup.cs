using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AgentBridge
{
    // Claude Code http hooks in every profile (~/.claude and ~/.claude-*).
    // Ours are found by the X-Bridge-Token header (any port), exactly like the Go build's
    // internal/setup, so both builds treat each other's entries as their own. Tepi's entries carry
    // X-Tepi-Token and its own URL; they are never matched, moved or removed here.
    static class HookSetup
    {
        public const string TokenHeader = "X-Bridge-Token";
        public const string BackupSuffix = ".bak-agent-bridge";

        public static readonly string[] Events = { "UserPromptSubmit", "PreToolUse", "PostToolUse", "PostToolUseFailure", "PermissionRequest", "Notification", "Stop", "StopFailure", "SessionEnd" };

        static string Url(int port) { return "http://127.0.0.1:" + port + "/hook"; }

        public static List<string> Profiles()
        {
            var home = Config.Home;
            var list = new List<string>();
            if (!Directory.Exists(home)) return list;
            foreach (var dir in Directory.GetDirectories(home, ".claude*"))
            {
                string name = Path.GetFileName(dir);
                if (name != ".claude" && !name.StartsWith(".claude-")) continue;
                if (File.Exists(Path.Combine(dir, "settings.json")) || Directory.Exists(Path.Combine(dir, "projects"))) list.Add(dir);
            }
            return list;
        }

        // Stop/StopFailure/SessionEnd use curl (silent when the app is down); Stop may wait for the phone.
        // Key order and values match the Go build's ClaudeHandler on Windows.
        public static Dictionary<string, object> Handler(string ev, int port, string token)
        {
            if (ev == "Stop" || ev == "StopFailure" || ev == "SessionEnd")
            {
                bool stop = ev == "Stop";
                return new Dictionary<string, object>
                {
                    { "type", "command" },
                    { "shell", "bash" },
                    { "command", "curl -s -m " + (stop ? AgentReply.CurlMax : 3) + " -H 'Expect:' -H '" + TokenHeader + ": " + token + "' -H 'Content-Type: application/json' --data-binary @- " + Url(port) + "; exit 0" },
                    { "timeout", stop ? AgentReply.HookTimeout : 5 },
                };
            }
            return new Dictionary<string, object>
            {
                { "type", "http" },
                { "url", Url(port) },
                { "headers", new Dictionary<string, object> { { TokenHeader, token } } },
                // PreToolUse: only AskUserQuestion/ExitPlanMode are held, the rest answer at once
                { "timeout", ev == "PermissionRequest" || ev == "PreToolUse" ? 130 : 5 },
            };
        }

        // Any agent-bridge handler (Go or Windows build, any port)
        public static bool IsOurs(object handler)
        {
            var hs = Json.Obj(handler, "headers");
            if (hs != null && hs.ContainsKey(TokenHeader)) return true;
            return Json.Str(handler, "command").Contains(TokenHeader + ":");
        }

        public static bool Installed(int port, string token)
        {
            var profiles = Profiles();
            if (profiles.Count == 0) return false;
            foreach (var dir in profiles)
            {
                var root = Load(Path.Combine(dir, "settings.json"));
                // Protocol 6: the statusLine (model, context, plan usage) belongs to the link
                if (root == null || !HasCurrent(root, port, token) || !StatusSetup.Installed(root)) return false;
            }
            return true;
        }

        // Tepi's hooks or status line in some profile: both apps would answer the same prompts
        public static bool TepiPresent()
        {
            if (StatusSetup.StoredTepi()) return true;
            foreach (var dir in Profiles())
            {
                var root = Load(Path.Combine(dir, "settings.json"));
                if (root == null) continue;
                if (StatusSetup.IsTepi(Get(root, "statusLine"))) return true;
                foreach (var kv in Hooks(root, false))
                    foreach (var gr in AsList(kv.Value))
                        foreach (var h in AsList(Get(gr, "hooks")))
                        {
                            var hs = Json.Obj(h, "headers");
                            if ((hs != null && hs.ContainsKey("X-Tepi-Token")) || Json.Str(h, "command").Contains("X-Tepi-Token")) return true;
                        }
            }
            return false;
        }

        // Some profile has our hooks (maybe for another port)
        public static bool HasAny()
        {
            foreach (var dir in Profiles())
            {
                var hooks = Hooks(Load(Path.Combine(dir, "settings.json")), false);
                foreach (var ev in Events)
                    if (Mine(hooks, ev)) return true;
            }
            return false;
        }

        static bool HasCurrent(Dictionary<string, object> root, int port, string token)
        {
            var hooks = Hooks(root, false);
            foreach (var ev in Events)
            {
                string want = Json.Canonical(Handler(ev, port, token));
                bool found = false;
                foreach (var gr in AsList(Get(hooks, ev)))
                    foreach (var h in AsList(Get(gr, "hooks")))
                        if (IsOurs(h) && Json.Canonical(h) == want) found = true;
                if (!found) return false;
            }
            return true;
        }

        // null = done; else the reason
        public static string Install(int port, string token)
        {
            int done = 0;
            string bad = StatusSetup.Check();
            if (bad != null) return bad;
            foreach (var dir in Profiles())
            {
                string file = Path.Combine(dir, "settings.json");
                var root = File.Exists(file) ? Load(file) : new Dictionary<string, object>();
                if (root == null) return Lang.T("settings.json di ") + Path.GetFileName(dir) + Lang.T(" tidak terbaca");
                Backup(file);
                // The status line there before is kept and chained (statusline.json)
                StatusSetup.Put(dir, root);
                var hooks = Hooks(root, true);
                foreach (var ev in Events)
                {
                    var groups = Strip(hooks, ev);
                    groups.Add(new Dictionary<string, object> { { "hooks", new List<object> { Handler(ev, port, token) } } });
                    hooks[ev] = groups;
                }
                Save(file, root);
                done++;
            }
            return done == 0 ? Lang.T("Profil Claude Code tidak ditemukan") : null;
        }

        public static void Remove()
        {
            foreach (var dir in Profiles())
            {
                string file = Path.Combine(dir, "settings.json");
                var root = Load(file);
                if (root == null) continue;
                var hooks = Hooks(root, false);
                bool changed = StatusSetup.Take(dir, root);
                foreach (var ev in Events)
                {
                    if (!hooks.ContainsKey(ev)) continue;
                    var groups = Strip(hooks, ev);
                    if (!Mine(hooks, ev)) continue;
                    changed = true;
                    if (groups.Count == 0) hooks.Remove(ev);
                    else hooks[ev] = groups;
                }
                if (!changed) continue;
                Backup(file);
                if (hooks.Count == 0) root.Remove("hooks");
                Save(file, root);
            }
        }

        // Event groups minus our handlers; a group shared with someone else's handler keeps theirs
        static List<object> Strip(Dictionary<string, object> hooks, string ev)
        {
            var kept = new List<object>();
            foreach (var gr in AsList(Get(hooks, ev)))
            {
                var others = new List<object>();
                bool ours = false;
                foreach (var h in AsList(Get(gr, "hooks"))) if (IsOurs(h)) ours = true; else others.Add(h);
                if (!ours) { kept.Add(gr); continue; }
                if (others.Count == 0) continue;
                var copy = new Dictionary<string, object>();
                foreach (var kv in (Dictionary<string, object>)gr) copy[kv.Key] = kv.Value;
                copy["hooks"] = others;
                kept.Add(copy);
            }
            return kept;
        }

        static Dictionary<string, object> Hooks(Dictionary<string, object> root, bool create)
        {
            object h;
            var hooks = root != null && root.TryGetValue("hooks", out h) ? h as Dictionary<string, object> : null;
            if (hooks == null)
            {
                hooks = new Dictionary<string, object>();
                if (create && root != null) root["hooks"] = hooks;
            }
            return hooks;
        }

        internal static object Get(object o, string key)
        {
            var d = o as Dictionary<string, object>;
            object v;
            return d != null && d.TryGetValue(key, out v) ? v : null;
        }

        internal static IEnumerable<object> AsList(object o)
        {
            var e = o as IEnumerable;
            if (e == null || o is string || o is IDictionary) yield break;
            foreach (var x in e) yield return x;
        }

        // Event has one of our handlers
        static bool Mine(Dictionary<string, object> hooks, string ev)
        {
            foreach (var gr in AsList(Get(hooks, ev)))
                foreach (var h in AsList(Get(gr, "hooks"))) if (IsOurs(h)) return true;
            return false;
        }

        internal static Dictionary<string, object> Load(string file)
        {
            try
            {
                if (!File.Exists(file)) return null;
                return Json.Parse(File.ReadAllText(file, Encoding.UTF8).TrimStart('\uFEFF')) as Dictionary<string, object>;
            }
            catch (Exception ex) { Log.Write("hook setup read: " + ex.Message); return null; }
        }

        // One copy of the original, before the first change
        internal static void Backup(string file)
        {
            string bak = file + BackupSuffix;
            if (File.Exists(file) && !File.Exists(bak)) File.Copy(file, bak);
        }

        internal static void Save(string file, Dictionary<string, object> root)
        {
            string tmp = file + ".tmp";
            File.WriteAllText(tmp, JsonPretty.Write(root) + "\n", new UTF8Encoding(false));
            if (!File.Exists(file)) { File.Move(tmp, file); return; }
            try { File.Replace(tmp, file, null); }
            catch (IOException)
            {
                // WSL shares may refuse ReplaceFile
                if (!file.StartsWith(@"\\")) throw;
                File.Copy(tmp, file, true);
                File.Delete(tmp);
            }
        }
    }
}
