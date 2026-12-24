using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace AgentBridge
{
    // Phone link (Tepi's wire format, unchanged): paired by a typed/scanned code, sealed bodies.
    // Served on the LAN listener (optional) and through the relay. Agents only: files, clipboard and
    // notifications are answered harmlessly, like the Go build.
    class PhoneLink : IPhoneSink
    {
        const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
        readonly object sync = new object();
        TcpListener listener;
        volatile bool stopped;
        byte[] key, codeKey;
        string code;
        DateTime codeUntilUtc;
        int misses, version;
        string state = "{}";
        readonly Dictionary<string, DateTime> nonces = new Dictionary<string, DateTime>();
        readonly Semaphore slots = new Semaphore(8, 8);

        public int Port;
        public string Device = "", Error;
        // Relay address for this laptop; null when off
        public volatile string RelayBase;
        public DateTime SeenUtc;
        // Long poll limit (tests shorten it)
        public int PollMs = 25000;

        public Action<int, string, bool, bool> Decided;
        public Action<int, string> DoneReplied;
        public Action<int, Dictionary<string, object>> Replied;
        public Action<int, string> Queued;
        public Action<int> QueueCancelled;
        // Protocol 5: {chat:{session, after}} answered in the decide reply
        public Func<int, long, Dictionary<string, object>> Chat;
        public Action Paired;

        public PhoneLink()
        {
            try
            {
                var saved = Json.Parse(Secrets.Load(Secrets.Phone) ?? "");
                if (saved != null)
                {
                    var k = Convert.FromBase64String(Json.Str(saved, "key"));
                    if (k.Length == 32) { key = k; Device = Json.Str(saved, "device"); }
                }
            }
            catch (Exception ex) { Log.Write("phone key: " + ex.Message); key = null; }
        }

        public bool IsPaired { get { return key != null; } }

        public bool Online { get { return key != null && (DateTime.UtcNow - SeenUtc).TotalSeconds < 45; } }

        public bool Listening { get { return listener != null; } }

        public string Code { get { lock (sync) return code != null && DateTime.UtcNow < codeUntilUtc ? code : null; } }

        public DateTime CodeUntilUtc { get { lock (sync) return codeUntilUtc; } }

        // LAN listener on all interfaces (Windows Firewall asks once); port 0 = any
        public bool Listen(int port)
        {
            if (listener != null) return true;
            try
            {
                var l = new TcpListener(IPAddress.Any, port) { ExclusiveAddressUse = true };
                l.Start();
                listener = l;
                Port = ((IPEndPoint)l.LocalEndpoint).Port;
            }
            catch (Exception ex)
            {
                Error = Lang.T("Port HP tidak bisa dibuka");
                Log.Write("phone listen: " + ex.Message);
                return false;
            }
            Error = null;
            new Thread(Accept) { IsBackground = true, Name = "phone" }.Start();
            return true;
        }

        public void Unlisten()
        {
            var l = listener;
            listener = null;
            try { if (l != null) l.Stop(); }
            catch (Exception ex) { Log.Write("phone stop: " + ex.Message); }
        }

        public void Stop()
        {
            stopped = true;
            Unlisten();
            lock (sync) Monitor.PulseAll(sync);
        }

        // 12 characters, about 59 bits; valid five minutes
        public string NewCode()
        {
            var sb = new StringBuilder();
            var b = new byte[1];
            using (var rng = RandomNumberGenerator.Create())
                while (sb.Length < 12)
                {
                    rng.GetBytes(b);
                    if (b[0] < 248) sb.Append(Alphabet[b[0] % Alphabet.Length]);
                }
            string c = sb.ToString();
            var k = Derive(c);
            lock (sync)
            {
                code = c.Substring(0, 4) + "-" + c.Substring(4, 4) + "-" + c.Substring(8, 4);
                codeKey = k;
                codeUntilUtc = DateTime.UtcNow.AddMinutes(5);
                misses = 0;
            }
            return code;
        }

        public void Forget()
        {
            lock (sync) { key = null; Device = ""; }
            Secrets.Delete(Secrets.Phone);
        }

        public void Publish(string json)
        {
            lock (sync)
            {
                if (json == state) return;
                version++;
                state = json;
                Monitor.PulseAll(sync);
            }
        }

        // Up to three LAN IPv4 with a gateway, for the QR
        public static List<string> Addresses()
        {
            var list = new List<string>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    var props = ni.GetIPProperties();
                    if (props.GatewayAddresses.Count == 0) continue;
                    foreach (var ua in props.UnicastAddresses)
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork && list.Count < 3) list.Add(ua.Address.ToString());
                }
            }
            catch (Exception ex) { Log.Write("phone address: " + ex.Message); }
            return list;
        }

        // agentbridge://pair?a=ip:port,...&c=CODE[&r=relay base]; a= only when the LAN listener is on
        public static string PairLink(List<string> addresses, int port, string code, string relay)
        {
            var hosts = new List<string>();
            if (addresses != null && port > 0) foreach (var a in addresses) hosts.Add(a + ":" + port);
            string link = "agentbridge://pair?" + (hosts.Count > 0 ? "a=" + string.Join(",", hosts.ToArray()) + "&" : "") + "c=" + code;
            return !string.IsNullOrEmpty(relay) ? link + "&r=" + Uri.EscapeDataString(relay) : link;
        }

        internal static byte[] Derive(string c)
        {
            using (var kdf = new Rfc2898DeriveBytes(Encoding.UTF8.GetBytes(c.Replace("-", "").ToUpperInvariant()), Encoding.UTF8.GetBytes("tepi.phone.v1"), 60000, HashAlgorithmName.SHA256))
                return kdf.GetBytes(32);
        }

        static byte[] Sub(byte[] k, string label) { using (var h = new HMACSHA256(k)) return h.ComputeHash(Encoding.UTF8.GetBytes(label)); }

        internal static string Mac(byte[] k, string text) { using (var h = new HMACSHA256(Sub(k, "mac"))) return Hex(h.ComputeHash(Encoding.UTF8.GetBytes(text))); }

        internal static string Hex(byte[] b)
        {
            var sb = new StringBuilder(b.Length * 2);
            foreach (var x in b) sb.Append(x.ToString("x2"));
            return sb.ToString();
        }

        static bool Same(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int d = 0;
            for (int i = 0; i < a.Length; i++) d |= a[i] ^ b[i];
            return d == 0;
        }

        internal static string Seal(byte[] k, string plain)
        {
            using (var aes = Aes.Create())
            {
                aes.Key = Sub(k, "enc");
                aes.GenerateIV();
                using (var e = aes.CreateEncryptor())
                {
                    var data = Encoding.UTF8.GetBytes(plain);
                    var ct = e.TransformFinalBlock(data, 0, data.Length);
                    var all = new byte[16 + ct.Length];
                    Array.Copy(aes.IV, all, 16);
                    Array.Copy(ct, 0, all, 16, ct.Length);
                    return Convert.ToBase64String(all);
                }
            }
        }

        internal static string Open(byte[] k, string sealedText)
        {
            var all = Convert.FromBase64String(sealedText);
            if (all.Length < 32) throw new CryptographicException("short");
            using (var aes = Aes.Create())
            {
                aes.Key = Sub(k, "enc");
                var iv = new byte[16];
                Array.Copy(all, iv, 16);
                aes.IV = iv;
                using (var d = aes.CreateDecryptor())
                    return Encoding.UTF8.GetString(d.TransformFinalBlock(all, 16, all.Length - 16));
            }
        }

        void Accept()
        {
            var own = listener;
            if (own == null) return;
            while (true)
            {
                TcpClient c;
                try { c = own.AcceptTcpClient(); }
                catch (InvalidOperationException) { return; }
                catch (Exception ex)
                {
                    var se = ex as SocketException;
                    if (se != null && se.SocketErrorCode == SocketError.Interrupted) return;
                    if (listener != own) return;
                    Log.Write("phone accept: " + ex.Message);
                    Thread.Sleep(500);
                    continue;
                }
                if (!slots.WaitOne(0)) { c.Close(); continue; }
                new Thread(delegate () { try { Serve(c); } finally { slots.Release(); } }) { IsBackground = true, Name = "phone req" }.Start();
            }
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
                    byte[] early, body;
                    if (!AgentHub.ReadHead(stream, started, out head, out early)) return;
                    var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    var parts = lines[0].Split(' ');
                    var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int colon = lines[i].IndexOf(':');
                        if (colon > 0) h[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
                    }
                    string path = parts.Length >= 2 ? parts[1] : "";
                    if (path == "/phone/put") client.ReceiveTimeout = 20000;
                    if (parts[0] != "POST" || h.ContainsKey("Origin") || !AgentHub.ReadBody(stream, head, early, path == "/phone/put" ? Environment.TickCount : started, Cap(path), out body)) { AgentHub.Reply(stream, 400, ""); return; }
                    var ans = Handle(parts[0], path, h, body);
                    if (ans.Status != 200) { AgentHub.Reply(stream, ans.Status, ""); return; }
                    string head2 = "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nX-Tepi-Mac: " + ans.Mac +
                        "\r\nContent-Length: " + Encoding.ASCII.GetByteCount(ans.Body) + "\r\nConnection: close\r\n\r\n";
                    var hb = Encoding.ASCII.GetBytes(head2 + ans.Body);
                    stream.Write(hb, 0, hb.Length);
                    stream.Flush();
                }
                catch (Exception ex) { Log.Write("phone serve: " + ex.Message); }
            }
        }

        static int Cap(string path) { return path == "/phone/put" ? 1024 * 1024 : path == "/phone/push" ? 256 * 1024 : 64 * 1024; }

        public sealed class Answer { public int Status; public string Mac, Body = ""; }

        // Shared by the LAN listener and the relay
        public Answer Handle(string method, string path, IDictionary<string, string> h, byte[] body)
        {
            if (method != "POST" || h.ContainsKey("Origin") || body == null || body.Length > Cap(path)) return new Answer { Status = 400 };
            string time, nonce, mac;
            h.TryGetValue("X-Tepi-Time", out time);
            h.TryGetValue("X-Tepi-Nonce", out nonce);
            h.TryGetValue("X-Tepi-Mac", out mac);
            long ms;
            if (!long.TryParse(time, out ms) || nonce == null || nonce.Length != 32 || mac == null) return new Answer { Status = 403 };
            long now = Fmt.UnixMs(DateTime.UtcNow);
            if (Math.Abs(now - ms) > 60000) return new Answer { Status = 403 };
            string text = Encoding.UTF8.GetString(body);
            string signed = "POST\n" + path + "\n" + time + "\n" + nonce + "\n" + text;

            byte[] k;
            bool pairing = path == "/phone/pair";
            lock (sync)
            {
                k = pairing ? (code != null && DateTime.UtcNow < codeUntilUtc ? codeKey : null) : key;
                if (k == null || !Same(mac, Mac(k, signed)))
                {
                    // Wrong code: five tries, then a new code is needed
                    if (pairing && k != null && ++misses >= 5) { code = null; codeKey = null; }
                    k = null;
                }
                else
                {
                    var cut = DateTime.UtcNow.AddMinutes(-2);
                    var old = new List<string>();
                    foreach (var kv in nonces) if (kv.Value < cut) old.Add(kv.Key);
                    foreach (var o in old) nonces.Remove(o);
                    if (nonces.ContainsKey(nonce)) k = null; else nonces[nonce] = DateTime.UtcNow;
                }
            }
            if (k == null) return new Answer { Status = 403 };
            Dictionary<string, object> req;
            try { req = Json.Parse(Open(k, text)) as Dictionary<string, object>; }
            catch (Exception) { return new Answer { Status = 400 }; }
            if (req == null) return new Answer { Status = 400 };
            SeenUtc = DateTime.UtcNow;

            string reply, relay = RelayBase;
            if (pairing)
            {
                lock (sync)
                {
                    key = k;
                    Device = Fmt.OneLine(Json.Str(req, "device"), 40);
                    code = null;
                    codeKey = null;
                }
                Secrets.Save(Secrets.Phone, Json.Encode(new Dictionary<string, object> { { "key", Convert.ToBase64String(k) }, { "device", Device } }));
                var p = Paired;
                if (p != null) p();
                var pr = new Dictionary<string, object> { { "ok", true }, { "pc", Environment.MachineName } };
                if (relay != null) pr["r"] = relay;
                reply = Json.Encode(pr);
            }
            else if (path == "/phone/events")
            {
                int since = (int)Json.Num(req, "since", -1);
                lock (sync)
                {
                    var until = DateTime.UtcNow.AddMilliseconds(PollMs);
                    while (version == since && DateTime.UtcNow < until && !stopped) Monitor.Wait(sync, 1000);
                    // o: no file offers here; r: relay base, so a phone paired on Wi-Fi learns it
                    reply = "{\"v\":" + version + ",\"s\":" + state + ",\"o\":[]" + (relay != null ? ",\"r\":" + Json.Encode(relay) : "") + "}";
                }
            }
            // Battery, clipboard, notifications: accepted and ignored
            else if (path == "/phone/push") reply = "{\"ok\":true}";
            // No file transfer
            else if (path == "/phone/put" || path == "/phone/get") reply = "{\"ok\":false}";
            else if (path == "/phone/decide")
            {
                // Protocol 5: the session's conversation, read from its transcript (nothing changes)
                var chat = Json.Obj(req, "chat");
                var cf = Chat;
                if (chat != null)
                {
                    int session = (int)Json.Num(chat, "session", 0);
                    var c = cf != null ? cf(session, (long)Math.Max(-1, Json.Num(chat, "after", -1))) : null;
                    if (c == null) c = new Dictionary<string, object> { { "session", session }, { "items", new List<object>() }, { "more", false } };
                    reply = Json.Encode(new Dictionary<string, object> { { "ok", true }, { "chat", c } });
                }
                else
                {
                    Decide(req);
                    reply = "{\"ok\":true}";
                }
            }
            else return new Answer { Status = 404 };

            string out64 = Seal(k, reply);
            return new Answer { Status = 200, Mac = Mac(k, "reply\n" + nonce + "\n" + out64), Body = out64 };
        }

        void Decide(Dictionary<string, object> req)
        {
            // Protocol 4: a command for a session, delivered at its next Stop; or cancel one
            var q = Json.Obj(req, "queue");
            if (q != null) { var f = Queued; if (f != null) f((int)Json.Num(q, "session", 0), Json.Str(q, "text")); return; }
            if (req.ContainsKey("queue_cancel")) { var f = QueueCancelled; if (f != null) f((int)Json.Num(req, "queue_cancel", 0)); return; }
            // Protocol 3: reply to a finished agent, or let it stop
            if (req.ContainsKey("done"))
            {
                var dr = DoneReplied;
                if (dr != null) dr((int)Json.Num(req, "done", 0), Json.True(req, "dismiss") ? null : Json.Str(req, "reply"));
                return;
            }
            // Protocol 2: question answers, plan approve/feedback, terminal
            if (req.ContainsKey("answers") || req.ContainsKey("approve") || req.ContainsKey("terminal"))
            {
                var rv = Replied;
                if (rv != null) rv((int)Json.Num(req, "id", 0), req);
                return;
            }
            string d = Json.Str(req, "decision");
            var ev = Decided;
            if ((d == "allow" || d == "deny" || d == "always") && ev != null) ev((int)Json.Num(req, "id", 0), d, Json.Str(req, "seen") == "all", Json.True(req, "similar"));
        }
    }
}
