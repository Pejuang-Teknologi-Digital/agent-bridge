using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace AgentBridge
{
    // One line of the phone's chat page
    class ChatItem
    {
        // Stable per transcript line: byte offset of the line + block index within it
        public long Seq;
        // user, assistant, tool, phone
        public string Role = "", Text = "";
        public long At;

        public Dictionary<string, object> ToJson()
        {
            return new Dictionary<string, object> { { "seq", Seq }, { "role", Role }, { "text", Text }, { "at", At } };
        }
    }

    // Claude Code transcript (jsonl) as a chat, read-only: the tail only, nothing written or logged.
    // Same mapping as the Go build (desktop/internal/core/chat.go).
    static class AgentChat
    {
        public const int TailBytes = 256 * 1024, TailFirst = 1024 * 1024, FewItems = 20, MaxItems = 40, TextMax = 4000, ToolMax = 60, TaskMax = 80, CharsMax = 64000;
        const string HookLead = "Stop hook feedback:";

        static readonly object cacheLock = new object();
        static string cachePath;
        static long cacheLength;
        static DateTime cacheWrite;
        static List<ChatItem> cacheItems;
        static long cacheStart, cacheTail;

        // Items after `after` (seq; -1 = from the start), the newest MaxItems. more: older ones exist that
        // are not in the list; reset: the transcript got shorter or was replaced (the phone starts over)
        public static List<ChatItem> Read(string path, long after, out bool more) { bool reset; return Read(path, after, out more, out reset); }

        public static List<ChatItem> Read(string path, long after, out bool more, out bool reset)
        {
            more = reset = false;
            List<ChatItem> all;
            long start, length;
            if (!Load(path, TailBytes, out all, out start, out length)) return new List<ChatItem>();
            if (after >= 0 && after >= length) { reset = true; after = -1; }
            // A first look with few lines: once more, further back
            List<ChatItem> wide;
            long wideStart, wideLength;
            if (after < 0 && start > 0 && all.Count < FewItems && Load(path, TailFirst, out wide, out wideStart, out wideLength)) { all = wide; start = wideStart; }
            return Page(all, start, after, out more);
        }

        public static List<ChatItem> Page(List<ChatItem> all, long start, long after, out bool more)
        {
            var list = all.FindAll(x => x.Seq > after);
            // Lines before the tail are not read: older ones exist
            more = start > 0 && after < start;
            if (list.Count > MaxItems) { list.RemoveRange(0, list.Count - MaxItems); more = true; }
            int chars = 0;
            foreach (var x in list) chars += x.Text.Length;
            while (list.Count > 1 && chars > CharsMax) { chars -= list[0].Text.Length; list.RemoveAt(0); more = true; }
            return list;
        }

        static bool Load(string path, int tailBytes, out List<ChatItem> items, out long start, out long length)
        {
            items = null;
            start = 0;
            length = 0;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) return false;
                long len = info.Length;
                length = len;
                var write = info.LastWriteTimeUtc;
                lock (cacheLock)
                {
                    if (cachePath == path && cacheLength == len && cacheWrite == write && cacheTail == tailBytes && cacheItems != null)
                    {
                        items = cacheItems;
                        start = cacheStart;
                        return true;
                    }
                }
                byte[] data;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    len = fs.Length;
                    length = len;
                    start = Math.Max(0, len - tailBytes);
                    fs.Seek(start, SeekOrigin.Begin);
                    data = new byte[len - start];
                    int n = 0;
                    while (n < data.Length)
                    {
                        int k = fs.Read(data, n, data.Length - n);
                        if (k <= 0) break;
                        n += k;
                    }
                    if (n < data.Length) Array.Resize(ref data, n);
                }
                items = Parse(data, start);
                lock (cacheLock)
                {
                    cachePath = path;
                    cacheLength = len;
                    cacheWrite = write;
                    cacheItems = items;
                    cacheStart = start;
                    cacheTail = tailBytes;
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        // data: bytes from `offset` in the file; a first piece cut mid-line (offset > 0) is skipped,
        // and so is a last line without its newline (still being written)
        public static List<ChatItem> Parse(byte[] data, long offset)
        {
            var items = new List<ChatItem>();
            int i = 0;
            if (offset > 0)
            {
                // The byte before the tail decides; unknown here, so the first piece is always dropped
                while (i < data.Length && data[i] != (byte)'\n') i++;
                i++;
            }
            while (i < data.Length)
            {
                int end = Array.IndexOf(data, (byte)'\n', i);
                if (end < 0) break;
                if (end - i >= 2)
                {
                    string line;
                    try { line = Encoding.UTF8.GetString(data, i, end - i).Trim(); }
                    catch (Exception) { line = ""; }
                    if (line.Length > 1 && line[0] == '{') Map(line, offset + i, items);
                }
                i = end + 1;
            }
            return items;
        }

        // One transcript line to zero or more items
        static void Map(string line, long at, List<ChatItem> items)
        {
            Dictionary<string, object> o;
            try { o = Json.Parse(line) as Dictionary<string, object>; }
            catch (Exception) { return; }
            if (o == null || Json.True(o, "isSidechain") || Json.True(o, "isCompactSummary") || Json.True(o, "isVisibleInTranscriptOnly") || Json.True(o, "isApiErrorMessage")) return;
            string type = Json.Str(o, "type");
            if (type != "user" && type != "assistant") return;
            var msg = Json.Obj(o, "message");
            if (msg == null) return;
            long ms = Time(Json.Str(o, "timestamp"));
            if (type == "user")
            {
                string text = UserText(msg);
                if (text == null) return;
                // How a phone reply or queued command comes back: the Stop hook's reason
                bool hook = text.StartsWith(HookLead, StringComparison.Ordinal) || Json.Str(Json.Obj(o, "hookFeedback"), "event") == "Stop";
                if (hook)
                {
                    text = HookText(StripReminders(text));
                    if (text.Length > 0) items.Add(Item(at, 0, "phone", text, ms));
                    return;
                }
                string shown;
                string role = UserChat(text, out shown);
                if (role == null || (role == "user" && Json.True(o, "isMeta"))) return;
                items.Add(Item(at, 0, role, shown, ms));
                return;
            }
            var blocks = Json.Arr(msg, "content");
            for (int k = 0; k < blocks.Length; k++)
            {
                var b = blocks[k] as Dictionary<string, object>;
                if (b == null) continue;
                string bt = Json.Str(b, "type");
                if (bt == "text")
                {
                    string t = Json.Str(b, "text").Trim();
                    if (t.Length > 0) items.Add(Item(at, k, "assistant", t, ms));
                }
                else if (bt == "tool_use") items.Add(Item(at, k, "tool", ToolLine(Json.Str(b, "name"), Json.Obj(b, "input")), ms));
                // thinking, redacted_thinking, others: not shown
            }
        }

        static ChatItem Item(long at, int k, string role, string text, long ms)
        {
            text = Fmt.Visible(text.Replace("\r\n", "\n"));
            if (text.Length > TextMax) text = text.Substring(0, TextMax) + "…";
            return new ChatItem { Seq = at + k, Role = role, Text = text, At = ms };
        }

        // Plain text of a user message; null for tool results, images only, or nothing
        static string UserText(Dictionary<string, object> msg)
        {
            object c;
            if (!msg.TryGetValue("content", out c) || c == null) return null;
            var s = c as string;
            if (s != null) { s = s.Trim(); return s.Length > 0 ? s : null; }
            var sb = new StringBuilder();
            foreach (var x in Json.AsArray(c))
            {
                var b = x as Dictionary<string, object>;
                if (b == null) continue;
                string bt = Json.Str(b, "type");
                if (bt == "tool_result") return null;
                if (bt == "text")
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(Json.Str(b, "text"));
                }
            }
            string t = sb.ToString().Trim();
            return t.Length > 0 ? t : null;
        }

        // What a user line shows: role "user"; "tool" for a background task that ended; null when it is
        // not chat (harness tags, command output, interruptions, images only)
        public static string UserChat(string text, out string shown)
        {
            shown = "";
            string t = StripReminders(text).Trim();
            if (t.StartsWith("<task-notification>", StringComparison.Ordinal)) { shown = TaskLine(t); return "tool"; }
            if (t.StartsWith("<command-", StringComparison.Ordinal))
            {
                shown = SlashLine(t);
                return shown.Length > 0 ? "user" : null;
            }
            if (Skip(t)) return null;
            t = StripImages(t).Trim();
            if (t.Length == 0) return null;
            shown = t;
            return "user";
        }

        // Command output, reminders, hook blocks and interruptions are not chat
        static bool Skip(string text)
        {
            foreach (var p in new[] { "<command-", "<local-command-", "<system-reminder>", "<bash-", "<user-prompt-submit-hook>", "[Request interrupted", "Caveat: " })
                if (text.StartsWith(p, StringComparison.Ordinal)) return true;
            return HarnessTag(text);
        }

        // Starts with a hyphenated lowercase tag such as <task-notification> or <local-command-stdout>
        static bool HarnessTag(string t)
        {
            if (!t.StartsWith("<", StringComparison.Ordinal)) return false;
            int end = t.IndexOf('>');
            if (end < 4) return false;
            string name = t.Substring(1, end - 1);
            if (name.StartsWith("-") || name.EndsWith("-") || name.IndexOf('-') < 0) return false;
            foreach (char c in name) if (!(c >= 'a' && c <= 'z' || c == '-')) return false;
            return true;
        }

        // Drops <system-reminder>…</system-reminder> blocks (an unclosed one: to the end)
        public static string StripReminders(string s)
        {
            const string open = "<system-reminder>", close = "</system-reminder>";
            while (true)
            {
                int i = s.IndexOf(open, StringComparison.Ordinal);
                if (i < 0) return s;
                int j = s.IndexOf(close, i, StringComparison.Ordinal);
                if (j < 0) return s.Substring(0, i);
                s = s.Substring(0, i) + s.Substring(j + close.Length);
            }
        }

        // Drops "[Image #3]" and "[Image: source: …]" placeholders (and one space after)
        public static string StripImages(string s)
        {
            var sb = new StringBuilder();
            while (true)
            {
                int i = s.IndexOf("[Image", StringComparison.Ordinal);
                if (i < 0) { sb.Append(s); return sb.ToString(); }
                int end = s.IndexOf(']', i);
                string rest = s.Substring(i + 6);
                if (end < 0 || !(rest.StartsWith(":", StringComparison.Ordinal) || rest.StartsWith(" #", StringComparison.Ordinal) && AllDigits(s.Substring(i + 8, end - i - 8))))
                {
                    sb.Append(s, 0, i + 6);
                    s = rest;
                    continue;
                }
                sb.Append(s, 0, i);
                s = s.Substring(end + 1);
                if (s.StartsWith(" ", StringComparison.Ordinal)) s = s.Substring(1);
            }
        }

        static bool AllDigits(string s)
        {
            if (s.Length == 0) return false;
            foreach (char c in s) if (c < '0' || c > '9') return false;
            return true;
        }

        // The text inside the first open…close, "" without both
        static string Between(string s, string open, string close)
        {
            int i = s.IndexOf(open, StringComparison.Ordinal);
            if (i < 0) return "";
            i += open.Length;
            int j = s.IndexOf(close, i, StringComparison.Ordinal);
            return j < 0 ? "" : s.Substring(i, j - i);
        }

        // "Tugas latar selesai: <summary>" from a <task-notification>
        static string TaskLine(string t)
        {
            string lead = "Tugas latar selesai";
            switch (Between(t, "<status>", "</status>").Trim())
            {
                case "failed": case "error": lead = "Tugas latar gagal"; break;
                case "killed": case "stopped": case "cancelled": case "canceled": lead = "Tugas latar dihentikan"; break;
            }
            string sum = Fmt.OneLine(Between(t, "<summary>", "</summary>"), TaskMax + 1);
            if (sum.Length > TaskMax) sum = sum.Substring(0, TaskMax) + "…";
            return sum.Length == 0 ? lead : lead + ": " + sum;
        }

        // Built-in commands that only change the terminal: not chat
        static readonly HashSet<string> quietCommands = new HashSet<string> { "clear", "exit", "quit", "model", "config", "status", "cost",
            "help", "context", "usage", "theme", "vim", "statusline", "doctor", "login", "logout", "resume", "mcp", "permissions", "hooks",
            "agents", "memory", "ide", "terminal-setup", "privacy-settings", "release-notes", "upgrade", "export", "add-dir", "todos", "bashes", "output-style" };

        // "/review 12" from <command-name>/review</command-name>…<command-args>12</command-args>; "" without a
        // name or for a built-in one
        static string SlashLine(string t)
        {
            string name = Between(t, "<command-name>", "</command-name>").Trim();
            if (name.StartsWith("/", StringComparison.Ordinal)) name = name.Substring(1);
            name = Fmt.OneLine(name, 60);
            if (name.Length == 0 || quietCommands.Contains(name)) return "";
            string args = Fmt.OneLine(Between(t, "<command-args>", "</command-args>"), ToolMax + 1);
            if (args.Length > ToolMax) args = args.Substring(0, ToolMax) + "…";
            return args.Length == 0 ? "/" + name : "/" + name + " " + args;
        }

        // "Stop hook feedback:\n[curl …]: text" (older) or "Stop hook feedback:\ntext"
        static string HookText(string text)
        {
            string t = text.StartsWith(HookLead, StringComparison.Ordinal) ? text.Substring(HookLead.Length) : text;
            t = t.Trim();
            if (t.StartsWith("- ")) t = t.Substring(2).TrimStart();
            if (t.StartsWith("["))
            {
                int close = t.IndexOf("]: ", StringComparison.Ordinal);
                int nl = t.IndexOf('\n');
                if (close > 0 && (nl < 0 || close < nl)) t = t.Substring(close + 3);
            }
            return t.Trim();
        }

        // "Bash · git status": shell commands cut short (they can carry secrets)
        public static string ToolLine(string name, Dictionary<string, object> input)
        {
            name = Fmt.OneLine(name ?? "", 60);
            if (name.Length == 0) name = "Tool";
            if (input == null) input = new Dictionary<string, object>();
            string what;
            if (name == "Bash" || name == "PowerShell")
            {
                string all = Fmt.OneLine(Json.Str(input, "command"), ToolMax + 1);
                what = all.Length > ToolMax ? all.Substring(0, ToolMax) + "…" : all;
            }
            else if (name.StartsWith("mcp__")) return Fmt.OneLine(Tools.Describe(name, input), 120);
            else what = Fmt.OneLine(Tools.Describe(name, input), 80);
            return what.Length > 0 ? name + " · " + what : name;
        }

        static long Time(string iso)
        {
            DateTime t;
            if (string.IsNullOrEmpty(iso) || !DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t)) return 0;
            return Fmt.UnixMs(t);
        }
    }
}
