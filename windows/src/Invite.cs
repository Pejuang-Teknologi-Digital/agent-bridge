using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentBridge
{
    // Team invite code (same format as the Go build, docs/protocol.md "Kode undangan tim"):
    //   ab1- + base64url, no padding, of {"r":"https://relay.host[/path]","t":"<team code>"[,"n":"<team name>"]}
    // It carries the team code: whoever holds it may use the team relay. Never logged.
    static class Invite
    {
        public const string Prefix = "ab1-";
        // Longest pasted text looked at, longest code accepted, longest team name kept
        const int TextMax = 8192, CodeMax = 2048, NameMax = 64;

        public sealed class Data
        {
            public string Relay, Team, Name;
        }

        static readonly Regex Token = new Regex(@"ab1-[A-Za-z0-9_\-]+={0,2}", RegexOptions.CultureInvariant);

        // ab1-… inside any pasted text (a chat line, quotes, a new line at the end); null when none
        public static string Find(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            if (text.Length > TextMax) text = text.Substring(0, TextMax);
            var m = Token.Match(text);
            return m.Success ? m.Value : null;
        }

        // null and a reason (Indonesian, Lang.T for English) when the text holds no usable invite
        public static Data Parse(string text, out string error)
        {
            error = null;
            string t = (text ?? "").Trim();
            if (t.Length == 0) { error = "Tempel kode undangan tim dulu."; return null; }
            string code = Find(t);
            if (code == null) { error = "Ini bukan kode undangan Agent Bridge (harus diawali ab1-)."; return null; }
            if (code.Length > CodeMax) { error = "Kode undangan terlalu panjang."; return null; }
            byte[] raw = FromB64Url(code.Substring(Prefix.Length).TrimEnd('='));
            Dictionary<string, object> o = null;
            if (raw != null)
            {
                try { o = Json.Parse(new UTF8Encoding(false, true).GetString(raw)) as Dictionary<string, object>; }
                catch (Exception) { o = null; }
            }
            if (o == null) { error = "Kode undangan rusak atau terpotong. Salin ulang seluruh kodenya."; return null; }
            string relay = Field(o, "r"), team = Field(o, "t"), name = Field(o, "n");
            relay = relay == null ? null : relay.Trim().TrimEnd('/');
            if (relay == null || !PhoneRelay.UrlOk(relay)) { error = "Alamat relay di kode undangan tidak valid (harus https://)."; return null; }
            team = team == null ? null : team.Trim();
            if (team == null || !PhoneRelay.TeamOk(team)) { error = "Kode tim di kode undangan harus 8-128 karakter tanpa spasi."; return null; }
            return new Data { Relay = relay, Team = team, Name = CleanName(name) };
        }

        // null when the relay address or team code would not pass Parse
        public static string Encode(string relay, string team, string name)
        {
            relay = (relay ?? "").Trim().TrimEnd('/');
            team = (team ?? "").Trim();
            if (!PhoneRelay.UrlOk(relay) || !PhoneRelay.TeamOk(team)) return null;
            name = CleanName(name);
            var sb = new StringBuilder("{\"r\":");
            Quote(sb, relay);
            sb.Append(",\"t\":");
            Quote(sb, team);
            if (name.Length > 0) { sb.Append(",\"n\":"); Quote(sb, name); }
            sb.Append('}');
            return Prefix + ToB64Url(new UTF8Encoding(false).GetBytes(sb.ToString()));
        }

        static string Field(Dictionary<string, object> o, string key)
        {
            object v;
            return o.TryGetValue(key, out v) ? v as string : null;
        }

        static string CleanName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            var sb = new StringBuilder();
            foreach (char c in name) if (!char.IsControl(c)) sb.Append(c);
            string s = sb.ToString().Trim();
            return s.Length <= NameMax ? s : s.Substring(0, NameMax).Trim();
        }

        // Compact JSON string: only what JSON requires is escaped (same bytes as the Go build)
        static void Quote(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                if (c == '"') sb.Append("\\\"");
                else if (c == '\\') sb.Append("\\\\");
                else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            sb.Append('"');
        }

        static string ToB64Url(byte[] b)
        {
            return Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        static byte[] FromB64Url(string s)
        {
            if (s.Length == 0 || s.Length % 4 == 1) return null;
            s = s.Replace('-', '+').Replace('_', '/');
            s += new string('=', (4 - s.Length % 4) % 4);
            try { return Convert.FromBase64String(s); }
            catch (FormatException) { return null; }
        }
    }

    // AgentBridge.exe --join <code>: applies an invite for scripted installs, prints the result, exits 0 or 1.
    // The app must not be running (it would write its own config over this one).
    static class InviteCli
    {
        public const string Flag = "--join";

        [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

        public static int Run(string[] args)
        {
            // A window app: borrow the console it was started from, unless output is piped already
            if (!Console.IsOutputRedirected) try { AttachConsole(-1); } catch (Exception) { }
            string text = args.Length > 1 ? string.Join(" ", args, 1, args.Length - 1) : "";
            string bad;
            if (Invite.Parse(text, out bad) == null) { Console.WriteLine("Gagal: " + bad); return 1; }
            System.Threading.Mutex m;
            if (System.Threading.Mutex.TryOpenExisting(App.MutexName, out m))
            {
                m.Dispose();
                Console.WriteLine(App.Name + " sedang berjalan. Tutup dulu dari tray (Keluar), lalu ulangi.");
                return 1;
            }
            var br = new Bridge();
            string err = br.JoinInvite(text);
            if (err != null) { Console.WriteLine("Gagal: " + err); return 1; }
            string who = br.C.TeamName.Length > 0 ? " (" + br.C.TeamName + ")" : "";
            Console.WriteLine("Tergabung ke relay tim" + who + ": " + br.C.RelayUrl);
            Console.WriteLine("Buka " + App.Name + " lalu pasangkan HP.");
            return 0;
        }
    }
}
