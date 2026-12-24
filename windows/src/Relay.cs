using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace AgentBridge
{
    // Hook bridge for command-based agents (same flags as the Go build):
    // AgentBridge.exe --ab-relay <agent> [--reply] [--json] [--event <name>] < event.json
    // Always exits 0 and prints nothing on failure: an agent never blocks because the app is down.
    static class Relay
    {
        public static int Run(string[] args, Stream stdin, Stream stdout)
        {
            string agent = args.Length > 1 ? args[1] : "agent";
            bool reply = Array.IndexOf(args, "--reply") > 1, json = Array.IndexOf(args, "--json") > 1;
            int ei = Array.IndexOf(args, "--event");
            string ev = ei > 1 && ei + 1 < args.Length ? args[ei + 1] : null;

            byte[] body = null;
            if (stdin != null)
            {
                try
                {
                    var ms = new MemoryStream();
                    var buf = new byte[65536];
                    int n;
                    while ((n = stdin.Read(buf, 0, buf.Length)) > 0 && ms.Length <= 8 * 1024 * 1024) ms.Write(buf, 0, n);
                    body = ms.Length <= 8 * 1024 * 1024 ? ms.ToArray() : null;
                }
                catch (Exception) { }
            }

            string answer = "";
            if (body != null && body.Length > 0 && Running())
            {
                if (ev != null) body = WithEvent(body, ev);
                var c = new Config();
                answer = Post(c.HookPort, c.HookToken, "/hook/" + Uri.EscapeDataString(agent), body, reply ? 125000 : 2000);
            }
            if (!reply) answer = "";
            if (json && answer.Trim().Length == 0) answer = "{}";
            if (answer.Length > 0 && stdout != null)
            {
                try { var o = Encoding.UTF8.GetBytes(answer); stdout.Write(o, 0, o.Length); stdout.Flush(); }
                catch (Exception) { }
            }
            return 0;
        }

        // Refused loopback connects stall ~1 s on Windows: check the app's mutex first
        public static bool Running()
        {
            Mutex m;
            if (!Mutex.TryOpenExisting(App.MutexName, out m)) return false;
            m.Dispose();
            return true;
        }

        internal static byte[] WithEvent(byte[] body, string ev)
        {
            string s = Encoding.UTF8.GetString(body);
            int open = s.IndexOf('{');
            if (open < 0) return body;
            int next = open + 1;
            while (next < s.Length && char.IsWhiteSpace(s[next])) next++;
            string field = "\"hook_event_name\":\"" + ev.Replace("\\", "").Replace("\"", "") + "\"" + (next < s.Length && s[next] == '}' ? "" : ",");
            return Encoding.UTF8.GetBytes(s.Substring(0, open + 1) + field + s.Substring(open + 1));
        }

        // Raw socket: no proxy lookup; "" on any failure
        public static string Post(int port, string token, string path, byte[] body, int timeoutMs) { return Post(port, token, path, body, timeoutMs, 1000); }

        public static string Post(int port, string token, string path, byte[] body, int timeoutMs, int connectMs)
        {
            if (string.IsNullOrEmpty(token) || port <= 0) return "";
            try
            {
                using (var c = new TcpClient())
                {
                    var ar = c.BeginConnect(IPAddress.Loopback, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(connectMs)) return "";
                    c.EndConnect(ar);
                    c.SendTimeout = c.ReceiveTimeout = timeoutMs;
                    var st = c.GetStream();
                    var head = Encoding.ASCII.GetBytes("POST " + path + " HTTP/1.1\r\nHost: 127.0.0.1\r\n" + HookSetup.TokenHeader + ": " + token +
                                                      "\r\nContent-Type: application/json\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n");
                    st.Write(head, 0, head.Length);
                    st.Write(body, 0, body.Length);
                    var ms = new MemoryStream();
                    var buf = new byte[8192];
                    int n;
                    while ((n = st.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
                    string all = Encoding.UTF8.GetString(ms.ToArray());
                    int at = all.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    return all.StartsWith("HTTP/1.1 200") && at > 0 ? all.Substring(at + 4) : "";
                }
            }
            catch (Exception) { return ""; }
        }
    }
}
