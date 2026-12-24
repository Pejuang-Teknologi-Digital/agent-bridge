using System;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AgentBridge
{
    // Phone from anywhere: outbound WebSocket to a relay that forwards /phone/* requests.
    // Bodies stay sealed with the pairing key; the relay only carries them.
    class PhoneRelay
    {
        // No public relay: run your own (relay/README.md) and type its address
        public const string DefaultUrl = "";
        public const string Example = "https://relay.domainmu.com";
        const int MsgMax = 4 * 1024 * 1024;
        // Relay pings every 25 s; silence past this is a dead link
        const int QuietMs = 80000;

        public const string LinkHeader = "X-Tepi-Link", TeamHeader = "X-Relay-Team";

        readonly PhoneLink link;
        readonly string url, secret, team;
        public readonly string Id;
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
        readonly SemaphoreSlim slots = new SemaphoreSlim(8, 8);
        readonly AutoResetEvent nudge = new AutoResetEvent(false);
        volatile ClientWebSocket ws;
        volatile bool connected;
        int heardAt;
        volatile string lastError;

        // Fired on a background thread
        public event Action Changed;

        // team: X-Relay-Team on the /link upgrade; null or "" = none
        public PhoneRelay(PhoneLink link, string url, string secret, string team)
        {
            this.link = link;
            this.url = url.Trim().TrimEnd('/');
            this.secret = secret;
            this.team = (team ?? "").Trim();
            Id = LinkId(secret);
        }

        public bool Connected { get { return connected; } }

        public string LastError { get { return lastError; } }

        // The relay accepts team codes of 8-128 printable ASCII characters
        public static bool TeamOk(string t)
        {
            t = (t ?? "").Trim();
            if (t.Length < 8 || t.Length > 128) return false;
            foreach (char c in t) if (c < 0x21 || c > 0x7E) return false;
            return true;
        }

        // Headers sent on the upgrade (tests read them)
        public Dictionary<string, string> UpgradeHeaders()
        {
            var h = new Dictionary<string, string> { { LinkHeader, secret } };
            if (team.Length > 0) h[TeamHeader] = team;
            return h;
        }

        public string LinkUrl { get { return WsUrl(); } }

        // Network back, or the PC woke up: drop the old socket and dial at once
        public void Reconnect()
        {
            var s = ws;
            if (s != null) try { s.Abort(); } catch (Exception) { }
            nudge.Set();
        }

        // 32 random bytes, base64
        public static string NewSecret()
        {
            var b = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return Convert.ToBase64String(b);
        }

        // What the phone calls: base + "/phone/events"
        public string Base { get { return url + "/x/" + Id; } }

        // Relay checks sha256(secret) starts with the id: nobody else can claim it
        public static string LinkId(string secret)
        {
            using (var h = SHA256.Create())
            {
                var b = h.ComputeHash(Encoding.UTF8.GetBytes(secret));
                var sb = new StringBuilder(64);
                foreach (var x in b) sb.Append(x.ToString("x2"));
                return sb.ToString().Substring(0, 32);
            }
        }

        // https only, or http for this machine
        public static bool UrlOk(string u)
        {
            Uri x;
            if (!Uri.TryCreate((u ?? "").Trim(), UriKind.Absolute, out x) || x.Query.Length > 0) return false;
            return x.Scheme == Uri.UriSchemeHttps || (x.Scheme == Uri.UriSchemeHttp && (x.Host == "localhost" || x.Host == "127.0.0.1"));
        }

        string WsUrl()
        {
            string u = url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "wss://" + url.Substring(8) : "ws://" + url.Substring(7);
            return u + "/link?id=" + Id;
        }

        public void Start()
        {
            new Thread(Run) { IsBackground = true, Name = "phone relay" }.Start();
            new Thread(Watch) { IsBackground = true, Name = "phone relay watch" }.Start();
        }

        public void Stop()
        {
            try { stop.Cancel(); } catch (ObjectDisposedException) { }
            var s = ws;
            if (s != null) try { s.Abort(); } catch (Exception) { }
        }

        void SetState(bool on)
        {
            if (connected == on) return;
            connected = on;
            var ev = Changed;
            if (ev != null) try { ev(); } catch (Exception ex) { Log.Write("phone relay event: " + ex.Message); }
        }

        static string Why(Exception ex)
        {
            var ag = ex as AggregateException;
            if (ag != null) ex = ag.Flatten().InnerException ?? ex;
            while (ex.InnerException != null && ex is WebSocketException) ex = ex.InnerException;
            return ex.Message;
        }

        // Only the reason shown for a failed dial
        void Run()
        {
            int wait = 2;
            while (!stop.IsCancellationRequested)
            {
                var sock = new ClientWebSocket();
                foreach (var kv in UpgradeHeaders()) sock.Options.SetRequestHeader(kv.Key, kv.Value);
                sock.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
                try
                {
                    sock.ConnectAsync(new Uri(WsUrl()), stop.Token).Wait();
                    ws = sock;
                    heardAt = Environment.TickCount;
                    wait = 2;
                    lastError = null;
                    Log.Write("phone relay: tersambung ke " + new Uri(url).Host);
                    SetState(true);
                    Receive(sock);
                }
                catch (Exception ex)
                {
                    string why = Why(ex);
                    if (why.Contains("403")) why = Lang.T("relay menolak (403): cek kode tim");
                    // Same failure again: once in the log is enough
                    if (!stop.IsCancellationRequested && why != lastError) Log.Write("phone relay: " + why);
                    lastError = why;
                }
                finally
                {
                    ws = null;
                    try { sock.Abort(); sock.Dispose(); } catch (Exception) { }
                }
                SetState(false);
                // Backoff 2 -> 60 s; a nudge (network change, resume) dials at once
                int hit = WaitHandle.WaitAny(new[] { stop.Token.WaitHandle, nudge }, TimeSpan.FromSeconds(wait));
                if (hit == 0) break;
                wait = hit == 1 ? 2 : Math.Min(wait * 2, 60);
            }
        }

        // Dead link without a close frame: abort, Run reconnects
        void Watch()
        {
            while (!stop.Token.WaitHandle.WaitOne(10000))
            {
                var s = ws;
                if (s != null && connected && unchecked(Environment.TickCount - heardAt) > QuietMs)
                {
                    Log.Write("phone relay: sunyi, sambung ulang");
                    try { s.Abort(); } catch (Exception) { }
                }
            }
        }

        void Receive(ClientWebSocket sock)
        {
            var buf = new byte[64 * 1024];
            var msg = new MemoryStream();
            while (sock.State == WebSocketState.Open && !stop.IsCancellationRequested)
            {
                var r = sock.ReceiveAsync(new ArraySegment<byte>(buf), stop.Token).Result;
                if (r.MessageType == WebSocketMessageType.Close) return;
                msg.Write(buf, 0, r.Count);
                if (msg.Length > MsgMax) throw new InvalidDataException("pesan relay terlalu besar");
                if (!r.EndOfMessage) continue;
                heardAt = Environment.TickCount;
                string text = r.MessageType == WebSocketMessageType.Text ? Encoding.UTF8.GetString(msg.GetBuffer(), 0, (int)msg.Length) : null;
                msg.SetLength(0);
                if (text != null) Dispatch(sock, text);
            }
        }

        void Dispatch(ClientWebSocket sock, string text)
        {
            Dictionary<string, object> m;
            try { m = Json.Parse(text) as Dictionary<string, object>; }
            catch (Exception) { return; }
            if (m == null) return;
            string t = Json.Str(m, "t");
            if (t == "ping") { Send(sock, "{\"t\":\"pong\"}"); return; }
            if (t != "req") return;
            string rid = Json.Str(m, "rid");
            if (rid.Length == 0 || rid.Length > 32) return;
            if (!slots.Wait(0)) { Answer(sock, rid, new PhoneLink.Answer { Status = 503 }); return; }
            // Own thread: a long poll holds it up to 25 s
            Task.Factory.StartNew(() =>
            {
                try { Answer(sock, rid, Serve(m)); }
                finally { slots.Release(); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        PhoneLink.Answer Serve(Dictionary<string, object> m)
        {
            try
            {
                var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                object raw;
                var hs = m.TryGetValue("headers", out raw) ? raw as Dictionary<string, object> : null;
                if (hs != null)
                    foreach (var kv in hs)
                        if (kv.Value is string) h[kv.Key] = (string)kv.Value;
                byte[] body = Convert.FromBase64String(Json.Str(m, "bodyBase64"));
                return link.Handle(Json.Str(m, "method"), Json.Str(m, "path"), h, body);
            }
            catch (Exception ex)
            {
                Log.Write("phone relay serve: " + ex.Message);
                return new PhoneLink.Answer { Status = 400 };
            }
        }

        void Answer(ClientWebSocket sock, string rid, PhoneLink.Answer a)
        {
            var headers = new Dictionary<string, object> { { "content-type", "text/plain" } };
            if (a.Mac != null) headers["x-tepi-mac"] = a.Mac;
            Send(sock, Json.Encode(new Dictionary<string, object>
            {
                { "t", "res" }, { "rid", rid }, { "status", a.Status }, { "headers", headers },
                { "bodyBase64", Convert.ToBase64String(Encoding.ASCII.GetBytes(a.Body ?? "")) },
            }));
        }

        // One frame at a time on the socket
        void Send(ClientWebSocket sock, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            bool held = false;
            try
            {
                held = sendLock.Wait(30000, stop.Token);
                if (!held || sock.State != WebSocketState.Open) return;
                sock.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, stop.Token).Wait();
            }
            catch (Exception ex) { if (!stop.IsCancellationRequested) Log.Write("phone relay send: " + Why(ex)); }
            finally { if (held) sendLock.Release(); }
        }
    }
}
