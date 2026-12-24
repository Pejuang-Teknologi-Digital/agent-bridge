using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace AgentBridge
{
    static class App
    {
        public const string Name = "Agent Bridge";
        public const string Version = "0.1.0";
        // Shared with the Go build of agent-bridge: one of the two runs at a time, and its
        // "--ab-relay" hook command checks this before connecting. Tepi uses Local\TepiIsland.
        public const string MutexName = @"Local\AgentBridge.Running";
    }

    static class Log
    {
        static readonly object gate = new object();

        public static string FilePath { get { return Path.Combine(Config.Dir, "agent-bridge.log"); } }

        public static void Write(string message)
        {
            try
            {
                lock (gate)
                {
                    Directory.CreateDirectory(Config.Dir);
                    var fi = new FileInfo(FilePath);
                    if (fi.Exists && fi.Length > 512 * 1024)
                    {
                        File.Delete(FilePath + ".1");
                        fi.MoveTo(FilePath + ".1");
                    }
                    File.AppendAllText(FilePath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + message + Environment.NewLine);
                }
            }
            catch (Exception) { }
        }
    }

    // config.json in %APPDATA%\agent-bridge (same file and names as the Go build, so both read it).
    // Unknown keys are kept. AGENT_BRIDGE_HOME overrides the folder (tests, portable use).
    class Config
    {
        public static string Dir
        {
            get
            {
                string d = Environment.GetEnvironmentVariable("AGENT_BRIDGE_HOME");
                if (!string.IsNullOrEmpty(d)) return Path.GetFullPath(d);
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "agent-bridge");
            }
        }

        public static bool TestMode { get { return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AGENT_BRIDGE_HOME")); } }

        // Agent config home; tests point it at a temp folder
        public static string Home
        {
            get
            {
                string h = Environment.GetEnvironmentVariable("AGENT_BRIDGE_USERHOME");
                return !string.IsNullOrEmpty(h) ? h : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
        }

        public static bool FakeHome { get { return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AGENT_BRIDGE_USERHOME")); } }

        static readonly object gate = new object();
        readonly Dictionary<string, object> raw;
        public readonly bool Fresh;

        string File { get { return Path.Combine(Dir, "config.json"); } }

        public Config()
        {
            lock (gate)
            {
                Fresh = !System.IO.File.Exists(File);
                try { raw = Json.Parse(Fresh ? "" : System.IO.File.ReadAllText(File, Encoding.UTF8)) as Dictionary<string, object>; }
                catch (Exception ex) { Log.Write("config: " + ex.Message); }
                if (raw == null) raw = new Dictionary<string, object>();
            }
        }

        public void Save()
        {
            lock (gate)
            {
                try
                {
                    Directory.CreateDirectory(Dir);
                    AtomicFile.Write(File, new UTF8Encoding(false).GetBytes(JsonPretty.Write(raw) + "\n"));
                }
                catch (Exception ex) { Log.Write("config save: " + ex.Message); }
            }
        }

        public string Str(string key, string fallback) { lock (gate) { object v; return raw.TryGetValue(key, out v) && v is string ? (string)v : fallback; } }
        public int Int(string key, int fallback) { lock (gate) { object v; return raw.TryGetValue(key, out v) && v is int ? (int)v : fallback; } }
        public bool Bool(string key, bool fallback) { lock (gate) { object v; return raw.TryGetValue(key, out v) && v is bool ? (bool)v : fallback; } }
        public bool Has(string key) { lock (gate) return raw.ContainsKey(key); }
        public void Set(string key, object value) { lock (gate) raw[key] = value; }

        public List<string> List(string key)
        {
            var list = new List<string>();
            lock (gate)
            {
                object v;
                if (raw.TryGetValue(key, out v)) foreach (var x in Json.AsArray(v)) if (x is string) list.Add((string)x);
            }
            return list;
        }

        // Typed settings, names as in the Go build's config.json
        public int HookPort { get { return Int("hookPort", 0); } set { Set("hookPort", value); } }
        public string HookToken { get { return Str("hookToken", ""); } set { Set("hookToken", value); } }
        public int PhonePort { get { return Int("phonePort", 0); } set { Set("phonePort", value); } }
        public int Wait { get { return Int("wait", 110); } }
        public bool HoldAsks { get { return Bool("holdAsks", true); } }
        public bool ReplyOn { get { return Bool("replyOn", true); } set { Set("replyOn", value); } }
        public int ReplyWait { get { return Int("replyWait", AgentReply.WaitDefault); } set { Set("replyWait", value); } }
        public bool QueueOn { get { return Bool("queueOn", true); } set { Set("queueOn", value); } }
        // Claude Code sessions that started before this app: transcript tails, read-only, local
        public bool Discover { get { return Bool("discover", true); } set { Set("discover", value); } }
        // Phone chat page: the session's transcript, read-only, sent sealed (protocol 5)
        public bool ChatOn { get { return Bool("chatOn", true); } set { Set("chatOn", value); } }
        public bool RelayOn { get { return Bool("relayOn", Baked.Has); } set { Set("relayOn", value); } }
        public string RelayUrl { get { return Str("relayUrl", Baked.RelayUrl); } set { Set("relayUrl", value); } }
        // Windows island only: LAN listener for the phone (off by default when the team relay is baked in)
        public bool LanOn { get { return Bool("lanOn", !Baked.Has); } set { Set("lanOn", value); } }
        // The Wi-Fi switch was set by hand: joining a team relay then leaves it as it is
        public bool LanChosen { get { return Bool("lanChosen", false); } set { Set("lanChosen", value); } }
        // Team name from the invite code, display only
        public string TeamName { get { return Str("teamName", ""); } set { Set("teamName", value); } }
        public string Lang { get { return Str("lang", "id"); } set { Set("lang", value); } }
        public bool Light { get { return Bool("light", false); } set { Set("light", value); } }
        public bool WizardDone { get { return Bool("wizardDone", false); } set { Set("wizardDone", value); } }
        // Windows island only: Settings > Notifikasi, and the island hidden from the tray
        public bool ToastOn { get { return Bool("toastOn", true); } set { Set("toastOn", value); } }
        public bool DoneToast { get { return Bool("doneToast", true); } set { Set("doneToast", value); } }
        public bool DonePhone { get { return Bool("donePhone", true); } set { Set("donePhone", value); } }
        public bool SoundOn { get { return Bool("soundOn", false); } set { Set("soundOn", value); } }
        public bool QuietFull { get { return Bool("quietFull", true); } set { Set("quietFull", value); } }
        public bool IslandHidden { get { return Bool("islandHidden", false); } set { Set("islandHidden", value); } }
    }

    // DPAPI (current Windows user) blobs next to config.json: phone.key, relay.secret, relay.team
    static class Secrets
    {
        public const string Phone = "phone.key", Relay = "relay.secret", Team = "relay.team";

        static string PathOf(string name) { return Path.Combine(Config.Dir, name); }

        public static void Save(string name, string secret)
        {
            Directory.CreateDirectory(Config.Dir);
            AtomicFile.Write(PathOf(name), ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), null, DataProtectionScope.CurrentUser));
        }

        public static string Load(string name)
        {
            try
            {
                string p = PathOf(name);
                if (!File.Exists(p)) return null;
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(p), null, DataProtectionScope.CurrentUser));
            }
            catch (Exception ex) { Log.Write("secret " + name + ": " + ex.Message); return null; }
        }

        public static void Delete(string name)
        {
            try
            {
                string p = PathOf(name);
                if (File.Exists(p)) File.Delete(p);
                if (File.Exists(p + ".tmp")) File.Delete(p + ".tmp");
            }
            catch (Exception ex) { Log.Write("secret delete: " + ex.Message); }
        }
    }

    // HKCU Run "AgentBridge" (same value as the Go build): "<exe>" --login
    static class AutoStart
    {
        const string Entry = "AgentBridge", Key = @"Software\Microsoft\Windows\CurrentVersion\Run";

        static string Want { get { return "\"" + System.Windows.Forms.Application.ExecutablePath + "\" --login"; } }

        public static bool Enabled
        {
            get
            {
                using (var run = Registry.CurrentUser.OpenSubKey(Key))
                    return run != null && run.GetValue(Entry) != null;
            }
            set
            {
                if (Config.TestMode) return;
                using (var run = Registry.CurrentUser.CreateSubKey(Key))
                {
                    if (!value) { run.DeleteValue(Entry, false); return; }
                    run.SetValue(Entry, Want);
                }
            }
        }

        // Existing entry pointing elsewhere (moved exe, Go build): point it here
        public static void Refresh()
        {
            try { if (Enabled) using (var run = Registry.CurrentUser.OpenSubKey(Key)) if ((run.GetValue(Entry) as string) != Want) Enabled = true; }
            catch (Exception ex) { Log.Write("autostart: " + ex.Message); }
        }
    }

    // Damped spring
    class Spring
    {
        public float Value, Velocity, Target, K, D;
        readonly float epsilon;

        public Spring(float value, float k, float d, float epsilon)
        {
            Value = Target = value;
            K = k;
            D = d;
            this.epsilon = epsilon;
        }

        public void Step(float dt)
        {
            if (Settled) { Snap(Target); return; }
            int n = (int)Math.Ceiling(dt / 0.002f);
            if (n < 1) n = 1;
            float h = dt / n;
            while (n-- > 0)
            {
                float accel = K * (Target - Value) - D * Velocity;
                Velocity += accel * h;
                Value += Velocity * h;
            }
        }

        public bool Settled { get { return Math.Abs(Target - Value) < epsilon && Math.Abs(Velocity) < 6 * epsilon; } }

        public void Snap(float v) { Value = Target = v; Velocity = 0; }

        // Stiffness k, damping ratio zeta
        public void Tune(float k, float zeta)
        {
            K = k;
            D = 2 * Anim.Damping(zeta) * (float)Math.Sqrt(k);
        }
    }

    static class Anim
    {
        public static bool Reduced;
        // Tepi's motion.feel scale: one speed here
        public const float Pace = 1f;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool SystemParametersInfo(uint action, uint param, out bool value, uint winIni);

        public static void Read()
        {
            bool on;
            Reduced = SystemParametersInfo(0x1042, 0, out on, 0) && !on;
        }

        public static float Damping(float zeta) { return Reduced ? Math.Max(1f, zeta) : zeta; }

        public static float Response(float seconds) { return seconds; }
    }

    static class Ease
    {
        public static float Clamp01(float t) { return Math.Min(1f, Math.Max(0f, t)); }
        public static float OutCubic(float t) { float r = 1 - Clamp01(t); return 1 - r * r * r; }
        public static float InOutCubic(float t) { t = Clamp01(t); return t < 0.5f ? 4 * t * t * t : 1 - (float)Math.Pow(-2 * t + 2, 3) / 2; }
        public static float Lerp(float a, float b, float t) { return a + (b - a) * t; }
    }

    // Loose JSON over JavaScriptSerializer output
    static class Json
    {
        public static object Parse(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            return new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 }.DeserializeObject(text);
        }

        public static string Encode(object value) { return new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 }.Serialize(value); }

        // Sorted keys: same request, same text
        public static string Canonical(object value)
        {
            var sb = new StringBuilder();
            Canon(value, sb);
            return sb.ToString();
        }

        static void Canon(object o, StringBuilder sb)
        {
            var d = o as Dictionary<string, object>;
            if (d != null)
            {
                var keys = new List<string>(d.Keys);
                keys.Sort(StringComparer.Ordinal);
                sb.Append('{');
                for (int i = 0; i < keys.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(Encode(keys[i])).Append(':');
                    Canon(d[keys[i]], sb);
                }
                sb.Append('}');
                return;
            }
            var list = o as ArrayList;
            var arr = o as object[] ?? (list != null ? list.ToArray() : null);
            if (arr != null)
            {
                sb.Append('[');
                for (int i = 0; i < arr.Length; i++) { if (i > 0) sb.Append(','); Canon(arr[i], sb); }
                sb.Append(']');
                return;
            }
            sb.Append(Encode(o));
        }

        public static string Sha256(string text)
        {
            using (var h = SHA256.Create())
            {
                var sb = new StringBuilder(64);
                foreach (var b in h.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""))) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        public static Dictionary<string, object> Obj(object o, string key)
        {
            var d = o as Dictionary<string, object>;
            object v;
            return d != null && d.TryGetValue(key, out v) ? v as Dictionary<string, object> : null;
        }

        public static object[] AsArray(object v)
        {
            if (v == null) return new object[0];
            var a = v as object[];
            if (a != null) return a;
            var list = v as ArrayList;
            if (list != null) return list.ToArray();
            var gl = v as List<object>;
            return gl != null ? gl.ToArray() : new object[0];
        }

        public static object[] Arr(object o, string key)
        {
            var d = o as Dictionary<string, object>;
            object v;
            return d == null || !d.TryGetValue(key, out v) ? new object[0] : AsArray(v);
        }

        public static string Str(object o, string key)
        {
            var d = o as Dictionary<string, object>;
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return "";
            if (v is ICollection) return "";
            return v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        // JSON true, or the strings "True"/"true"
        public static bool True(object o, string key)
        {
            var d = o as Dictionary<string, object>;
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return false;
            if (v is bool) return (bool)v;
            var s = v as string;
            return s != null && s.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        public static double Num(object o, string key, double fallback)
        {
            var d = o as Dictionary<string, object>;
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null || v is string || v is ICollection) return fallback;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); }
            catch (Exception) { return fallback; }
        }
    }

    // Two-space JSON, key order kept, like Claude Code and the Go build write
    static class JsonPretty
    {
        public static string Write(object v)
        {
            var sb = new StringBuilder();
            Write(sb, v, 0);
            return sb.ToString();
        }

        static void Write(StringBuilder sb, object v, int depth)
        {
            string pad = new string(' ', depth * 2), inner = new string(' ', depth * 2 + 2);
            var dict = v as IDictionary;
            if (dict != null)
            {
                if (dict.Count == 0) { sb.Append("{}"); return; }
                sb.Append("{\n");
                int i = 0;
                foreach (DictionaryEntry kv in dict)
                {
                    sb.Append(inner);
                    Str(sb, kv.Key.ToString());
                    sb.Append(": ");
                    Write(sb, kv.Value, depth + 1);
                    sb.Append(++i < dict.Count ? ",\n" : "\n");
                }
                sb.Append(pad).Append('}');
                return;
            }
            if (v is string) { Str(sb, (string)v); return; }
            if (v == null) { sb.Append("null"); return; }
            if (v is bool) { sb.Append((bool)v ? "true" : "false"); return; }
            var list = v as IEnumerable;
            if (list != null)
            {
                var items = new List<object>();
                foreach (var x in list) items.Add(x);
                if (items.Count == 0) { sb.Append("[]"); return; }
                sb.Append("[\n");
                for (int i = 0; i < items.Count; i++)
                {
                    sb.Append(inner);
                    Write(sb, items[i], depth + 1);
                    sb.Append(i + 1 < items.Count ? ",\n" : "\n");
                }
                sb.Append(pad).Append(']');
                return;
            }
            sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture));
        }

        static void Str(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }
    }

    // Temp file then swap
    static class AtomicFile
    {
        public static void Write(string path, byte[] data)
        {
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, data);
            if (!File.Exists(path)) { File.Move(tmp, path); return; }
            try { File.Replace(tmp, path, null); }
            catch (IOException)
            {
                File.Copy(tmp, path, true);
                File.Delete(tmp);
            }
        }
    }

    static class Fmt
    {
        public static string Ago(DateTime utc)
        {
            var d = DateTime.UtcNow - utc;
            if (d.TotalSeconds < 45) return Lang.T("baru saja");
            if (d.TotalMinutes < 60) return (int)d.TotalMinutes + Lang.T(" mnt lalu");
            if (d.TotalHours < 24) return (int)d.TotalHours + Lang.T(" jam lalu");
            return (int)d.TotalDays + Lang.T(" hari lalu");
        }

        // Bidi, zero-width, control: shown, never obeyed
        public static string Visible(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            StringBuilder sb = null;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool hidden = Hidden(c);
                if (!hidden && c != '\r') { if (sb != null) sb.Append(c); continue; }
                if (sb == null) sb = new StringBuilder(s, 0, i, s.Length + 16);
                if (hidden) sb.Append("<U+").Append(((int)c).ToString("X4")).Append('>');
            }
            return sb == null ? s : sb.ToString();
        }

        public static string StripHidden(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            var sb = new StringBuilder(s.Length);
            foreach (char c in s) if (!Hidden(c)) sb.Append(c);
            return sb.ToString();
        }

        static bool Hidden(char c)
        {
            return (c < 0x20 && c != '\n' && c != '\t' && c != '\r') || (c >= 0x7F && c <= 0x9F) || c == 0x00AD || c == 0x061C || c == 0x180E ||
                   (c >= 0x200B && c <= 0x200F) || (c >= 0x202A && c <= 0x202E) || (c >= 0x2060 && c <= 0x2069) || c == 0xFEFF;
        }

        public static string OneLine(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var flat = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                bool gap = c == ' ' || c == '\r' || c == '\n' || c == '\t';
                if (!gap) flat.Append(c);
                else if (flat.Length == 0 || flat[flat.Length - 1] != ' ') flat.Append(' ');
            }
            string one = flat.ToString().Trim();
            return one.Length <= max ? one : one.Substring(0, max);
        }

        public static long UnixMs(DateTime utc) { return (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; }
    }

    // Team defaults baked in at build time (BuildDefaults.cs from AB_RELAY_URL / AB_TEAM_CODE)
    static partial class Baked
    {
        static string Decode(string b64)
        {
            try { return b64.Length == 0 ? "" : Encoding.UTF8.GetString(Convert.FromBase64String(b64)).Trim(); }
            catch (FormatException) { return ""; }
        }

        public static string RelayUrl { get { return Decode(RelayB64); } }
        public static string TeamCode { get { return Decode(TeamB64); } }
        public static bool Has { get { return PhoneRelay.UrlOk(RelayUrl) && PhoneRelay.TeamOk(TeamCode); } }
    }
}
