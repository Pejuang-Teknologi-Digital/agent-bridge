// Adapted from Tepi (MIT): Quota.cs (StatusLine, StatusSetup, LiteJson).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace AgentBridge
{
    // AgentBridge.exe --ab-statusline < status.json   (also --statusline)
    // Claude Code's statusLine command: sends model, context and plan usage to the running app
    // (same token as hooks), then runs the statusLine the user had before and prints its output.
    // Never blocks Claude Code: the post waits at most PostMs, the chained command ChainMs.
    static class StatusLine
    {
        public const string Flag = "--ab-statusline", AltFlag = "--statusline", ChainEnv = "AGENT_BRIDGE_STATUSLINE";
        const int InputCap = 1024 * 1024, OutputCap = 16 * 1024, PostMs = 250, ChainMs = 4000;
        public static readonly string[] Windows = { "five_hour", "seven_day" };

        public static bool IsFlag(string a) { return a == Flag || a == AltFlag; }

        public static int Run(Stream stdin, Stream stdout)
        {
            var clock = Stopwatch.StartNew();
            byte[] input = Read(stdin);
            Dictionary<string, object> data = null;
            try { data = LiteJson.Parse(Encoding.UTF8.GetString(input).TrimStart('\uFEFF')) as Dictionary<string, object>; }
            catch (Exception) { }
            string name = ConfigName(data);
            var usage = Usage(data);
            Thread post = null;
            if (usage != null && Relay.Running())
            {
                int port;
                string token;
                if (HookAddress(out port, out token))
                {
                    byte[] body = Encoding.UTF8.GetBytes(LiteJson.Encode(usage));
                    post = new Thread(delegate () { Relay.Post(port, token, "/hook", body, PostMs, PostMs); }) { IsBackground = true };
                    post.Start();
                }
            }
            string text = null;
            // A chained child never chains again
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(ChainEnv)))
            {
                string prev = StatusSetup.Previous(name);
                if (prev != null) text = Chain(prev, input);
            }
            if (string.IsNullOrEmpty(text)) text = Line(data);
            Write(stdout, text);
            if (post != null) post.Join(Math.Max(0, PostMs - (int)clock.ElapsedMilliseconds));
            return 0;
        }

        static byte[] Read(Stream stdin)
        {
            var ms = new MemoryStream();
            if (stdin == null) return new byte[0];
            try
            {
                var buf = new byte[16384];
                int n;
                while (ms.Length < InputCap && (n = stdin.Read(buf, 0, (int)Math.Min(buf.Length, InputCap - ms.Length))) > 0) ms.Write(buf, 0, n);
            }
            catch (Exception) { }
            return ms.ToArray();
        }

        static void Write(Stream stdout, string text)
        {
            if (string.IsNullOrEmpty(text) || stdout == null) return;
            try
            {
                var o = new UTF8Encoding(false).GetBytes(text);
                stdout.Write(o, 0, o.Length);
                stdout.Flush();
            }
            catch (Exception) { }
        }

        // config.json without JavaScriptSerializer (fast path)
        static bool HookAddress(out int port, out string token)
        {
            port = 0;
            token = "";
            try
            {
                string file = Path.Combine(Config.Dir, "config.json");
                if (!File.Exists(file)) return false;
                var c = LiteJson.Parse(File.ReadAllText(file, Encoding.UTF8).TrimStart('\uFEFF'));
                port = (int)Num(c, "hookPort", 0);
                token = Json.Str(c, "hookToken");
            }
            catch (Exception) { return false; }
            return port > 0 && token.Length > 0;
        }

        // Profile folder: env first, then transcript
        public static string ConfigName(Dictionary<string, object> data)
        {
            string dir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            if (!string.IsNullOrEmpty(dir)) return SafeName(Tools.LastPart(dir.Trim().TrimEnd('\\', '/')));
            string p = Json.Str(data, "transcript_path").Replace('/', '\\');
            int i = p.IndexOf("\\.claude", StringComparison.OrdinalIgnoreCase);
            if (i < 0) return ".claude";
            int end = p.IndexOf('\\', i + 1);
            return SafeName(end > 0 ? p.Substring(i + 1, end - i - 1) : p.Substring(i + 1));
        }

        public static string SafeName(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in (s ?? "").ToLowerInvariant())
            {
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '-' || c == '_') sb.Append(c);
                if (sb.Length >= 40) break;
            }
            return sb.Length > 0 ? sb.ToString() : ".claude";
        }

        // LiteJson numbers are doubles; JavaScriptSerializer gives int/decimal
        static double Num(object o, string key, double fallback)
        {
            var d = o as Dictionary<string, object>;
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null || v is bool || v is string) return fallback;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); }
            catch (Exception) { return fallback; }
        }

        static bool Has(double v) { return !double.IsNaN(v) && !double.IsInfinity(v); }

        static int Pct(double v) { return (int)Math.Round(Math.Max(0, Math.Min(100, v)), MidpointRounding.AwayFromZero); }

        // What the app keeps: model, context window, cost, plan windows (null = nothing to send)
        public static Dictionary<string, object> Usage(Dictionary<string, object> data)
        {
            if (data == null) return null;
            var o = new Dictionary<string, object> { { "hook_event_name", "Usage" } };
            string session = Ascii(Json.Str(data, "session_id"), 80);
            if (session.Length > 0) o["session_id"] = session;
            string model = Ascii(Json.Str(Json.Obj(data, "model"), "display_name"), 40);
            if (model.Length > 0) o["model"] = model;
            var ctx = Context(data);
            if (ctx != null) o["ctx"] = ctx;
            double cost = Num(Json.Obj(data, "cost"), "total_cost_usd", double.NaN);
            if (Has(cost) && cost >= 0) o["cost"] = Math.Round(cost, 4);
            int found = 0;
            var limits = Json.Obj(data, "rate_limits");
            foreach (var key in Windows)
            {
                var src = Json.Obj(limits, key);
                double pct = Num(src, "used_percentage", double.NaN), at = Num(src, "resets_at", double.NaN);
                if (!Has(pct)) continue;
                var w = new Dictionary<string, object> { { "pct", Pct(pct) } };
                if (Has(at) && at > 0) w["resetsAt"] = (long)Math.Round(at > 1e12 ? at : at * 1000);
                o[key] = w;
                found++;
            }
            return session.Length > 0 || found > 0 ? o : null;
        }

        // Context window: Claude Code's used_percentage counts input tokens only (input + cache)
        static Dictionary<string, object> Context(Dictionary<string, object> data)
        {
            var cw = Json.Obj(data, "context_window");
            if (cw == null) return null;
            double size = Num(cw, "context_window_size", double.NaN), used = double.NaN;
            if (!Has(size) || size <= 0) size = double.NaN;
            var cur = Json.Obj(cw, "current_usage");
            if (cur != null)
            {
                double sum = 0;
                bool any = false;
                foreach (var k in new[] { "input_tokens", "cache_creation_input_tokens", "cache_read_input_tokens" })
                {
                    double v = Num(cur, k, double.NaN);
                    if (Has(v) && v >= 0) { sum += v; any = true; }
                }
                if (any) used = sum;
            }
            double pct = Num(cw, "used_percentage", double.NaN);
            if (!Has(pct) && Has(used) && Has(size)) pct = used * 100 / size;
            if (!Has(pct)) return null;
            if (!Has(used) && Has(size)) used = Math.Round(pct * size / 100);
            var o = new Dictionary<string, object>();
            if (Has(used)) o["used"] = (long)used;
            if (Has(size)) o["size"] = (long)size;
            o["pct"] = Pct(pct);
            return o;
        }

        // Own line when nothing is chained: model · ctx · plan windows (ASCII and a middle dot)
        public static string Line(Dictionary<string, object> data)
        {
            var parts = new List<string>();
            string model = Ascii(Json.Str(Json.Obj(data, "model"), "display_name"), 32);
            if (model.Length > 0) parts.Add(model);
            var ctx = Context(data);
            if (ctx != null) parts.Add("ctx " + ctx["pct"] + "%");
            var limits = Json.Obj(data, "rate_limits");
            string[] labels = { "5j", "7h" };
            for (int i = 0; i < Windows.Length; i++)
            {
                double v = Num(Json.Obj(limits, Windows[i]), "used_percentage", double.NaN);
                if (Has(v)) parts.Add(labels[i] + " " + Pct(v) + "%");
            }
            return string.Join(" \u00B7 ", parts.ToArray());
        }

        static string Ascii(string s, int max)
        {
            var sb = new StringBuilder();
            foreach (char c in s ?? "")
            {
                if (c >= 0x20 && c < 0x7F) sb.Append(c);
                if (sb.Length >= max) break;
            }
            return sb.ToString().Trim();
        }

        // Previous status line, same stdin; null on timeout or failure
        internal static string Chain(string command, byte[] input)
        {
            try
            {
                var psi = Shell(command);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardInput = true;
                psi.RedirectStandardOutput = true;
                psi.StandardOutputEncoding = new UTF8Encoding(false);
                psi.EnvironmentVariables[ChainEnv] = "1";
                using (var proc = Process.Start(psi))
                {
                    var read = proc.StandardOutput.ReadToEndAsync();
                    var stdin = proc.StandardInput.BaseStream;
                    // Own thread: a child may never read
                    new Thread(delegate ()
                    {
                        try { stdin.Write(input, 0, input.Length); stdin.Close(); }
                        catch (Exception) { }
                    }) { IsBackground = true }.Start();
                    if (!read.Wait(ChainMs))
                    {
                        try { proc.Kill(); }
                        catch (Exception) { }
                        return null;
                    }
                    string s = read.Result;
                    return s.Length > OutputCap ? s.Substring(0, OutputCap) : s;
                }
            }
            catch (Exception) { return null; }
        }

        // Same shell Claude Code picks
        static ProcessStartInfo Shell(string command)
        {
            string bash = GitBash();
            if (bash != null) return new ProcessStartInfo(bash, "-c " + Arg(command));
            return new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(command)));
        }

        static string GitBash()
        {
            string env = Environment.GetEnvironmentVariable("CLAUDE_CODE_GIT_BASH_PATH");
            if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                try
                {
                    if (dir.Trim().Length == 0 || !File.Exists(Path.Combine(dir.Trim(), "git.exe"))) continue;
                    string b = Path.GetFullPath(Path.Combine(dir.Trim(), "..", "bin", "bash.exe"));
                    if (File.Exists(b)) return b;
                }
                catch (Exception) { }
            }
            foreach (var root in new[] { Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramFiles(x86)"), Environment.GetEnvironmentVariable("LOCALAPPDATA") + "\\Programs" })
            {
                if (string.IsNullOrEmpty(root)) continue;
                string b = Path.Combine(root, "Git", "bin", "bash.exe");
                if (File.Exists(b)) return b;
            }
            return null;
        }

        // One argv entry, Windows quoting rules
        static string Arg(string s)
        {
            var sb = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in s)
            {
                if (c == '\\') { slashes++; continue; }
                sb.Append('\\', c == '"' ? slashes * 2 + 1 : slashes);
                slashes = 0;
                sb.Append(c);
            }
            sb.Append('\\', slashes * 2);
            return sb.Append('"').ToString();
        }
    }

    // statusLine in every Claude profile; the one there before is kept in statusline.json
    // ({"<profile>": {"had": bool, "value": <old statusLine>}}, shared with the Go build) and put back on unlink.
    static class StatusSetup
    {
        static string Store { get { return Path.Combine(Config.Dir, "statusline.json"); } }

        // Forward slashes survive Git Bash
        public static string Command()
        {
            return "\"" + AgentSetup.ExePath.Replace('\\', '/') + "\" " + StatusLine.Flag;
        }

        // Either build's entry, any install path; never Tepi's ("…Tepi.exe" --statusline)
        public static bool IsOurs(object line)
        {
            return Json.Str(line, "command").Trim().EndsWith(" " + StatusLine.Flag, StringComparison.Ordinal);
        }

        public static bool IsTepi(object line)
        {
            string c = Json.Str(line, "command");
            return c.IndexOf("tepi", StringComparison.OrdinalIgnoreCase) >= 0 && c.IndexOf("--statusline", StringComparison.Ordinal) >= 0 && !IsOurs(line);
        }

        // Tepi's status line kept here (chained behind ours)
        public static bool StoredTepi()
        {
            foreach (var kv in Load()) if (IsTepi(Json.Obj(kv.Value, "value"))) return true;
            return false;
        }

        public static bool Installed(Dictionary<string, object> root) { return root != null && IsOurs(HookSetup.Get(root, "statusLine")); }

        // Before settings.json changes: null = fine, else the reason
        public static string Check()
        {
            // Bash would expand these inside quotes
            if (Command().IndexOfAny("$`".ToCharArray()) >= 0) return Lang.T("Pindahkan AgentBridge.exe ke folder tanpa $ atau `");
            return null;
        }

        // Into one profile's settings (root changed in memory; caller saves)
        public static void Put(string dir, Dictionary<string, object> root)
        {
            string name = StatusLine.SafeName(Path.GetFileName(dir));
            var store = Load();
            object cur;
            bool had = root.TryGetValue("statusLine", out cur);
            if (!IsOurs(cur))
            {
                // Saved before settings.json changes
                var rec = new Dictionary<string, object> { { "had", had } };
                if (had) rec["value"] = cur;
                store[name] = rec;
                Save(store);
            }
            var mine = new Dictionary<string, object> { { "type", "command" }, { "command", Command() } };
            var old = Json.Obj(Json.Obj(store, name), "value");
            foreach (var k in new[] { "padding", "refreshInterval" })
                if (old != null && old.ContainsKey(k)) mine[k] = old[k];
            root["statusLine"] = mine;
        }

        // Puts back exactly what was there; true when root changed
        public static bool Take(string dir, Dictionary<string, object> root)
        {
            string name = StatusLine.SafeName(Path.GetFileName(dir));
            var store = Load();
            bool changed = false;
            if (root != null && IsOurs(HookSetup.Get(root, "statusLine")))
            {
                var rec = Json.Obj(store, name);
                if (rec != null && true.Equals(HookSetup.Get(rec, "had"))) root["statusLine"] = HookSetup.Get(rec, "value");
                else root.Remove("statusLine");
                changed = true;
            }
            if (store.Remove(name)) Save(store);
            return changed;
        }

        // Client path: no JavaScriptSerializer load
        public static string Previous(string name)
        {
            object store = null;
            try { if (File.Exists(Store)) store = LiteJson.Parse(File.ReadAllText(Store, Encoding.UTF8).TrimStart('\uFEFF')); }
            catch (Exception) { return null; }
            var value = Json.Obj(Json.Obj(store, name), "value");
            if (value == null || Json.Str(value, "type") != "command" || IsOurs(value)) return null;
            string cmd = Json.Str(value, "command");
            return cmd.Trim().Length > 0 ? cmd : null;
        }

        static Dictionary<string, object> Load()
        {
            return (File.Exists(Store) ? HookSetup.Load(Store) : null) ?? new Dictionary<string, object>();
        }

        static void Save(Dictionary<string, object> store)
        {
            Directory.CreateDirectory(Config.Dir);
            if (store.Count == 0) { if (File.Exists(Store)) File.Delete(Store); return; }
            HookSetup.Save(Store, store);
        }
    }

    // Small JSON reader for the statusline fast path (numbers are doubles)
    static class LiteJson
    {
        public static object Parse(string s)
        {
            int i = 0;
            object v = Value(s, ref i, 0);
            Skip(s, ref i);
            if (i != s.Length) throw new FormatException();
            return v;
        }

        static void Skip(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

        static object Value(string s, ref int i, int depth)
        {
            if (depth > 64) throw new FormatException();
            Skip(s, ref i);
            if (i >= s.Length) throw new FormatException();
            char c = s[i];
            if (c == '{')
            {
                var d = new Dictionary<string, object>();
                i++;
                Skip(s, ref i);
                if (i < s.Length && s[i] == '}') { i++; return d; }
                while (true)
                {
                    Skip(s, ref i);
                    if (i >= s.Length || s[i] != '"') throw new FormatException();
                    string key = Text(s, ref i);
                    Skip(s, ref i);
                    if (i >= s.Length || s[i++] != ':') throw new FormatException();
                    d[key] = Value(s, ref i, depth + 1);
                    Skip(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == '}') { i++; return d; }
                    throw new FormatException();
                }
            }
            if (c == '[')
            {
                var list = new List<object>();
                i++;
                Skip(s, ref i);
                if (i < s.Length && s[i] == ']') { i++; return list; }
                while (true)
                {
                    list.Add(Value(s, ref i, depth + 1));
                    Skip(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == ']') { i++; return list; }
                    throw new FormatException();
                }
            }
            if (c == '"') return Text(s, ref i);
            if (string.CompareOrdinal(s, i, "true", 0, 4) == 0) { i += 4; return true; }
            if (string.CompareOrdinal(s, i, "false", 0, 5) == 0) { i += 5; return false; }
            if (string.CompareOrdinal(s, i, "null", 0, 4) == 0) { i += 4; return null; }
            int start = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            double n;
            if (i == start || !double.TryParse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out n)) throw new FormatException();
            return n;
        }

        static string Text(string s, ref int i)
        {
            var sb = new StringBuilder();
            i++;
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (i >= s.Length) break;
                char e = s[i++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u':
                        if (i + 4 > s.Length) throw new FormatException();
                        sb.Append((char)Convert.ToInt32(s.Substring(i, 4), 16));
                        i += 4;
                        break;
                    default: sb.Append(e); break;
                }
            }
            throw new FormatException();
        }

        // Objects, strings, numbers (int, long, double)
        public static string Encode(object v)
        {
            var sb = new StringBuilder();
            Write(sb, v);
            return sb.ToString();
        }

        static void Write(StringBuilder sb, object v)
        {
            var d = v as Dictionary<string, object>;
            if (d != null)
            {
                sb.Append('{');
                bool first = true;
                foreach (var kv in d)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    Write(sb, kv.Key);
                    sb.Append(':');
                    Write(sb, kv.Value);
                }
                sb.Append('}');
                return;
            }
            if (v is double) { sb.Append(((double)v).ToString("R", CultureInfo.InvariantCulture)); return; }
            if (v is int || v is long) { sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture)); return; }
            if (v is bool) { sb.Append((bool)v ? "true" : "false"); return; }
            sb.Append('"');
            foreach (char c in Convert.ToString(v, CultureInfo.InvariantCulture) ?? "")
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            sb.Append('"');
        }
    }
}
