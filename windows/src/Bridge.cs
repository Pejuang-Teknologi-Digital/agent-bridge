using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace AgentBridge
{
    // Hook hub, agent manager, phone link and relay wired together (no UI here)
    class Bridge
    {
        public readonly Config C = new Config();
        public readonly Manager M = new Manager();
        public AgentHub Hub;
        public PhoneLink Link;
        public PhoneRelay RelayClient;
        public bool First;
        // Relay or LAN state moved (any thread)
        public event Action Changed;

        public void Start()
        {
            First = C.Fresh || C.HookToken.Length == 0;
            if (C.HookToken.Length < 24)
            {
                var b = new byte[24];
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
                C.HookToken = PhoneLink.Hex(b);
            }
            if (C.HookPort <= 0) C.HookPort = AgentHub.FreePort();
            if (C.PhonePort <= 0) C.PhonePort = AgentHub.FreePort();
            // Team defaults baked into this build: kept like a typed team code
            if (Baked.Has && TeamCode.Length == 0 && !C.Has("teamSeeded")) { Secrets.Save(Secrets.Team, Baked.TeamCode); C.Set("teamSeeded", true); }
            C.Save();

            Link = new PhoneLink();
            M.Phone = Link;
            M.ReplyOn = () => C.ReplyOn;
            M.QueueOn = () => C.QueueOn;
            M.ChatOn = () => C.ChatOn;
            // Sessions from before a restart (and, if chosen, ones that started first), before the hub
            M.StorePath = System.IO.Path.Combine(Config.Dir, SessionStore.FileName);
            M.Profiles = HookSetup.Profiles;
            M.Restore(C.Discover && !Config.TestMode);
            Link.Decided = M.PhoneDecide;
            Link.Replied = M.PhoneReply;
            Link.DoneReplied = M.PhoneDone;
            Link.Queued = M.PhoneQueue;
            Link.QueueCancelled = M.QueueCancel;
            Link.Chat = M.Chat;
            Link.Paired = () => { M.Refresh(); Raise(); };

            Hub = new AgentHub(C.HookPort, C.HookToken, C.Wait) { HoldAsks = C.HoldAsks, ReplyOn = C.ReplyOn, ReplyWait = AgentReply.Wait(C.ReplyWait) };
            Hub.Received = M.OnHook;
            Hub.Expired = M.DropApproval;
            Hub.HoldEnded = M.HoldOver;
            Hub.TakeQueued = M.TakeQueued;
            Hub.TakeAllQueued = M.TakeAllQueued;
            Hub.Start();

            ApplyLan();
            ApplyRelay();
            M.Refresh();
            // Protocol 6 "agents": now, then every 2 minutes (links made by hand or by the Go build)
            agentTimer = new System.Threading.Timer(delegate { RefreshAgentsSoon(); }, null, 0, 120000);
            // Back on a network, or awake again: the relay dials at once
            NetworkChange.NetworkAddressChanged += delegate { Nudge(); };
            NetworkChange.NetworkAvailabilityChanged += delegate { Nudge(); };
            SystemEvents.PowerModeChanged += OnPower;
        }

        void OnPower(object sender, PowerModeChangedEventArgs e) { if (e.Mode == PowerModes.Resume) Nudge(); }

        void Nudge() { var r = RelayClient; if (r != null) r.Reconnect(); }

        System.Threading.Timer agentTimer;

        public void Stop()
        {
            if (agentTimer != null) agentTimer.Dispose();
            SystemEvents.PowerModeChanged -= OnPower;
            M.ReleaseAll();
            M.ReleaseApprovals();
            M.SaveNow();
            if (RelayClient != null) RelayClient.Stop();
            if (Link != null) Link.Stop();
            if (Hub != null) Hub.Stop();
        }

        void Raise() { var c = Changed; if (c != null) try { c(); } catch (Exception ex) { Log.Write("bridge changed: " + ex.Message); } }

        public string HubError { get { return Hub == null ? null : Hub.Error; } }

        // Relay

        public static string TeamCode { get { return (Secrets.Load(Secrets.Team) ?? "").Trim(); } }

        public bool RelayUsable { get { return C.RelayOn && PhoneRelay.UrlOk(C.RelayUrl); } }

        // LAN listener: chosen, or needed because there is no relay
        public bool LanWanted { get { return C.LanOn || !RelayUsable; } }

        public void ApplyLan()
        {
            if (LanWanted)
            {
                if (!Link.Listening && !Link.Listen(C.PhonePort))
                {
                    // Taken: another port; the phone must pair again
                    if (Link.Listen(0)) { C.PhonePort = Link.Port; C.Save(); }
                }
            }
            else Link.Unlisten();
            Raise();
        }

        public void ApplyRelay()
        {
            if (RelayClient != null) { RelayClient.Stop(); RelayClient = null; Link.RelayBase = null; }
            if (RelayUsable)
            {
                var r = new PhoneRelay(Link, C.RelayUrl, RelaySecret(), TeamCode);
                RelayClient = r;
                Link.RelayBase = r.Base;
                r.Changed += Raise;
                r.Start();
            }
            ApplyLan();
            M.Refresh();
        }

        // 32 random bytes, this laptop only (DPAPI); its hash is the relay id
        static string RelaySecret()
        {
            string s = Secrets.Load(Secrets.Relay);
            if (s != null && s.Length >= 32) return s;
            s = PhoneRelay.NewSecret();
            Secrets.Save(Secrets.Relay, s);
            return s;
        }

        // null = saved; else the reason
        public string SaveRelay(bool on, string url, string team)
        {
            url = (url ?? "").Trim().TrimEnd('/');
            team = (team ?? "").Trim();
            if (on && !PhoneRelay.UrlOk(url)) return Lang.T("Alamat relay harus https://");
            if (team.Length > 0 && !PhoneRelay.TeamOk(team)) return Lang.T("Kode tim 8-128 karakter, tanpa spasi");
            // Another relay or team by hand: the invite's team name no longer applies
            if (url != C.RelayUrl || team != TeamCode) C.TeamName = "";
            C.RelayOn = on;
            C.RelayUrl = url;
            if (team.Length == 0) Secrets.Delete(Secrets.Team); else Secrets.Save(Secrets.Team, team);
            C.Save();
            if (Link != null) ApplyRelay();
            return null;
        }

        // Team invite code (Invite.cs): relay address + team code in one paste.
        // null = joined; else the reason. Works before Start too (--join for scripted installs).
        public string JoinInvite(string text)
        {
            string err;
            var inv = Invite.Parse(text, out err);
            if (inv == null) return Lang.T(err);
            C.RelayOn = true;
            C.RelayUrl = inv.Relay;
            C.TeamName = inv.Name;
            // Relay-joined installs stay off the Wi-Fi (no firewall prompt) unless it was turned on by hand
            if (!C.LanChosen) C.LanOn = false;
            Secrets.Save(Secrets.Team, inv.Team);
            C.Save();
            if (Link != null) ApplyRelay();
            return null;
        }

        // The invite for this PC's relay and team code; null until both are set
        public string InviteCode()
        {
            return Invite.Encode(C.RelayUrl, TeamCode, C.TeamName);
        }

        // Before the first pairing: no relay yet, the wizard offers the invite step first
        public bool NeedsInvite { get { return !RelayUsable && (Link == null || !Link.IsPaired); } }

        public string RelayStatus
        {
            get
            {
                if (!C.RelayOn) return Lang.T("mati");
                if (!PhoneRelay.UrlOk(C.RelayUrl)) return Lang.T("alamat belum diisi");
                var r = RelayClient;
                if (r == null) return Lang.T("mati");
                if (r.Connected) return Lang.T("tersambung");
                return r.LastError != null ? Lang.T("menyambung ulang · ") + r.LastError : Lang.T("menyambung…");
            }
        }

        // Pairing

        public string NewPairLink(out string code)
        {
            code = Link.NewCode();
            return PhoneLink.PairLink(Link.Listening ? PhoneLink.Addresses() : null, Link.Port, code, Link.RelayBase);
        }

        // Agents

        // Warn: shown in Settings (Tepi's hooks in the same Claude profiles)
        public class AgentRow { public string Id, Label, Warn; public bool Present, Linked; }

        public List<AgentRow> Agents()
        {
            var list = new List<AgentRow>();
            bool claude = HookSetup.Profiles().Count > 0;
            string warn = null;
            try { if (claude && HookSetup.TepiPresent()) warn = Lang.T("Tepi juga memasang hook di Claude Code ini: izin bisa muncul dua kali. Pakai salah satu saja."); }
            catch (Exception ex) { Log.Write("tepi check: " + ex.Message); }
            list.Add(new AgentRow { Id = "claude", Label = "Claude Code", Present = claude, Linked = claude && HookSetup.Installed(C.HookPort, C.HookToken), Warn = warn });
            foreach (var id in AgentSetup.Ids)
            {
                bool present = false, linked = false;
                try { present = AgentSetup.Present(id); linked = AgentSetup.Installed(id); }
                catch (Exception ex) { Log.Write("agent check: " + ex.Message); }
                list.Add(new AgentRow { Id = id, Label = AgentSetup.Label(id), Present = present, Linked = linked });
            }
            return list;
        }

        // null = done; else the reason
        public string Connect(string id)
        {
            try { return id == "claude" ? HookSetup.Install(C.HookPort, C.HookToken) : AgentSetup.Install(id); }
            catch (Exception ex) { Log.Write("agent setup: " + ex); return Fmt.OneLine(ex.Message, 80); }
            finally { RefreshAgentsSoon(); }
        }

        public void Disconnect(string id)
        {
            try { if (id == "claude") HookSetup.Remove(); else AgentSetup.Remove(id); }
            catch (Exception ex) { Log.Write("agent remove: " + ex); }
            RefreshAgentsSoon();
        }

        // WSL distros with hooks (config "wsl", same list as the Go build)
        public void WslLinked(string distro, bool on)
        {
            var list = C.List("wsl");
            list.Remove(distro);
            if (on) list.Add(distro);
            C.Set("wsl", list.ToArray());
            C.Save();
            RefreshAgentsSoon();
        }

        // Protocol 6 "agents": present or linked agents, then WSL distros (never wsl.exe here)
        public List<AgentLink> AgentLinks()
        {
            var list = new List<AgentLink>();
            foreach (var a in Agents())
                if (a.Present || a.Linked) list.Add(new AgentLink { Kind = a.Id, Linked = a.Linked });
            foreach (var d in C.List("wsl"))
                if (AgentWsl.ValidName(d)) list.Add(new AgentLink { Kind = "wsl:" + d, Linked = true });
            return list;
        }

        int refreshWanted, refreshing;

        // Reads agent config files: off the caller's thread; a request during a run runs it again
        public void RefreshAgentsSoon()
        {
            System.Threading.Interlocked.Exchange(ref refreshWanted, 1);
            if (System.Threading.Interlocked.Exchange(ref refreshing, 1) == 1) return;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    while (System.Threading.Interlocked.Exchange(ref refreshWanted, 0) == 1) M.SetAgents(AgentLinks());
                }
                catch (Exception ex) { Log.Write("agents refresh: " + ex.Message); }
                finally
                {
                    System.Threading.Interlocked.Exchange(ref refreshing, 0);
                    if (System.Threading.Volatile.Read(ref refreshWanted) == 1) RefreshAgentsSoon();
                }
            });
        }

        // Every agent found on this PC; returns labels linked, errors in err
        public List<string> ConnectAll(out string err)
        {
            err = null;
            var done = new List<string>();
            foreach (var a in Agents())
            {
                if (!a.Present) continue;
                string e = a.Linked ? null : Connect(a.Id);
                if (e == null) done.Add(a.Label);
                else err = a.Label + ": " + e;
            }
            return done;
        }

        // Settings

        public void SetReply(bool on)
        {
            C.ReplyOn = on;
            C.Save();
            Hub.ReplyOn = on;
            if (!on) M.ReleaseAll();
            M.Refresh();
        }

        public void SetReplyWait(int seconds)
        {
            C.ReplyWait = AgentReply.Wait(seconds);
            C.Save();
            Hub.ReplyWait = AgentReply.Wait(seconds);
        }

        public void SetQueue(bool on)
        {
            C.QueueOn = on;
            C.Save();
            M.Refresh();
        }

        public void SetDiscover(bool on)
        {
            C.Discover = on;
            C.Save();
            if (on && !Config.TestMode) M.Discover(false);
        }

        public void SetChat(bool on)
        {
            C.ChatOn = on;
            C.Save();
            M.Refresh();
        }

        public void SetLan(bool on)
        {
            C.LanOn = on;
            C.LanChosen = true;
            C.Save();
            ApplyLan();
        }
    }
}
