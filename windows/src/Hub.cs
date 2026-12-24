using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace AgentBridge
{
    // Loopback hook server (Tepi's AgentHub with the agent-bridge token header); approvals wait for an answer.
    class AgentHub
    {
        // Called on the hub thread; the manager is thread-safe
        public Action<HookEvent> Received;
        public Action<Approval> Expired;
        public Action<StopHold> HoldEnded;
        // Pops the session's next phone command, null when none
        public Func<string, string> TakeQueued;
        // Takes all of the session's phone commands (Claude PostToolUse), null when none
        public Func<string, string> TakeAllQueued;

        readonly int port;
        readonly string token;
        readonly int waitSeconds;
        TcpListener listener;
        public string Error;
        public int Port { get { return port; } }

        // PreToolUse questions and plans: off sends them to PermissionRequest only
        public volatile bool HoldAsks = true;
        // Stop held for a phone reply (replyOn), seconds (replyWait)
        public volatile bool ReplyOn;
        public volatile int ReplyWait = AgentReply.WaitDefault;

        public AgentHub(int port, string token, int waitSeconds)
        {
            this.port = port;
            this.token = token;
            this.waitSeconds = waitSeconds;
        }

        public void Stop()
        {
            try { if (listener != null) listener.Stop(); }
            catch (Exception ex) { Log.Write("hook stop: " + ex.Message); }
        }

        // Random free loopback port, 20000-59999 (Tepi's fixed default 47821 is skipped)
        public static int FreePort()
        {
            var bytes = new byte[4];
            using (var rng = RandomNumberGenerator.Create())
                for (int i = 0; i < 24; i++)
                {
                    rng.GetBytes(bytes);
                    int p = 20000 + (int)(BitConverter.ToUInt32(bytes, 0) % 40000);
                    if (p == 47821) continue;
                    try
                    {
                        var probe = new TcpListener(IPAddress.Loopback, p) { ExclusiveAddressUse = true };
                        probe.Start();
                        probe.Stop();
                        return p;
                    }
                    catch (SocketException) { }
                }
            return 47831;
        }

        public bool Start()
        {
            try
            {
                listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
                listener.Start();
            }
            catch (Exception ex)
            {
                Error = Lang.T("Port hook ") + port + Lang.T(" sudah dipakai aplikasi lain");
                Log.Write("hook server: " + ex.Message);
                return false;
            }
            new Thread(Accept) { IsBackground = true, Name = "hooks" }.Start();
            return true;
        }

        readonly Semaphore slots = new Semaphore(32, 32);

        void Accept()
        {
            var own = listener;
            while (true)
            {
                TcpClient c;
                try { c = own.AcceptTcpClient(); }
                catch (InvalidOperationException) { return; }
                catch (Exception ex)
                {
                    var se = ex as SocketException;
                    if (se != null && se.SocketErrorCode == SocketError.Interrupted) return;
                    Log.Write("hook accept: " + ex.Message);
                    Thread.Sleep(500);
                    continue;
                }
                if (!slots.WaitOne(0)) { c.Close(); continue; }
                new Thread(delegate () { try { Serve(c); } finally { slots.Release(); } }) { IsBackground = true, Name = "hook" }.Start();
            }
        }

        // "/hook": Claude Code over http; "/hook/<agent>": the relay command
        internal static string AgentOf(string path)
        {
            if (path == "/hook") return "claude";
            if (path.StartsWith("/hook/"))
            {
                try { return Uri.UnescapeDataString(path.Substring(6)).ToLowerInvariant(); }
                catch (Exception) { return null; }
            }
            return null;
        }

        void Serve(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 5000;
                    var stream = client.GetStream();
                    int started = Environment.TickCount;
                    string head;
                    byte[] early;
                    if (!ReadHead(stream, started, out head, out early)) { Reply(stream, 400, ""); return; }
                    var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    var parts = lines[0].Split(' ');
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int colon = lines[i].IndexOf(':');
                        if (colon > 0) headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
                    }
                    string got, agent = AgentOf(parts.Length >= 2 ? parts[1] : "");
                    // Token before body; reject browser Origin
                    if (parts[0] != "POST" || string.IsNullOrEmpty(agent) || agent.Length > 32 || headers.ContainsKey("Origin") ||
                        !headers.TryGetValue(HookSetup.TokenHeader, out got) || !SameToken(got, token))
                    {
                        Reply(stream, 403, "");
                        return;
                    }
                    byte[] body;
                    if (!ReadBody(stream, head, early, started, 8 * 1024 * 1024, out body)) { Reply(stream, 400, ""); return; }
                    Dictionary<string, object> data;
                    try { data = Json.Parse(Encoding.UTF8.GetString(body)) as Dictionary<string, object>; }
                    catch (ArgumentException) { data = null; }
                    if (data == null) { Reply(stream, 400, ""); return; }
                    var ev = new HookEvent { Agent = agent, Name = Json.Str(data, "hook_event_name"), SessionId = Json.Str(data, "session_id"), Data = data };

                    // Command queued from the phone: Claude continues with it at once (stop_hook_active or not;
                    // an empty queue answers as before, so there is never a loop). Never keystrokes.
                    if (agent == "claude" && ev.Name == "Stop" && TakeQueued != null)
                    {
                        string text = TakeQueued(ev.SessionId);
                        if (!string.IsNullOrEmpty(text))
                        {
                            ev.Delivered = text;
                            Reply(stream, 200, AgentReply.Output(text));
                            Raise(ev);
                            return;
                        }
                    }
                    // Mid-turn: a Claude tool step takes every queued command at once (additionalContext), no holding
                    if (agent == "claude" && ev.Name == "PostToolUse" && TakeAllQueued != null)
                    {
                        string text = TakeAllQueued(ev.SessionId);
                        if (!string.IsNullOrEmpty(text))
                        {
                            ev.Delivered = text;
                            Reply(stream, 200, AgentReply.MidTurn(text));
                            Raise(ev);
                            return;
                        }
                    }
                    // Opt-in: Stop waits for a phone reply
                    if (agent == "claude" && ev.Name == "Stop" && ReplyOn)
                    {
                        HoldStop(ev, client, stream);
                        return;
                    }

                    string tool = Json.Str(data, "tool_name");
                    var input = Json.Obj(data, "tool_input");
                    bool rich = agent == "claude" && AgentAsk.Rich(tool);
                    bool hold = ev.Name == "PermissionRequest" || (ev.Name == "PreToolUse" && rich && HoldAsks);
                    if (!hold)
                    {
                        Reply(stream, 200, "");
                        Raise(ev);
                        return;
                    }

                    string askKey = rich ? AgentAsk.Key(ev.SessionId, tool, input) : null;
                    AskSettled prior;
                    if (ev.Name == "PermissionRequest" && rich && TakeSettled(askKey, out prior))
                    {
                        Reply(stream, 200, AgentAsk.Output(ev.Name, AgentAsk.KindOf(tool), prior.Decision, input, prior.Answers, prior.Feedback));
                        return;
                    }

                    ev.Approval = new Approval { SessionId = ev.SessionId, Event = ev.Name };
                    if (rich) AgentAsk.Prepare(ev.Approval, tool, input);
                    bool gone = false;
                    try
                    {
                        Raise(ev);
                        var deadline = DateTime.UtcNow.AddSeconds(waitSeconds);
                        while (!ev.Approval.Answered.WaitOne(250))
                        {
                            bool late = DateTime.UtcNow > deadline;
                            if (late || Gone(client))
                            {
                                gone = !late;
                                if (ev.Approval.Answer(null)) Expire(ev.Approval);
                                break;
                            }
                        }
                        if (ev.Name == "PreToolUse" && !gone) Settle(askKey, ev.Approval);
                        Reply(stream, 200, Decision(ev.Approval));
                    }
                    finally
                    {
                        if (ev.Approval.Answer(null)) Expire(ev.Approval);
                    }
                }
                catch (Exception ex) { Log.Write("hook serve: " + ex.Message); }
            }
        }

        void HoldStop(HookEvent ev, TcpClient client, NetworkStream stream)
        {
            var h = new StopHold { SessionId = ev.SessionId, Active = Json.True(ev.Data, "stop_hook_active") };
            h.UntilUtc = DateTime.UtcNow.AddSeconds(AgentReply.Wait(ReplyWait));
            ev.Hold = h;
            try
            {
                Raise(ev);
                while (!h.Answered.WaitOne(250))
                    if (DateTime.UtcNow > h.UntilUtc || Gone(client)) { h.Answer(null); break; }
                Reply(stream, 200, AgentReply.Output(h.Reply));
            }
            finally
            {
                h.Answer(null);
                var end = HoldEnded;
                if (end != null) end(h);
            }
        }

        readonly Dictionary<string, AskSettled> settled = new Dictionary<string, AskSettled>();

        void Settle(string key, Approval a)
        {
            if (key == null) return;
            lock (settled)
            {
                var cut = DateTime.UtcNow.AddMinutes(-10);
                var old = new List<string>();
                foreach (var kv in settled) if (kv.Value.Utc < cut) old.Add(kv.Key);
                foreach (var k in old) settled.Remove(k);
                settled[key] = new AskSettled { Decision = a.Decision, Answers = a.Answers, Feedback = a.Feedback };
            }
        }

        bool TakeSettled(string key, out AskSettled s)
        {
            lock (settled)
            {
                if (key != null && settled.TryGetValue(key, out s) && s.Utc > DateTime.UtcNow.AddMinutes(-10))
                {
                    settled.Remove(key);
                    return true;
                }
                s = null;
                return false;
            }
        }

        // Hook stdout for an answered approval; "" = the terminal asks
        public static string Decision(Approval a)
        {
            if (a.Rich || a.Event != "PermissionRequest") return AgentAsk.Output(a.Event, a.Kind, a.Decision, a.Input, a.Answers, a.Feedback);
            if (a.Decision == "allow")
                return "{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionRequest\",\"decision\":{\"behavior\":\"allow\"}}}";
            if (a.Decision == "deny")
                return "{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionRequest\",\"decision\":{\"behavior\":\"deny\",\"message\":\"Ditolak dari Agent Bridge.\"}}}";
            return "";
        }

        static bool SameToken(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length || a.Length == 0) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        static bool Gone(TcpClient c)
        {
            try { return c.Client.Poll(0, SelectMode.SelectRead) && c.Client.Available == 0; }
            catch (Exception) { return true; }
        }

        void Raise(HookEvent ev)
        {
            try
            {
                var h = Received;
                if (h != null) h(ev);
                else
                {
                    if (ev.Approval != null) ev.Approval.Answer(null);
                    if (ev.Hold != null) ev.Hold.Answer(null);
                }
            }
            catch (Exception ex)
            {
                // A failed event must not strand the agent
                Log.Write("hook event: " + ex);
                if (ev.Approval != null) ev.Approval.Answer(null);
                if (ev.Hold != null) ev.Hold.Answer(null);
            }
        }

        void Expire(Approval a)
        {
            var h = Expired;
            if (h != null) h(a);
        }

        const int RequestMs = 10000;

        internal static bool ReadHead(NetworkStream s, int started, out string head, out byte[] early)
        {
            head = null;
            early = null;
            var buf = new MemoryStream();
            var one = new byte[4096];
            int headEnd = -1;
            while (headEnd < 0)
            {
                if (Environment.TickCount - started > RequestMs) return false;
                int n = s.Read(one, 0, one.Length);
                if (n <= 0) return false;
                buf.Write(one, 0, n);
                if (buf.Length > 64 * 1024) return false;
                headEnd = IndexOf(buf.GetBuffer(), (int)buf.Length);
            }
            var all = buf.ToArray();
            head = Encoding.ASCII.GetString(all, 0, headEnd);
            early = new byte[all.Length - headEnd - 4];
            Array.Copy(all, headEnd + 4, early, 0, early.Length);
            return true;
        }

        internal static bool ReadBody(NetworkStream s, string head, byte[] early, int started, int cap, out byte[] body)
        {
            body = null;
            int length = 0;
            bool expect = false;
            foreach (var l in head.Split(new[] { "\r\n" }, StringSplitOptions.None))
            {
                if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) int.TryParse(l.Substring(15).Trim(), out length);
                if (l.StartsWith("Expect:", StringComparison.OrdinalIgnoreCase) && l.IndexOf("100-continue", StringComparison.OrdinalIgnoreCase) > 0) expect = true;
            }
            if (length < 0 || length > cap) return false;
            var rest = new MemoryStream();
            rest.Write(early, 0, early.Length);
            if (expect && rest.Length < length)
            {
                var go = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                s.Write(go, 0, go.Length);
            }
            var one = new byte[8192];
            while (rest.Length < length)
            {
                if (Environment.TickCount - started > RequestMs) return false;
                int n = s.Read(one, 0, one.Length);
                if (n <= 0) return false;
                rest.Write(one, 0, n);
            }
            body = rest.ToArray();
            return true;
        }

        static int IndexOf(byte[] b, int len)
        {
            for (int i = 0; i + 3 < len; i++)
                if (b[i] == 13 && b[i + 1] == 10 && b[i + 2] == 13 && b[i + 3] == 10) return i;
            return -1;
        }

        internal static void Reply(NetworkStream s, int status, string body)
        {
            var payload = Encoding.UTF8.GetBytes(body);
            string reason = status == 200 ? "OK" : status == 403 ? "Forbidden" : status == 404 ? "Not Found" : "Bad Request";
            var h = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + " " + reason + "\r\nContent-Type: application/json\r\nContent-Length: " + payload.Length + "\r\nConnection: close\r\n\r\n");
            s.Write(h, 0, h.Length);
            s.Write(payload, 0, payload.Length);
            s.Flush();
        }
    }
}
