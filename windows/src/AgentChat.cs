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
        public const int TailBytes = 256 * 1024, TailFirst = 1024 * 1024, FewItems = 20, MaxItems = 40, TextMax = 4000, ToolMax = 60, CharsMax = 64000;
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
                    text = HookText(text);
                    if (text.Length > 0) items.Add(Item(at, 0, "phone", text, ms));
                    return;
                }
                if (Json.True(o, "isMeta") || Skip(text)) return;
                items.Add(Item(at, 0, "user", text, ms));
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

        // Slash commands, their output, reminders and interruptions are not chat
        static bool Skip(string text)
        {
            foreach (var p in new[] { "<command-", "<local-command-", "<system-reminder>", "<bash-", "<user-prompt-submit-hook>", "[Request interrupted", "Caveat: " })
                if (text.StartsWith(p, StringComparison.Ordinal)) return true;
            return false;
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
