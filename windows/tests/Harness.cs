// Agent Bridge (Windows) test harness: no window, temp homes only.
// Build and run: tests\run.cmd
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace AgentBridge
{
    static class Harness
    {
        static int pass, fail;
        static string root;

        static void Ok(bool cond, string what)
        {
            if (cond) { pass++; Console.WriteLine("  ok   " + what); }
            else { fail++; Console.WriteLine("  FAIL " + what); }
        }

        static void Eq(object want, object got, string what)
        {
            bool same = Equals(want, got);
            Ok(same, what + (same ? "" : "\n         want: " + want + "\n         got:  " + got));
        }

        static int Main()
        {
            root = Path.Combine(Path.GetTempPath(), "ab-harness-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(root);
            // Isolated settings dir and agent home: never the real %APPDATA%, ~/.claude, ~/.codex, ~/.gemini
            Environment.SetEnvironmentVariable("AGENT_BRIDGE_HOME", Path.Combine(root, "appdata"));
            Environment.SetEnvironmentVariable("AGENT_BRIDGE_USERHOME", Path.Combine(root, "home"));
            Environment.SetEnvironmentVariable("CODEX_HOME", null);
            Directory.CreateDirectory(Path.Combine(root, "home"));
            Console.WriteLine("temp: " + root);
            Ok(Config.TestMode && Config.Dir.StartsWith(root) && Config.Home.StartsWith(root), "isolated dirs");
            var steps = new Action[] { HookOutput, QueueAtStop, QueueMidTurn,WaitAndSent, ChatTranscript, PhoneWire, ClaudeCoexist, CommandCoexist, StatusParse, StatusChain, StatusLink, StatusState, RelayHeaders, PairLinks, RelayCli, BakedDefaults, InviteCodes, Persist, SettingsPages, IslandViews, ChatHarnessText };
            foreach (var s in steps)
            {
                Console.WriteLine(s.Method.Name);
                try { s(); }
                catch (Exception ex) { fail++; Console.WriteLine("  FAIL exception: " + ex); }
            }
            try { Directory.Delete(root, true); } catch (Exception) { }
            Console.WriteLine();
            Console.WriteLine(pass + " ok, " + fail + " failed");
            return fail == 0 ? 0 : 1;
        }

        // Settings window pages, offscreen (tests\PrefsSmoke.cs)
        static void SettingsPages() { PrefsSmoke.Run(Ok); }

        // Island views, offscreen (tests\IslandSmoke.cs)
        static void IslandViews() { IslandSmoke.Run(Ok); }

        // 1. Hook stdout JSON
        static void HookOutput()
        {
            var allow = new Approval { Event = "PermissionRequest" };
            allow.Answer("allow");
            Eq("{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionRequest\",\"decision\":{\"behavior\":\"allow\"}}}", AgentHub.Decision(allow), "permission allow");
            var deny = new Approval { Event = "PermissionRequest" };
            deny.Answer("deny");
            Eq("{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionRequest\",\"decision\":{\"behavior\":\"deny\",\"message\":\"Ditolak dari Agent Bridge.\"}}}", AgentHub.Decision(deny), "permission deny");
            var term = new Approval { Event = "PermissionRequest" };
            term.Answer(null);
            Eq("", AgentHub.Decision(term), "terminal = empty stdout");
            Eq("{\"decision\":\"block\",\"reason\":\"lanjut \\\"tes\\\"\\nbaris 2\"}", AgentReply.Output("lanjut \"tes\"\nbaris 2"), "stop block output");
            Eq("", AgentReply.Output(""), "stop without text = empty");

            // AskUserQuestion answered on the island
            var input = Json.Parse("{\"questions\":[{\"question\":\"Pakai DB apa?\",\"header\":\"DB\",\"multiSelect\":false,\"options\":[{\"label\":\"Postgres\",\"description\":\"\"},{\"label\":\"SQLite\",\"description\":\"\"}]}]}") as Dictionary<string, object>;
            var q = new Approval { Event = "PreToolUse" };
            AgentAsk.Prepare(q, "AskUserQuestion", input);
            q.Picked[0].Add(1);
            var answers = AgentAsk.Answers(q);
            Ok(answers != null && answers["Pakai DB apa?"] == "SQLite", "question answers");
            q.Answer("allow", answers);
            var o = Json.Parse(AgentHub.Decision(q)) as Dictionary<string, object>;
            var hso = Json.Obj(o, "hookSpecificOutput");
            Eq("PreToolUse", Json.Str(hso, "hookEventName"), "question output event");
            Ok(AgentHub.Decision(q).Contains("SQLite"), "question output carries the answer");

            // Plan approve
            var p = new Approval { Event = "PreToolUse" };
            AgentAsk.Prepare(p, "ExitPlanMode", Json.Parse("{\"plan\":\"# Rencana\\n1. tes\"}") as Dictionary<string, object>);
            Eq("plan", p.Kind, "plan kind");
            p.Answer("allow");
            Ok(Json.Parse(AgentHub.Decision(p)) != null, "plan output is JSON");
        }

        static string Post(int port, string token, string path, string body, out int status)
        {
            using (var c = new TcpClient())
            {
                c.Connect(IPAddress.Loopback, port);
                c.ReceiveTimeout = 15000;
                var s = c.GetStream();
                var bytes = Encoding.UTF8.GetBytes(body);
                var head = "POST " + path + " HTTP/1.1\r\nHost: 127.0.0.1\r\n" + (token != null ? "X-Bridge-Token: " + token + "\r\n" : "") +
                           "Content-Type: application/json\r\nContent-Length: " + bytes.Length + "\r\nConnection: close\r\n\r\n";
                var hb = Encoding.ASCII.GetBytes(head);
                s.Write(hb, 0, hb.Length);
                s.Write(bytes, 0, bytes.Length);
                var ms = new MemoryStream();
                var buf = new byte[4096];
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
                string all = Encoding.UTF8.GetString(ms.ToArray());
                status = int.Parse(all.Substring(9, 3));
                int at = all.IndexOf("\r\n\r\n");
                return at > 0 ? all.Substring(at + 4) : "";
            }
        }

        static string Ev(string name, string session, string extra = "")
        {
            return "{\"hook_event_name\":\"" + name + "\",\"session_id\":\"" + session + "\",\"cwd\":\"C:\\\\proj\\\\demo\"" + extra + "}";
        }

        // 2. Phone command queue delivered at the session's next Stop, through a real hook server
        // Phone commands mid-turn: a Claude PostToolUse takes them all (additionalContext), Stop is the fallback
        static void QueueMidTurn()
        {
            var m = new Manager();
            int port = AgentHub.FreePort();
            const string token = "tok-mid-0123456789abcdef012345";
            var hub = new AgentHub(port, token, 5) { Received = m.OnHook, Expired = m.DropApproval, HoldEnded = m.HoldOver, TakeQueued = m.TakeQueued, TakeAllQueued = m.TakeAllQueued };
            Ok(hub.Start(), "hub on 127.0.0.1:" + port);
            int st;
            try
            {
                string tool = ",\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"ls\"}";
                Post(port, token, "/hook", Ev("UserPromptSubmit", "m1"), out st);
                var s = m.Sessions.Find(x => x.Id == "m1");
                Eq("", Post(port, token, "/hook", Ev("PostToolUse", "m1", tool), out st), "post tool without queue: empty");
                Eq(200, st, "post tool 200");
                m.PhoneQueue(s.Handle, "cek juga README");
                m.PhoneQueue(s.Handle, "lalu jalankan tes");
                string got = Post(port, token, "/hook", Ev("PostToolUse", "m1", tool), out st);
                var hso = Json.Obj(Json.Parse(got), "hookSpecificOutput");
                Eq("PostToolUse", Json.Str(hso, "hookEventName"), "mid-turn: hookEventName");
                Eq(AgentReply.MidTurnLead + "cek juga README\n\nlalu jalankan tes", Json.Str(hso, "additionalContext"), "mid-turn: all queued commands, blank line apart");
                var sent = m.SentOf(s);
                Ok(m.QueueOf(s).Count == 0 && sent.Count == 2 && sent.TrueForAll(x => x.Sent), "mid-turn: items marked sent (listed as sent for the phone)");
                Eq("", Post(port, token, "/hook", Ev("PostToolUse", "m1", tool), out st), "next tool step: nothing left");
                Eq("", Post(port, token, "/hook", Ev("Stop", "m1"), out st), "stop after mid-turn delivery: not blocked again");
                // Fallback: queued with no tool step left, Stop still delivers
                m.PhoneQueue(s.Handle, "satu lagi");
                Eq("{\"decision\":\"block\",\"reason\":\"satu lagi\"}", Post(port, token, "/hook", Ev("Stop", "m1"), out st), "stop fallback still delivers");
                // Codex: PostToolUse untouched
                Post(port, token, "/hook/codex", Ev("UserPromptSubmit", "c9"), out st);
                Eq("", Post(port, token, "/hook/codex", Ev("PostToolUse", "c9", tool), out st), "codex post tool untouched");
            }
            finally { hub.Stop(); }
        }

        static void QueueAtStop()
        {
            var m = new Manager();
            int port = AgentHub.FreePort();
            const string token = "tok-0123456789abcdef0123456789";
            var hub = new AgentHub(port, token, 5) { Received = m.OnHook, Expired = m.DropApproval, HoldEnded = m.HoldOver, TakeQueued = m.TakeQueued };
            Ok(hub.Start(), "hub on 127.0.0.1:" + port);
            int st;
            try
            {
                Eq("", Post(port, token, "/hook", Ev("UserPromptSubmit", "s1"), out st), "prompt answered empty");
                Eq(200, st, "prompt 200");
                Post(port, "wrong", "/hook", Ev("Stop", "s1"), out st);
                Eq(403, st, "wrong token 403");
                Post(port, null, "/hook", Ev("Stop", "s1"), out st);
                Eq(403, st, "no token 403");

                var s1 = m.Sessions.Find(x => x.Id == "s1");
                Ok(s1 != null && s1.State == AgentState.Working && s1.TakesCommands, "session working");
                m.PhoneQueue(s1.Handle, "  jalankan tes\u200B  ");
                m.PhoneQueue(s1.Handle, "lalu commit");
                var q = m.QueueOf(s1);
                Eq(2, q.Count, "two queued");
                Eq("jalankan tes", q[0].Text, "text cleaned (trim, hidden chars)");
                var state = Json.Parse(m.StateJson()) as Dictionary<string, object>;
                Eq(6, (int)Json.Num(state, "pv", 0), "state pv 6");
                Ok(Json.True(state, "queueOn"), "state queueOn");
                var ss = Json.Arr(state, "sessions");
                var sq = Json.Arr(ss[0], "queue");
                Eq(2, sq.Length, "state sessions[].queue");
                Eq("jalankan tes", Json.Str(sq[0], "text"), "queue item text");
                Ok(Json.Num(sq[0], "id", 0) > 0 && Json.Num(sq[0], "at", 0) > 0, "queue item id/at");
                Ok(Json.True(ss[0], "commands"), "claude session takes commands");

                // Stop 1: first command, Claude continues
                string out1 = Post(port, token, "/hook", Ev("Stop", "s1", ",\"stop_hook_active\":false"), out st);
                Eq("{\"decision\":\"block\",\"reason\":\"jalankan tes\"}", out1, "stop 1 delivers first command");
                Eq(AgentState.Working, s1.State, "session back to working");
                Eq(Lang.T("Perintah dari HP"), s1.Activity, "activity: from phone");
                // Stop 2 (stop_hook_active): second command
                string out2 = Post(port, token, "/hook", Ev("Stop", "s1", ",\"stop_hook_active\":true"), out st);
                Eq("{\"decision\":\"block\",\"reason\":\"lalu commit\"}", out2, "stop 2 delivers second command");
                // Stop 3: queue empty, normal stop (no loop)
                Eq("", Post(port, token, "/hook", Ev("Stop", "s1", ",\"stop_hook_active\":true"), out st), "stop 3 empty: agent stops");
                Eq(AgentState.Done, s1.State, "session done");

                // Limits: 5 items, 4000 chars, 30 minutes
                for (int i = 0; i < 7; i++) m.PhoneQueue(s1.Handle, "cmd " + i);
                Eq(5, m.QueueOf(s1).Count, "max 5 queued");
                m.QueueCancel(m.QueueOf(s1)[0].Id);
                Eq(4, m.QueueOf(s1).Count, "queue_cancel removes");
                Eq("cmd 1", m.QueueOf(s1)[0].Text, "cancel took the right one");
                foreach (var x in m.QueueOf(s1)) x.AtUtc = DateTime.UtcNow.AddMinutes(-31);
                Eq(0, m.QueueOf(s1).Count, "expired after 30 min");
                Eq(null, m.TakeQueued("s1"), "nothing to deliver after expiry");
                m.PhoneQueue(s1.Handle, new string('x', 5000));
                Eq(4000, m.QueueOf(s1)[0].Text.Length, "text capped at 4000");
                m.PhoneQueue(s1.Handle, "   ");
                Eq(1, m.QueueOf(s1).Count, "blank text ignored");

                // Codex session: no Stop continuation, queue refused
                Post(port, token, "/hook/codex", Ev("UserPromptSubmit", "c1"), out st);
                var c1 = m.Sessions.Find(x => x.Id == "c1");
                Ok(c1 != null && !c1.TakesCommands, "codex session, commands=false");
                m.PhoneQueue(c1.Handle, "halo");
                Eq(0, m.QueueOf(c1).Count, "codex queue refused");
                // Unknown handle ignored
                m.PhoneQueue(999999, "halo");

                // Queue switched off: nothing taken
                bool on = true;
                m.QueueOn = () => on;
                m.PhoneQueue(s1.Handle, "nanti");
                on = false;
                Eq("", Post(port, token, "/hook", Ev("Stop", "s1"), out st), "queue off: stop not blocked");
                on = true;

                // SessionEnd clears the queue
                Post(port, token, "/hook", Ev("SessionEnd", "s1"), out st);
                Eq(0, m.QueueOf(s1).Count, "session end clears queue");

                // Permission card answered on the island
                Post(port, token, "/hook", Ev("UserPromptSubmit", "s2"), out st);
                string perm = null;
                var t = new Thread(() => { int s; perm = Post(port, token, "/hook", Ev("PermissionRequest", "s2", ",\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"npm test\"}"), out s); });
                t.Start();
                for (int i = 0; i < 100 && m.Approvals.Count == 0; i++) Thread.Sleep(30);
                Eq(1, m.Approvals.Count, "approval card shown");
                var a = m.Approvals[0];
                Eq("npm test", a.Key, "card key");
                Ok(a.Similar != null, "similar pattern offered");
                m.AllowSimilar(a.Id);
                t.Join(5000);
                Ok(perm != null && perm.Contains("\"behavior\":\"allow\""), "island allow reaches hook");
                // Same pattern within 10 minutes: allowed at once
                string again = Post(port, token, "/hook", Ev("PermissionRequest", "s2", ",\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"npm test -- --watch=false\"}"), out st);
                Ok(again.Contains("\"behavior\":\"allow\""), "similar 10 min auto-allows");
            }
            finally { hub.Stop(); }
        }

        class FakePhone : IPhoneSink
        {
            public void Publish(string state) { }
            public bool IsPaired { get { return true; } }
            public bool Online { get { return true; } }
        }

        static Dictionary<string, object> PhoneSession(Manager m, int handle)
        {
            var st = Json.Parse(m.StateJson()) as Dictionary<string, object>;
            return Array.Find(Json.Arr(st, "sessions"), x => (int)Json.Num(x, "id", 0) == handle) as Dictionary<string, object>;
        }

        // 2b. Protocol 5: sessions[].wait (held / idle / absent), queue items queued -> sent
        static void WaitAndSent()
        {
            var m = new Manager { Phone = new FakePhone(), ReplyOn = () => true };
            m.OnHook(H("UserPromptSubmit", "w1"));
            var s = m.Sessions.Find(x => x.Id == "w1");
            var ps = PhoneSession(m, s.Handle);
            Ok(ps != null && !ps.ContainsKey("wait"), "working: no wait");
            Ok(!ps.ContainsKey("waitUntil"), "working: no waitUntil");

            // Queued while working, handed over at Stop: listed as sent, never as waiting
            m.PhoneQueue(s.Handle, "jalankan tes");
            var q = Json.Arr(PhoneSession(m, s.Handle), "queue");
            Ok(q.Length == 1 && Json.Str(q[0], "state") == "queued" && !((Dictionary<string, object>)q[0]).ContainsKey("sentAt"), "queue item state queued, no sentAt");
            Eq("jalankan tes", m.TakeQueued("w1"), "taken at Stop");
            q = Json.Arr(PhoneSession(m, s.Handle), "queue");
            Ok(q.Length == 1 && Json.Str(q[0], "state") == "sent" && Json.Num(q[0], "sentAt", 0) > 0, "taken item listed as sent with sentAt");
            Eq(0, m.QueueOf(s).Count, "sent item not in the waiting queue");
            Eq(1, m.SentOf(s).Count, "sent item kept");
            Eq(null, m.TakeQueued("w1"), "sent item never delivered twice");
            m.QueueCancel((int)Json.Num(q[0], "id", 0));
            Eq(1, m.SentOf(s).Count, "cancel of a sent item: no-op");
            for (int i = 0; i < 7; i++) m.PhoneQueue(s.Handle, "cmd " + i);
            Eq(5, m.QueueOf(s).Count, "sent items do not count against max 5");
            foreach (var x in m.QueueOf(s)) m.QueueCancel(x.Id);
            m.SentOf(s)[0].SentUtc = DateTime.UtcNow.AddMinutes(-31);
            Eq(0, m.SentOf(s).Count, "sent item gone 30 min after sentAt");

            // Stop with nothing holding it: idle
            m.OnHook(H("Stop", "w1"));
            ps = PhoneSession(m, s.Handle);
            Eq("idle", Json.Str(ps, "wait"), "done, not held: wait idle");
            Ok(!ps.ContainsKey("waitUntil"), "idle: no waitUntil");

            // Long turn, Stop held for the phone: held + waitUntil
            m.OnHook(H("UserPromptSubmit", "w1"));
            s.TurnStartedUtc = DateTime.UtcNow.AddSeconds(-90);
            var hold = new StopHold { SessionId = "w1", UntilUtc = DateTime.UtcNow.AddMinutes(5) };
            var ev = H("Stop", "w1");
            ev.Hold = hold;
            m.OnHook(ev);
            ps = PhoneSession(m, s.Handle);
            Eq("held", Json.Str(ps, "wait"), "held Stop: wait held");
            Eq(Fmt.UnixMs(hold.UntilUtc), (long)Json.Num(ps, "waitUntil", 0), "waitUntil = hold end");
            // A command while held goes in at once, and shows as sent
            m.PhoneQueue(s.Handle, "lanjut");
            Eq("lanjut", hold.Reply, "held Stop takes the command");
            ps = PhoneSession(m, s.Handle);
            Ok(!ps.ContainsKey("wait"), "working again: no wait");
            q = Json.Arr(ps, "queue");
            Ok(q.Length == 1 && Json.Str(q[0], "state") == "sent" && Json.Str(q[0], "text") == "lanjut", "command into a held Stop listed as sent");
            m.HoldOver(hold);

            // Restored session: idle
            var r = new Manager();
            r.OnHook(H("SessionStart", "w2"));
            Eq("idle", Json.Str(PhoneSession(r, r.Sessions[0].Handle), "wait"), "ready: wait idle");
            // Waiting for a permission in the terminal: no wait
            r.OnHook(H("Notification", "w2", "claude", ",\"notification_type\":\"permission_prompt\""));
            Ok(!PhoneSession(r, r.Sessions[0].Handle).ContainsKey("wait"), "waiting for permission: no wait");

            // Island "keep planning": optional feedback goes back as the deny reason
            var pm = new Manager();
            string planInput = ",\"tool_name\":\"ExitPlanMode\",\"tool_input\":{\"plan\":\"# R\\n1. a\"}";
            var pev = H("PreToolUse", "pl1", "claude", planInput);
            var pa = new Approval { SessionId = "pl1", Event = "PreToolUse" };
            AgentAsk.Prepare(pa, "ExitPlanMode", Json.Obj(pev.Data, "tool_input"));
            pev.Approval = pa;
            pm.OnHook(pev);
            Eq(1, pm.Approvals.Count, "plan card shown");
            pm.PlanFeedback(pa.Id, "  tambah tes  ");
            Ok(pa.Decision == "deny" && pa.Feedback == "tambah tes" && pm.Approvals.Count == 0, "plan feedback: deny with reason");
            Ok(AgentHub.Decision(pa).Contains("tambah tes"), "plan feedback reaches the hook output");
        }

        // 2c'. Harness text in user lines (same lines as desktop chat_test.go harnessTranscript)
        static void ChatHarnessText()
        {
            var sb = new StringBuilder();
            sb.Append(JUser("<task-notification>\n<task-id>b7x2k</task-id>\n<status>completed</status>\n<summary>Agent \"Cek build\" completed</summary>\n<result>panjang sekali hasilnya</result>\n</task-notification>\nRead the output file to retrieve the result."));
            sb.Append(JUser("<task-notification><task-id>q1</task-id><status>failed</status><summary>" + new string('s', 100) + "</summary></task-notification>"));
            sb.Append(JUser("<system-reminder>\nWhatever you do, remember X.\n</system-reminder>"));
            sb.Append(JUser("<command-message>review</command-message>\n<command-name>/review</command-name>\n<command-args>123</command-args>"));
            sb.Append(JUser("<command-message>clear</command-message>\n<command-name>/clear</command-name>\n<command-args></command-args>"));
            sb.Append(JUser("<local-command-stdout>Set model to opus</local-command-stdout>"));
            sb.Append(JUser("Caveat: The messages below were generated by the user while running local commands. DO NOT respond to these messages.", ",\"isMeta\":true"));
            sb.Append(JUser("Caveat: The messages below were generated by the user while running local commands."));
            sb.Append(JUser("[Request interrupted by user]"));
            sb.Append(JUser("[Request interrupted by user for tool use]"));
            sb.Append("{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"t9\",\"content\":\"ok\"},{\"type\":\"text\",\"text\":\"ekor\"}]}}\n");
            sb.Append("{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"image\",\"source\":{\"type\":\"base64\",\"media_type\":\"image/png\",\"data\":\"AAAA\"}}]}}\n");
            sb.Append(JUser("[Image #12]"));
            sb.Append(JUser("[Image #12] perlu di format gak sih UI kaya gini?"));
            sb.Append(JUser("tolong cek ini<system-reminder>\nrahasia pengingat\n</system-reminder>\nterima kasih"));
            sb.Append(JUser("<bash-input>ls</bash-input>"));
            sb.Append(JUser("<user-prompt-submit-hook>x</user-prompt-submit-hook>"));
            sb.Append(JUser("<div>html asli</div>"));
            sb.Append(JUser("Stop hook feedback:\nbalasan HP<system-reminder>r</system-reminder>"));
            var items = AgentChat.Parse(new UTF8Encoding(false).GetBytes(sb.ToString()), 0);
            var got = new List<string>();
            foreach (var x in items) got.Add(x.Role + "|" + x.Text);
            var want = new[] {
                "tool|Tugas latar selesai: Agent \"Cek build\" completed",
                "tool|Tugas latar gagal: " + new string('s', 80) + "…",
                "user|/review 123",
                "user|perlu di format gak sih UI kaya gini?",
                "user|tolong cek ini\nterima kasih",
                "user|<div>html asli</div>",
                "phone|balasan HP" };
            Eq(string.Join("\n#\n", want), string.Join("\n#\n", got.ToArray()), "harness text: task notice, slash command, reminders, images, interruptions, caveats");
            Eq("[Images] a b", AgentChat.StripImages("[Images] a [Image: source: C:\\x.png] b"), "image placeholders stripped");
            Eq("a", AgentChat.StripReminders("a<system-reminder>b"), "unclosed reminder stripped to the end");
        }

        static string JUser(string text, string extra = "") { return "{\"type\":\"user\",\"timestamp\":\"2026-12-24T12:10:47.278Z\"" + extra + ",\"message\":{\"role\":\"user\",\"content\":" + Json.Encode(text) + "}}\n"; }

        static string JBlocks(string blocks, string extra = "") { return "{\"type\":\"assistant\",\"timestamp\":\"2026-12-24T12:10:48.000Z\"" + extra + ",\"message\":{\"role\":\"assistant\",\"content\":[" + blocks + "]}}\n"; }

        // 2c. Protocol 5: transcript as chat (fake jsonl), incremental, setting off, other agents
        static void ChatTranscript()
        {
            string file = Path.Combine(root, "chat-home", ".claude", "projects", "C--proj-chat", "c1.jsonl");
            string longText = new string('x', 5000);
            var sb = new StringBuilder();
            sb.Append(JUser("halo agen"));
            sb.Append(JBlocks("{\"type\":\"thinking\",\"thinking\":\"rahasia pikiran\",\"signature\":\"abc\"}"));
            sb.Append(JBlocks("{\"type\":\"text\",\"text\":\"Siap, saya cek.\"}"));
            sb.Append(JBlocks("{\"type\":\"tool_use\",\"id\":\"t1\",\"name\":\"Bash\",\"input\":{\"command\":\"git status && echo 0123456789012345678901234567890123456789012345678901234567890123456789 TOKEN=rahasia\"}}"));
            sb.Append("{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"t1\",\"content\":\"isi hasil\"}]}}\n");
            sb.Append("{bad json line\n");
            sb.Append("not json at all\n");
            sb.Append(JBlocks("{\"type\":\"text\",\"text\":" + Json.Encode(longText) + "}"));
            sb.Append(JUser("Stop hook feedback:\nlanjutkan dari HP", ",\"isMeta\":true,\"hookFeedback\":{\"event\":\"Stop\"}"));
            sb.Append(JUser("Stop hook feedback:\n[curl -s -m 630 http://127.0.0.1:1/hook]: perintah lama"));
            sb.Append(JUser("<command-name>/clear</command-name>"));
            sb.Append(JUser("info meta", ",\"isMeta\":true"));
            sb.Append(JBlocks("{\"type\":\"text\",\"text\":\"subagent\"}", ",\"isSidechain\":true"));
            sb.Append("{\"type\":\"system\",\"content\":\"sistem\"}\n");
            sb.Append(JBlocks("{\"type\":\"text\",\"text\":\"Dua blok\"},{\"type\":\"tool_use\",\"id\":\"t2\",\"name\":\"Read\",\"input\":{\"file_path\":\"C:\\\\proj\\\\chat\\\\app.cs\"}}"));
            Write(file, sb.ToString());

            bool more;
            var items = AgentChat.Read(file, -1, out more);
            var roles = new List<string>();
            foreach (var x in items) roles.Add(x.Role);
            Eq("user,assistant,tool,assistant,phone,phone,assistant,tool", string.Join(",", roles.ToArray()), "transcript roles (thinking, tool_result, meta, sidechain, system, malformed skipped)");
            Ok(!more, "whole small file: more false");
            if (items.Count == 8)
            {
                Eq("halo agen", items[0].Text, "user text");
                Eq("Siap, saya cek.", items[1].Text, "assistant text");
                Eq("Bash · " + "git status && echo 0123456789012345678901234567890123456789012345678901234567890123456789 TOKEN=rahasia".Substring(0, 60) + "…", items[2].Text, "Bash tool line: first 60 chars only, then …");
                Ok(items[2].Text.IndexOf("rahasia") < 0, "rest of the command not sent");
                Eq(4001, items[3].Text.Length, "long assistant text trimmed to 4000 + …");
                Eq("lanjutkan dari HP", items[4].Text, "Stop hook feedback = phone, prefix removed");
                Eq("perintah lama", items[5].Text, "old hook feedback format: command prefix removed");
                Eq("Read · app.cs", items[7].Text, "second block of a line: tool line");
                Ok(items[0].At == Fmt.UnixMs(new DateTime(2026, 12, 24, 12, 10, 47, 278, DateTimeKind.Utc)), "at from timestamp (ms)");
                bool rising = true;
                for (int i = 1; i < items.Count; i++) rising &= items[i].Seq > items[i - 1].Seq;
                Ok(rising && items[0].Seq == 0, "seq = byte offset (first line 0), rising");
                Ok(items[7].Seq == items[6].Seq + 1, "blocks of one line: consecutive seq");
            }
            string joined = "";
            foreach (var x in items) joined += x.Text + "\n";
            Ok(joined.IndexOf("rahasia pikiran") < 0 && joined.IndexOf("isi hasil") < 0 && joined.IndexOf("subagent") < 0 && joined.IndexOf("/clear") < 0 && joined.IndexOf("info meta") < 0, "thinking, tool results, sidechain, commands, meta not shown");

            // Incremental: nothing new after the last seq, then one appended line
            long last = items.Count > 0 ? items[items.Count - 1].Seq : 0;
            Eq(0, AgentChat.Read(file, last, out more).Count, "after last seq: nothing");
            // Same size and time: cached, same seq
            Eq(items.Count, AgentChat.Read(file, -1, out more).Count, "read again: same items");
            File.AppendAllText(file, JBlocks("{\"type\":\"text\",\"text\":\"Selesai.\"}"), new UTF8Encoding(false));
            var next = AgentChat.Read(file, last, out more);
            Ok(next.Count == 1 && next[0].Text == "Selesai." && next[0].Role == "assistant" && next[0].Seq > last, "appended line comes after `after`");
            // Line still being written (no newline): not yet
            File.AppendAllText(file, "{\"type\":\"user\",\"message\":{\"content\":\"setengah", new UTF8Encoding(false));
            Eq(1, AgentChat.Read(file, last, out more).Count, "partial last line skipped");

            // Big file: tail only, newest 40, more = true
            string big = Path.Combine(root, "chat-home", ".claude", "projects", "C--proj-chat", "big.jsonl");
            var bb = new StringBuilder();
            for (int i = 0; i < 400; i++) bb.Append(JUser("pesan " + i + " " + new string('y', 900)));
            Write(big, bb.ToString());
            var tail = AgentChat.Read(big, -1, out more);
            Eq(AgentChat.MaxItems, tail.Count, "max 40 items");
            Ok(more, "older items exist: more true");
            Ok(tail.Count > 0 && tail[tail.Count - 1].Text.StartsWith("pesan 399 "), "newest last");
            var after = AgentChat.Read(big, tail[tail.Count - 3].Seq, out more);
            Ok(after.Count == 2 && !more, "incremental on a big file: 2 newer, more false");

            // Through the manager: by handle, setting off, other agents
            var m = new Manager();
            m.OnHook(H("UserPromptSubmit", "c1", "claude", ",\"transcript_path\":" + Json.Encode(file)));
            m.OnHook(H("UserPromptSubmit", "x1", "codex"));
            int h = m.Sessions.Find(x => x.Id == "c1").Handle;
            var c = m.Chat(h, -1);
            Eq(9, Json.Arr(c, "items").Length, "manager chat: items from the session transcript");
            Ok(Json.Encode(c).Contains("\"role\":\"phone\""), "chat JSON has roles");
            Eq(h, (int)Json.Num(c, "session", 0), "chat session = handle");
            Ok(!c.ContainsKey("off"), "on: no off flag");
            Eq(0, Json.Arr(m.Chat(m.Sessions.Find(x => x.Id == "x1").Handle, -1), "items").Length, "codex session: no items");
            Eq(0, Json.Arr(m.Chat(987654, -1), "items").Length, "unknown handle: no items");
            m.ChatOn = () => false;
            c = m.Chat(h, -1);
            Ok(Json.Arr(c, "items").Length == 0 && Json.True(c, "off"), "setting off: no items, off true");
            m.ChatOn = () => true;
            // WSL/SSH style path not on this machine: no items, no error
            var w = new Manager();
            w.OnHook(H("UserPromptSubmit", "l1", "claude", ",\"transcript_path\":\"/home/dev/.claude/projects/x/l1.jsonl\""));
            Eq(0, Json.Arr(w.Chat(w.Sessions[0].Handle, -1), "items").Length, "unreadable (WSL/SSH) transcript: no items");
            Ok(!new Config().Has("chatOn") && new Config().ChatOn, "setting default on");
            // Shorter transcript (replaced): reset, from the start
            bool reset;
            var again = AgentChat.Read(file, 10000000, out more, out reset);
            Ok(reset && again.Count > 0, "after past the end: reset, items from the start");
            AgentChat.Read(file, last, out more, out reset);
            Ok(!reset, "normal after: no reset");
            Ok(!m.Chat(h, -1).ContainsKey("reset") && (bool)m.Chat(h, 99999999)["reset"], "manager chat: reset flag");
            // Few long lines: a first look reads 1 MB once
            string wide = Path.Combine(root, "chat-home", ".claude", "projects", "C--proj-chat", "wide.jsonl");
            var wb = new StringBuilder();
            for (int i = 0; i < 30; i++) wb.Append(JUser("panjang " + i, ",\"pad\":\"" + new string('z', 20000) + "\""));
            Write(wide, wb.ToString());
            var wl = AgentChat.Read(wide, -1, out more);
            Ok(wl.Count == 30 && wl[0].Text == "panjang 0", "few items in 256 KB: 1 MB read once (" + wl.Count + ")");
            // Top-level flags
            var st = Json.Parse(m.StateJson()) as Dictionary<string, object>;
            Ok(Json.True(st, "chatOn") && st.ContainsKey("replyOn") && !Json.True(st, "replyOn"), "state replyOn/chatOn");
        }

        // Phone side of /phone/*: pairing, sealed decide with queue/queue_cancel, harmless push/put/get
        static string Call(PhoneLink link, byte[] k, string path, string json, out int status)
        {
            string time = Fmt.UnixMs(DateTime.UtcNow).ToString(), nonce = Guid.NewGuid().ToString("N");
            string body = PhoneLink.Seal(k, json);
            var h = new Dictionary<string, string> { { "X-Tepi-Time", time }, { "X-Tepi-Nonce", nonce }, { "X-Tepi-Mac", PhoneLink.Mac(k, "POST\n" + path + "\n" + time + "\n" + nonce + "\n" + body) } };
            var ans = link.Handle("POST", path, h, Encoding.UTF8.GetBytes(body));
            status = ans.Status;
            if (ans.Status != 200) return null;
            Ok(ans.Mac == PhoneLink.Mac(k, "reply\n" + nonce + "\n" + ans.Body), path + " reply mac");
            return PhoneLink.Open(k, ans.Body);
        }

        static void PhoneWire()
        {
            var m = new Manager();
            var link = new PhoneLink { PollMs = 200 };
            m.Phone = link;
            link.Queued = m.PhoneQueue;
            link.QueueCancelled = m.QueueCancel;
            link.Decided = m.PhoneDecide;
            link.Chat = m.Chat;
            Ok(!link.Listening, "no LAN listener unless asked");
            string code = link.NewCode();
            int st;
            var bad = Call(link, PhoneLink.Derive("AAAA-BBBB-CCCC"), "/phone/pair", "{\"device\":\"x\"}", out st);
            Eq(403, st, "wrong code 403");
            var k = PhoneLink.Derive(code);
            var pr = Json.Parse(Call(link, k, "/phone/pair", "{\"device\":\"Tes HP\"}", out st)) as Dictionary<string, object>;
            Ok(pr != null && Json.True(pr, "ok"), "paired");
            Ok(link.IsPaired && File.Exists(Path.Combine(Config.Dir, "phone.key")), "phone.key saved (DPAPI)");
            Ok(!File.ReadAllText(Path.Combine(Config.Dir, "phone.key")).Contains("Tes HP"), "phone.key not plain text");

            var hev = new HookEvent { Name = "UserPromptSubmit", SessionId = "p1", Data = Json.Parse(Ev("UserPromptSubmit", "p1")) as Dictionary<string, object> };
            m.OnHook(hev);
            int handle = m.Sessions[0].Handle;
            Eq("{\"ok\":true}", Call(link, k, "/phone/decide", "{\"queue\":{\"session\":" + handle + ",\"text\":\"tes dari HP\"}}", out st), "decide queue ok");
            var ev = Json.Parse(Call(link, k, "/phone/events", "{\"since\":-1}", out st)) as Dictionary<string, object>;
            var ss = Json.Arr(Json.Obj(ev, "s"), "sessions");
            var q = Json.Arr(ss[0], "queue");
            Eq(1, q.Length, "events: queue item");
            Eq("tes dari HP", Json.Str(q[0], "text"), "events: queue text");
            Eq(0, Json.Arr(ev, "o").Length, "events: o = []");
            Ok(Json.Encode(ev).Contains("\"o\":[]"), "o is an empty array");
            Call(link, k, "/phone/decide", "{\"queue_cancel\":" + (int)Json.Num(q[0], "id", 0) + "}", out st);
            Eq(0, m.QueueOf(m.Sessions[0]).Count, "decide queue_cancel");
            // Protocol 5: chat answered in the sealed decide reply (no transcript here: no items)
            var cr = Json.Parse(Call(link, k, "/phone/decide", "{\"chat\":{\"session\":" + handle + ",\"after\":0}}", out st)) as Dictionary<string, object>;
            Ok(Json.True(cr, "ok") && Json.Obj(cr, "chat") != null && (int)Json.Num(Json.Obj(cr, "chat"), "session", 0) == handle, "decide chat: ok + chat object");
            Ok(Json.Arr(Json.Obj(cr, "chat"), "items").Length == 0 && !Json.True(Json.Obj(cr, "chat"), "more"), "decide chat: no transcript, no items");
            Eq("{\"ok\":true}", Call(link, k, "/phone/push", "{\"battery\":50}", out st), "push ok:true");
            Eq("{\"ok\":false}", Call(link, k, "/phone/put", "{\"name\":\"a.txt\"}", out st), "put ok:false");
            Eq("{\"ok\":false}", Call(link, k, "/phone/get", "{\"id\":1}", out st), "get ok:false");
            Call(link, k, "/phone/nope", "{}", out st);
            Eq(404, st, "unknown path 404");
            link.Forget();
            Ok(!link.IsPaired, "forget");
        }

        static void Write(string file, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, text, new UTF8Encoding(false));
        }

        static int Count(string text, string needle)
        {
            int n = 0;
            for (int i = text.IndexOf(needle); i >= 0; i = text.IndexOf(needle, i + needle.Length)) n++;
            return n;
        }

        // 3a. Claude Code settings.json next to Tepi and the Go build
        static void ClaudeCoexist()
        {
            string file = Path.Combine(Config.Home, ".claude", "settings.json");
            Write(file, @"{
  ""model"": ""opus"",
  ""hooks"": {
    ""PreToolUse"": [
      { ""hooks"": [ { ""type"": ""http"", ""url"": ""http://127.0.0.1:47821/hook"", ""headers"": { ""X-Tepi-Token"": ""tepi-secret"" }, ""timeout"": 130 } ] },
      { ""matcher"": ""Bash"", ""hooks"": [ { ""type"": ""command"", ""command"": ""echo mine"" } ] }
    ],
    ""Stop"": [
      { ""hooks"": [ { ""type"": ""command"", ""shell"": ""bash"", ""command"": ""curl -s -H 'X-Tepi-Token: tepi-secret' --data-binary @- http://127.0.0.1:47821/hook; exit 0"" } ] },
      { ""hooks"": [ { ""type"": ""command"", ""shell"": ""bash"", ""command"": ""curl -s -m 630 -H 'Expect:' -H 'X-Bridge-Token: go-old' -H 'Content-Type: application/json' --data-binary @- http://127.0.0.1:31111/hook; exit 0"", ""timeout"": 670 } ] }
    ],
    ""PermissionRequest"": [
      { ""hooks"": [ { ""type"": ""http"", ""url"": ""http://127.0.0.1:31111/hook"", ""headers"": { ""X-Bridge-Token"": ""go-old"" }, ""timeout"": 130 },
                     { ""type"": ""command"", ""command"": ""echo shared-group"" } ] }
    ]
  }
}");
            Write(Path.Combine(Config.Home, ".claude-kerja", "settings.json"), "{}");
            Eq(2, HookSetup.Profiles().Count, "two Claude profiles");
            Ok(HookSetup.HasAny(), "Go build entry counts as ours");
            const int port = 40123;
            const string token = "ab-token-xyz";
            Eq(null, HookSetup.Install(port, token), "install");
            string after = File.ReadAllText(file);
            Ok(HookSetup.Installed(port, token), "installed in every profile");
            Eq(2, Count(after, "X-Tepi-Token"), "Tepi entries untouched (2)");
            Ok(after.Contains("echo mine") && after.Contains("\"model\": \"opus\""), "user hook and settings kept");
            Ok(after.Contains("echo shared-group"), "other handler in a shared group kept");
            Ok(!after.Contains("go-old") && !after.Contains("31111"), "old Go entry replaced, not duplicated");
            Eq(HookSetup.Events.Length, Count(after, "X-Bridge-Token"), "one agent-bridge handler per event");
            Ok(after.Contains("curl -s -m 630 -H 'Expect:' -H 'X-Bridge-Token: ab-token-xyz' -H 'Content-Type: application/json' --data-binary @- http://127.0.0.1:40123/hook; exit 0"), "Stop command matches the Go build");
            Ok(File.Exists(file + HookSetup.BackupSuffix), "backup written");
            var parsed = HookSetup.Load(file);
            var stopH = Json.Obj(parsed, "hooks");
            var lastStop = Json.Arr(stopH, "Stop");
            var ours = Json.Arr(lastStop[lastStop.Length - 1], "hooks")[0];
            Eq(640, (int)Json.Num(ours, "timeout", 0), "Stop hook timeout 640 (Go: StopHookTimeout)");
            // Reinstall is idempotent
            HookSetup.Install(port, token);
            Eq(HookSetup.Events.Length, Count(File.ReadAllText(file), "X-Bridge-Token"), "reinstall idempotent");

            HookSetup.Remove();
            string gone = File.ReadAllText(file);
            Eq(0, Count(gone, "X-Bridge-Token"), "remove: ours gone");
            Eq(2, Count(gone, "X-Tepi-Token"), "remove: Tepi entries kept");
            Ok(gone.Contains("echo mine") && gone.Contains("echo shared-group"), "remove: user hooks kept");
            Ok(!HookSetup.HasAny(), "nothing of ours left");
        }

        // 3b. Command agents (Codex) next to Tepi's "--relay" and the Go build's "--ab-relay"
        static void CommandCoexist()
        {
            string file = Path.Combine(Config.Home, ".codex", "hooks.json");
            Write(file, @"{
  ""hooks"": {
    ""Stop"": [
      { ""hooks"": [ { ""type"": ""command"", ""command"": ""C:\\Tepi\\Tepi.exe --relay codex"", ""timeout"": 10 } ] },
      { ""hooks"": [ { ""type"": ""command"", ""command"": ""C:\\Go\\agent-bridge.exe --ab-relay codex"", ""timeout"": 10 } ] }
    ],
    ""PermissionRequest"": [
      { ""matcher"": ""*"", ""hooks"": [ { ""type"": ""command"", ""command"": ""C:\\Tepi\\Tepi.exe --relay codex --reply"", ""timeout"": 130 } ] }
    ]
  }
}");
            AgentSetup.ExeOverride = @"C:\Apps\AgentBridge\AgentBridge.exe";
            Ok(AgentSetup.Present("codex"), "codex present (fake home)");
            Ok(AgentSetup.HasAny("codex"), "Go build's --ab-relay counts as ours");
            Eq(null, AgentSetup.Install("codex"), "install codex");
            string after = File.ReadAllText(file);
            Ok(AgentSetup.Installed("codex"), "codex installed");
            Eq(2, Count(after, "--relay codex"), "Tepi --relay entries untouched");
            Ok(!after.Contains("agent-bridge.exe"), "Go entry replaced");
            Eq(AgentKinds.Find("codex").Hooks.Length, Count(after, "--ab-relay codex"), "one --ab-relay per event");
            Ok(after.Contains(@"C:\\Apps\\AgentBridge\\AgentBridge.exe --ab-relay codex --reply"), "PermissionRequest uses --reply");
            AgentSetup.Remove("codex");
            string gone = File.ReadAllText(file);
            Eq(0, Count(gone, "--ab-relay"), "remove: ours gone");
            Eq(2, Count(gone, "--relay codex"), "remove: Tepi kept");

            // Gemini: settings kept, handler name agent-bridge
            string gfile = Path.Combine(Config.Home, ".gemini", "settings.json");
            Write(gfile, "{\"theme\":\"dark\"}");
            Eq(null, AgentSetup.Install("gemini"), "install gemini");
            string g = File.ReadAllText(gfile);
            Ok(g.Contains("\"name\": \"agent-bridge\"") && g.Contains("cmd /c C:\\\\Apps\\\\AgentBridge\\\\AgentBridge.exe --ab-relay gemini --json"), "gemini handler like the Go build");
            AgentSetup.Remove("gemini");
            Ok(File.ReadAllText(gfile).Contains("\"theme\": \"dark\"") && !File.ReadAllText(gfile).Contains("ab-relay"), "gemini remove keeps settings");
            AgentSetup.ExeOverride = null;
        }

        // 4. Relay: X-Relay-Team (and X-Tepi-Link) on the /link upgrade; 403 shown as a team-code problem
        static void RelayHeaders()
        {
            Ok(!PhoneRelay.TeamOk("short7c") && PhoneRelay.TeamOk("eight8ch") && PhoneRelay.TeamOk(new string('a', 128)) && !PhoneRelay.TeamOk(new string('a', 129)) && !PhoneRelay.TeamOk("has space ok"), "team code 8-128, no spaces");
            Ok(PhoneRelay.UrlOk("https://relay.domainmu.com") && !PhoneRelay.UrlOk("http://relay.domainmu.com") && !PhoneRelay.UrlOk(""), "relay url https only");

            var srv = new TcpListener(IPAddress.Loopback, 0);
            srv.Start();
            int port = ((IPEndPoint)srv.LocalEndpoint).Port;
            string request = null;
            var t = new Thread(() =>
            {
                using (var c = srv.AcceptTcpClient())
                {
                    var s = c.GetStream();
                    var buf = new byte[8192];
                    var sb = new StringBuilder();
                    while (!sb.ToString().Contains("\r\n\r\n")) { int n = s.Read(buf, 0, buf.Length); if (n <= 0) break; sb.Append(Encoding.ASCII.GetString(buf, 0, n)); }
                    request = sb.ToString();
                    var r = Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    s.Write(r, 0, r.Length);
                }
            });
            t.Start();
            var link = new PhoneLink();
            string secret = PhoneRelay.NewSecret();
            var relay = new PhoneRelay(link, "http://127.0.0.1:" + port, secret, "tim-pejuang-01");
            relay.Start();
            t.Join(10000);
            for (int i = 0; i < 100 && relay.LastError == null; i++) Thread.Sleep(50);
            relay.Stop();
            srv.Stop();
            Ok(request != null, "relay dialled");
            if (request == null) return;
            string id = PhoneRelay.LinkId(secret);
            Ok(request.StartsWith("GET /link?id=" + id + " HTTP/1.1"), "GET /link?id=<32 hex>");
            Eq(32, id.Length, "link id 32 hex");
            Ok(request.Contains("\r\nX-Relay-Team: tim-pejuang-01\r\n"), "X-Relay-Team header sent");
            Ok(request.Contains("\r\nX-Tepi-Link: " + secret + "\r\n"), "X-Tepi-Link header sent");
            Ok(request.IndexOf("Upgrade: websocket", StringComparison.OrdinalIgnoreCase) >= 0, "websocket upgrade");
            Eq(Lang.T("relay menolak (403): cek kode tim"), relay.LastError, "403 explained");
            Ok(!relay.Connected, "not connected after 403");

            var none = new PhoneRelay(link, "https://relay.domainmu.com", secret, "");
            Ok(!none.UpgradeHeaders().ContainsKey(PhoneRelay.TeamHeader), "no team code: no header");
            Eq("wss://relay.domainmu.com/link?id=" + id, none.LinkUrl, "wss url");
            Eq("https://relay.domainmu.com/x/" + id, none.Base, "relay base for the phone");
        }

        // QR: agentbridge://, a= only with the LAN listener
        static void PairLinks()
        {
            string r = "https://relay.domainmu.com/x/0123456789abcdef0123456789abcdef";
            Eq("agentbridge://pair?c=ABCD-EFGH-JKMN&r=" + Uri.EscapeDataString(r), PhoneLink.PairLink(null, 0, "ABCD-EFGH-JKMN", r), "relay-only QR has no a=");
            Eq("agentbridge://pair?a=192.168.1.5:40000,10.0.0.2:40000&c=ABCD-EFGH-JKMN&r=" + Uri.EscapeDataString(r),
               PhoneLink.PairLink(new List<string> { "192.168.1.5", "10.0.0.2" }, 40000, "ABCD-EFGH-JKMN", r), "LAN + relay QR");
            Eq("agentbridge://pair?a=192.168.1.5:40000&c=ABCD-EFGH-JKMN", PhoneLink.PairLink(new List<string> { "192.168.1.5" }, 40000, "ABCD-EFGH-JKMN", null), "LAN-only QR");
            Ok(Qr.Encode(PhoneLink.PairLink(null, 0, "ABCD-EFGH-JKMN", r)) != null, "QR encodes");
        }

        // --ab-relay CLI: event name injection and posting with the token
        static void RelayCli()
        {
            Eq("{\"hook_event_name\":\"Stop\",\"a\":1}", Encoding.UTF8.GetString(Relay.WithEvent(Encoding.UTF8.GetBytes("{\"a\":1}"), "Stop")), "WithEvent");
            Eq("{\"hook_event_name\":\"Stop\"}", Encoding.UTF8.GetString(Relay.WithEvent(Encoding.UTF8.GetBytes("{}"), "Stop")), "WithEvent empty object");
            var m = new Manager();
            int port = AgentHub.FreePort();
            var hub = new AgentHub(port, "cli-token-1234567890", 5) { Received = m.OnHook, TakeQueued = m.TakeQueued };
            hub.Start();
            try
            {
                Eq("", Relay.Post(port, "cli-token-1234567890", "/hook/codex", Encoding.UTF8.GetBytes(Ev("UserPromptSubmit", "r1")), 3000), "relay post answered");
                Ok(m.Sessions.Exists(s => s.Id == "r1" && s.Agent == "codex"), "codex event arrived as /hook/codex");
                Eq("", Relay.Post(port, "bad", "/hook/codex", Encoding.UTF8.GetBytes(Ev("Stop", "r1")), 3000), "bad token: empty, no error");
                Eq("", Relay.Post(1, "x", "/hook", new byte[0], 500), "closed port: empty, no error");
            }
            finally { hub.Stop(); }
        }

        // Build-time defaults: empty locally (BuildDefaults.cs from build.cmd), config defaults follow
        static void BakedDefaults()
        {
            var c = new Config();
            Eq(Baked.Has, c.RelayOn, "relayOn default follows baked defaults");
            Eq(!Baked.Has, c.LanOn, "LAN default off only with baked defaults");
            Console.WriteLine("  info baked defaults present: " + Baked.Has);
            Ok(c.ReplyOn && c.ReplyWait == 600, "replyOn on by default (missing key), wait 600 s");
            c.ReplyOn = false;
            c.Save();
            Ok(!new Config().ReplyOn, "explicit replyOn false stays false");
            c.Set("replyOn", true);
            c.Save();
            c.HookPort = 1234;
            c.Set("someGoKey", "kept");
            c.Save();
            var again = new Config();
            Ok(again.HookPort == 1234 && again.Str("someGoKey", "") == "kept", "config.json round-trip keeps unknown keys");
            Secrets.Save(Secrets.Team, "tim-pejuang-01");
            Eq("tim-pejuang-01", Secrets.Load(Secrets.Team), "relay.team DPAPI round-trip");
            Ok(!File.ReadAllText(Path.Combine(Config.Dir, "relay.team")).Contains("pejuang"), "relay.team not plain text");
        }

        // Team invite code: ab1- + base64url(JSON), same bytes as the Go build (desktop/internal/config/invite_test.go)
        static void InviteCodes()
        {
            const string plain = "ab1-eyJyIjoiaHR0cHM6Ly9yZWxheS5leGFtcGxlLmNvbSIsInQiOiJ0aW0tcGVqdWFuZy0wMSJ9";
            const string named = "ab1-eyJyIjoiaHR0cHM6Ly9yZWxheS5leGFtcGxlLmNvbS9hYiIsInQiOiJ0aW0tcGVqdWFuZy0wMSIsIm4iOiJUaW0gSW50aSJ9";
            Eq(plain, Invite.Encode("https://relay.example.com/", " tim-pejuang-01 ", null), "encode: shared test vector");
            Eq(named, Invite.Encode("https://relay.example.com/ab", "tim-pejuang-01", "Tim Inti"), "encode with path and team name");
            string err;
            var d = Invite.Parse(named, out err);
            Ok(d != null && d.Relay == "https://relay.example.com/ab" && d.Team == "tim-pejuang-01" && d.Name == "Tim Inti" && err == null, "parse round trip");
            string odd = Invite.Encode("https://relay.example.com", "a\"b\\c{}:,=/+x", "Tim \"A\"");
            d = Invite.Parse(odd, out err);
            Ok(d != null && d.Team == "a\"b\\c{}:,=/+x" && d.Name == "Tim \"A\"", "round trip with JSON and base64 characters in the team code");
            d = Invite.Parse("Halo, ini kode tim kita:\r\n  " + plain + ".\r\nJangan disebar ya", out err);
            Ok(d != null && d.Team == "tim-pejuang-01", "found inside a pasted sentence");
            Ok(Invite.Parse("\n\t" + plain + "\r\n", out err) != null, "whitespace and new lines trimmed");
            Ok(Invite.Parse(plain + "==", out err) != null, "stray padding accepted");
            Ok(Invite.Parse("ab1-eyJyIjoiaHR0cDovL2xvY2FsaG9zdDo4Nzg3IiwidCI6InRpbS1wZWp1YW5nLTAxIn0", out err) != null, "http allowed for localhost only");
            var bad = new Dictionary<string, string>
            {
                { "", "Tempel kode undangan tim dulu." },
                { "   ", "Tempel kode undangan tim dulu." },
                { "ab2-eyJyIjoiaHR0cHM6Ly9yZWxheS5leGFtcGxlLmNvbSIsInQiOiJ0aW0tcGVqdWFuZy0wMSJ9", "Ini bukan kode undangan Agent Bridge (harus diawali ab1-)." },
                { "hello world", "Ini bukan kode undangan Agent Bridge (harus diawali ab1-)." },
                { "ab1-!!!!", "Ini bukan kode undangan Agent Bridge (harus diawali ab1-)." },
                { "ab1-abcde", "Kode undangan rusak atau terpotong. Salin ulang seluruh kodenya." },
                { "ab1-eyJyIjoiaHR0cHM6Ly9yZWxheS5leGFtcGxl", "Kode undangan rusak atau terpotong. Salin ulang seluruh kodenya." },
                { "ab1-WzEsMl0", "Kode undangan rusak atau terpotong. Salin ulang seluruh kodenya." },
                { "ab1-eyJyIjoiaHR0cDovL3JlbGF5LmV4YW1wbGUuY29tIiwidCI6InRpbS1wZWp1YW5nLTAxIn0", "Alamat relay di kode undangan tidak valid (harus https://)." },
                { "ab1-eyJyIjoiaHR0cHM6Ly9yZWxheS5leGFtcGxlLmNvbSIsInQiOiJzaG9ydCJ9", "Kode tim di kode undangan harus 8-128 karakter tanpa spasi." },
            };
            foreach (var kv in bad)
            {
                d = Invite.Parse(kv.Key, out err);
                Ok(d == null && err == kv.Value, "rejected: '" + kv.Key + "'" + (err == kv.Value ? "" : " (got " + err + ")"));
            }
            Ok(Invite.Encode("http://relay.example.com", "tim-pejuang-01", null) == null, "no code for a remote http relay");
            Ok(Invite.Encode("https://relay.example.com", "short", null) == null, "no code for a short team code");
            Ok(Invite.Encode("https://relay.example.com", "has space in it", null) == null, "no code for a team code with spaces");
            Ok(Invite.Encode("https://relay.example.com?x=1", "tim-pejuang-01", null) == null, "no code for a relay with a query");

            // Applying: its own temp home, then back
            string home = Environment.GetEnvironmentVariable("AGENT_BRIDGE_HOME");
            Environment.SetEnvironmentVariable("AGENT_BRIDGE_HOME", Path.Combine(root, "invite-home"));
            try
            {
                var br = new Bridge();
                Ok(br.InviteCode() == null, "no invite to share before relay and team code are set");
                Ok(br.NeedsInvite, "wizard offers the invite step without a relay");
                Ok(br.C.LanOn && !br.C.RelayOn, "plain build: Wi-Fi on, relay off");
                Ok(br.JoinInvite("ab1-abcde") != null && !br.C.RelayOn, "bad invite changes nothing");
                Eq(null, br.JoinInvite("kode: " + named), "join applies the invite");
                Ok(br.C.RelayOn && br.C.RelayUrl == "https://relay.example.com/ab" && Bridge.TeamCode == "tim-pejuang-01" && br.C.TeamName == "Tim Inti", "join sets relay, team code, name");
                Ok(!br.C.LanOn, "relay-joined install: Wi-Fi listener off (no firewall prompt)");
                Ok(!br.NeedsInvite, "no invite step once a relay is set");
                var again = new Config();
                Ok(again.RelayOn && again.RelayUrl == "https://relay.example.com/ab" && !again.LanOn, "join saved to config.json");
                Ok(!File.ReadAllText(Path.Combine(Config.Dir, "config.json")).Contains("tim-pejuang"), "team code not in config.json");
                Ok(!File.ReadAllText(Path.Combine(Config.Dir, "relay.team")).Contains("pejuang"), "team code stored with DPAPI");
                Eq(named, br.InviteCode(), "invite made from the saved settings");
                // Wi-Fi turned on by hand stays on through a later join
                br.C.LanOn = true; br.C.LanChosen = true; br.C.Save();
                Eq(null, br.JoinInvite(plain), "join again");
                Ok(br.C.LanOn && br.C.TeamName == "", "Wi-Fi chosen by hand kept; old team name dropped");
                Ok(br.SaveRelay(true, "https://other.example.com", "tim-lain-0001") == null && br.C.TeamName == "", "manual relay fields still work");
                Eq(Invite.Encode("https://other.example.com", "tim-lain-0001", null), br.InviteCode(), "invite follows the manual fields");
                // --join (scripted installs): only when the app is not running here
                bool running;
                System.Threading.Mutex m;
                running = System.Threading.Mutex.TryOpenExisting(App.MutexName, out m);
                if (m != null) m.Dispose();
                Eq(1, InviteCli.Run(new[] { "--join", "ab1-abcde" }), "--join with a bad code exits 1");
                if (running) Console.WriteLine("  info --join success path skipped: Agent Bridge runs on this PC");
                else
                {
                    Eq(0, InviteCli.Run(new[] { "--join", plain }), "--join exits 0");
                    Ok(new Config().RelayUrl == "https://relay.example.com", "--join saved the relay");
                }
            }
            finally { Environment.SetEnvironmentVariable("AGENT_BRIDGE_HOME", home); }
        }

        static HookEvent H(string name, string session, string agent = "claude", string extra = "")
        {
            return new HookEvent { Agent = agent, Name = name, SessionId = session, Data = Json.Parse(Ev(name, session, extra)) as Dictionary<string, object> };
        }

        static string TLine(string cwd, string sid) { return "{\"type\":\"assistant\",\"cwd\":" + Json.Encode(cwd) + ",\"sessionId\":\"" + sid + "\",\"message\":{\"content\":\"rahasia\"}}\n"; }

        // 9. sessions.json: persist, restore as idle, expiry, liveness, discovery (fake profile only)
        static void Persist()
        {
            string store = Path.Combine(Config.Dir, "sessions.json");
            string prof = Path.Combine(root, "persist-home", ".claude");
            string proj = Path.Combine(prof, "projects", "C--proj-demo");
            string t1 = Path.Combine(proj, "s1.jsonl");
            Write(t1, TLine(@"C:\proj\demo", "s1"));
            Func<List<string>> profiles = () => new List<string> { prof };

            var m1 = new Manager { StorePath = store, Profiles = profiles };
            m1.OnHook(H("UserPromptSubmit", "s1", "claude", ",\"transcript_path\":" + Json.Encode(t1)));
            m1.OnHook(H("PreToolUse", "s1", "claude", ",\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"git status\"}"));
            m1.OnHook(H("SessionStart", "s2"));
            m1.OnHook(H("SessionEnd", "s2"));
            m1.OnHook(H("UserPromptSubmit", "c1", "codex"));
            var s1 = m1.Sessions.Find(x => x.Id == "s1");
            m1.PhoneQueue(s1.Handle, "perintah rahasia");
            Ok(!File.Exists(store), "not written at once (debounced)");
            // Debounce is ~1 s; slow CI runners need more slack
            for (int i = 0; i < 50 && !File.Exists(store); i++) Thread.Sleep(200);
            Ok(File.Exists(store), "written ~1 s after the change");
            string text = File.ReadAllText(store);
            var root_ = Json.Parse(text) as Dictionary<string, object>;
            Eq(1, (int)Json.Num(root_, "v", 0), "format v1");
            var ids = new List<string>();
            foreach (var x in Json.Arr(root_, "sessions")) ids.Add(Json.Str(x, "id"));
            Ok(ids.Contains("s1") && ids.Contains("c1") && !ids.Contains("s2"), "live sessions stored, ended not: " + string.Join(",", ids.ToArray()));
            Ok(Json.Arr(root_, "ended").Length == 1 && Json.Str(Json.Arr(root_, "ended")[0], "id") == "s2", "ended tombstone");
            var r1 = Array.Find(Json.Arr(root_, "sessions"), x => Json.Str(x, "id") == "s1");
            Eq(t1, Json.Str(r1, "transcript"), "transcript path stored");
            Eq("demo", Json.Str(r1, "project"), "project stored");
            Eq(@"C:\proj\demo", Json.Str(r1, "cwd"), "cwd stored");
            Eq(s1.Handle, (int)Json.Num(r1, "handle", 0), "handle stored");
            Ok(Json.Num(r1, "last", 0) > 0 && Json.Num(r1, "started", 0) > 0, "times stored");
            Eq("Bash", Json.Str(r1, "activity"), "shell command not stored, tool name only");
            Ok(!text.Contains("git status"), "no command text in file");
            Ok(!text.Contains("perintah rahasia") && !text.Contains("hookToken") && !text.Contains("approval"), "no queue, token or approvals in file");
            m1.SaveNow();
            Eq(text, File.ReadAllText(store), "exit save: same snapshot");

            // Restart: restored as idle with the same handle
            var m2 = new Manager { StorePath = store, Profiles = profiles };
            m2.Restore(false);
            var r = m2.Sessions.Find(x => x.Id == "s1");
            Ok(r != null && r.Dormant && r.Idle && r.State == AgentState.Ready, "s1 restored idle");
            Ok(r != null && r.Handle == s1.Handle && r.Transcript == t1 && r.Project == "demo", "s1 keeps handle, transcript, project");
            Ok(m2.Sessions.Find(x => x.Id == "s2") == null, "ended not restored");
            Eq(0, m2.QueueOf(r).Count, "queue not restored");
            var st = Json.Parse(m2.StateJson()) as Dictionary<string, object>;
            var ps = Array.Find(Json.Arr(st, "sessions"), x => Json.Str(x, "project") == "demo");
            Eq("idle", Json.Str(ps, "state"), "phone state idle");
            Eq(Lang.T("diam — dikirim saat sesi dipakai lagi"), Json.Str(ps, "activity"), "phone activity hint");
            Ok(Json.True(ps, "commands"), "restored claude takes commands");
            // Command to a restored session: queued, taken at its next Stop
            m2.PhoneQueue(r.Handle, "lanjutkan");
            Eq(1, m2.QueueOf(r).Count, "queued for restored session");
            Eq("lanjutkan", m2.TakeQueued("s1"), "taken at next Stop");
            // New session gets a handle above restored ones
            m2.OnHook(H("SessionStart", "s3"));
            Ok(m2.Sessions.Find(x => x.Id == "s3").Handle > s1.Handle, "new handle above restored");
            // A hook makes it live again
            m2.OnHook(H("UserPromptSubmit", "s1"));
            Ok(!r.Dormant && r.State == AgentState.Working, "hook wakes restored session");

            // Liveness: transcript write bumps last seen, deletion drops
            var m3 = new Manager { StorePath = store, Profiles = profiles };
            m3.Restore(false);
            var d = m3.Sessions.Find(x => x.Id == "s1");
            d.LastUtc = DateTime.UtcNow.AddMinutes(-90);
            File.SetLastWriteTimeUtc(t1, DateTime.UtcNow.AddSeconds(-2));
            m3.Tick();
            Ok((DateTime.UtcNow - d.LastUtc).TotalSeconds < 30, "transcript write bumps last seen");
            File.Delete(t1);
            m3.Tick();
            Ok(m3.Sessions.Find(x => x.Id == "s1") == null, "transcript gone: dropped");
            // Expiry: idle over 2 h
            var c = m3.Sessions.Find(x => x.Id == "c1");
            Ok(c != null && c.Idle, "codex restored idle");
            c.LastUtc = DateTime.UtcNow.AddHours(-2.2);
            m3.Tick();
            Ok(m3.Sessions.Find(x => x.Id == "c1") == null, "idle over 2 h dropped");
            // Expiry on load
            File.WriteAllText(store, "{\"v\":1,\"sessions\":[{\"agent\":\"claude\",\"id\":\"old\",\"last\":" + SessionStore.Ms(DateTime.UtcNow.AddHours(-3)) + "},{\"agent\":\"claude\",\"id\":\"new\",\"last\":" + SessionStore.Ms(DateTime.UtcNow.AddMinutes(-30)) + "}],\"ended\":[{\"id\":\"s2\",\"at\":" + SessionStore.Ms(DateTime.UtcNow) + "}]}");
            var m4 = new Manager { StorePath = store, Profiles = profiles };
            m4.Restore(false);
            Ok(m4.Sessions.Find(x => x.Id == "old") == null && m4.Sessions.Find(x => x.Id == "new") != null, "older than 2 h not restored");

            // Discovery: fresh transcript found, ended and old ones not
            Write(Path.Combine(proj, "s9.jsonl"), TLine(@"C:\proj\found", "s9"));
            Write(Path.Combine(proj, "s2.jsonl"), TLine(@"C:\proj\demo", "s2"));
            string old = Path.Combine(proj, "s8.jsonl");
            Write(old, TLine(@"C:\proj\old", "s8"));
            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddMinutes(-40));
            m4.Discover(true);
            var f = m4.Sessions.Find(x => x.Id == "s9");
            Ok(f != null && f.Idle && f.Project == "found" && f.Cwd == @"C:\proj\found" && f.Agent == "claude", "fresh transcript found as idle");
            Ok(m4.Sessions.Find(x => x.Id == "s2") == null, "ended session not found again");
            Ok(m4.Sessions.Find(x => x.Id == "s8") == null, "transcript older than 30 min skipped");
            Ok(f != null && f.Activity.IndexOf("rahasia") < 0, "no transcript content kept");
            // No store path: nothing written
            var m5 = new Manager();
            m5.OnHook(H("SessionStart", "x1"));
            m5.SaveNow();
            Ok(true, "no store path: no-op");
        }

        // Protocol 6. Claude Code statusLine JSON (fake), with and without the optional parts
        const string StatusFull = "{\"hook_event_name\":\"Status\",\"session_id\":\"st1\",\"transcript_path\":\"C:\\\\Users\\\\x\\\\.claude-Kerja\\\\projects\\\\p\\\\st1.jsonl\",\"cwd\":\"C:\\\\proj\\\\demo\"," +
            "\"model\":{\"id\":\"claude-opus-4-7\",\"display_name\":\"Opus 4.7\"},\"cost\":{\"total_cost_usd\":0.123456,\"total_duration_ms\":45000}," +
            "\"context_window\":{\"total_input_tokens\":150000,\"context_window_size\":200000,\"used_percentage\":42.4,\"current_usage\":{\"input_tokens\":8000,\"output_tokens\":900,\"cache_creation_input_tokens\":1000,\"cache_read_input_tokens\":75000}}," +
            "\"rate_limits\":{\"five_hour\":{\"used_percentage\":31.6,\"resets_at\":1893456000},\"seven_day\":{\"used_percentage\":12,\"resets_at\":1893900000},\"spend_limit\":{\"used_percentage\":5,\"resets_at\":1893900000}}}";

        static Dictionary<string, object> Lite(string json) { return LiteJson.Parse(json) as Dictionary<string, object>; }

        static void StatusParse()
        {
            var u = StatusLine.Usage(Lite(StatusFull));
            Eq("{\"hook_event_name\":\"Usage\",\"session_id\":\"st1\",\"model\":\"Opus 4.7\",\"ctx\":{\"used\":84000,\"size\":200000,\"pct\":42},\"cost\":0.1235," +
               "\"five_hour\":{\"pct\":32,\"resetsAt\":1893456000000},\"seven_day\":{\"pct\":12,\"resetsAt\":1893900000000}}", LiteJson.Encode(u), "full status line: model, ctx (input + cache), cost, two windows");
            Eq("Opus 4.7 \u00B7 ctx 42% \u00B7 5j 32% \u00B7 7h 12%", StatusLine.Line(Lite(StatusFull)), "own line");
            Eq(".claude-kerja", StatusLine.ConfigName(Lite(StatusFull)), "profile from transcript path (lower case)");
            Eq(".claude", StatusLine.ConfigName(Lite("{\"session_id\":\"x\"}")), "no transcript: .claude");
            // current_usage null before the first reply: no ctx unless a percentage is given
            Eq("{\"hook_event_name\":\"Usage\",\"session_id\":\"st2\",\"model\":\"Sonnet\"}",
               LiteJson.Encode(StatusLine.Usage(Lite("{\"session_id\":\"st2\",\"model\":{\"display_name\":\"Sonnet\"},\"context_window\":{\"context_window_size\":200000,\"current_usage\":null}}"))), "current_usage null: no ctx");
            Eq("{\"hook_event_name\":\"Usage\",\"session_id\":\"st3\",\"ctx\":{\"used\":50000,\"size\":200000,\"pct\":25}}",
               LiteJson.Encode(StatusLine.Usage(Lite("{\"session_id\":\"st3\",\"context_window\":{\"context_window_size\":200000,\"used_percentage\":25}}"))), "percentage only: used from size");
            Eq("{\"hook_event_name\":\"Usage\",\"session_id\":\"st4\",\"ctx\":{\"used\":30000,\"pct\":15}}".Replace("\"pct\":15", "\"pct\":15"),
               LiteJson.Encode(StatusLine.Usage(Lite("{\"session_id\":\"st4\",\"context_window\":{\"used_percentage\":15,\"current_usage\":{\"input_tokens\":30000}}}"))), "no window size: used and pct only");
            Eq("{\"hook_event_name\":\"Usage\",\"five_hour\":{\"pct\":80}}",
               LiteJson.Encode(StatusLine.Usage(Lite("{\"rate_limits\":{\"five_hour\":{\"used_percentage\":80}}}"))), "quota only, no reset time");
            Ok(StatusLine.Usage(Lite("{\"model\":{\"display_name\":\"Opus\"}}")) == null, "no session and no quota: nothing sent");
            Ok(StatusLine.Usage(null) == null && StatusLine.Line(null) == "", "garbage input: nothing, empty line");
            Eq("Opus", StatusLine.Line(Lite("{\"model\":{\"display_name\":\"Opus\"},\"rate_limits\":{}}")), "own line: model only");
            var outp = new MemoryStream();
            StatusLine.Run(new MemoryStream(Encoding.UTF8.GetBytes("not json {")), outp);
            Eq(0, (int)outp.Length, "garbage stdin: prints nothing, exits");
        }

        // statusLine run: usage to a hook server (token), the old status line chained with the same stdin
        static void StatusChain()
        {
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", null);
            Environment.SetEnvironmentVariable(StatusLine.ChainEnv, null);
            var m = new Manager();
            int port = AgentHub.FreePort();
            const string token = "status-token-0123456789abcdef";
            var hub = new AgentHub(port, token, 5) { Received = m.OnHook, TakeQueued = m.TakeQueued };
            Ok(hub.Start(), "hub for the status line");
            var c = new Config();
            int oldPort = c.HookPort;
            string oldToken = c.HookToken;
            c.HookPort = port;
            c.HookToken = token;
            c.Save();
            string store = Path.Combine(Config.Dir, "statusline.json");
            // The app's mutex says "running" (the real app may hold it too: then this only opens it)
            using (var running = new Mutex(false, App.MutexName))
            {
                try
                {
                    File.WriteAllText(store, "{\n  \".claude-kerja\": {\n    \"had\": true,\n    \"value\": {\n      \"type\": \"command\",\n      \"command\": \"echo chained-line\"\n    }\n  }\n}\n", new UTF8Encoding(false));
                    Eq("echo chained-line", StatusSetup.Previous(".claude-kerja"), "previous status line from the store");
                    var outp = new MemoryStream();
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    StatusLine.Run(new MemoryStream(Encoding.UTF8.GetBytes(StatusFull)), outp);
                    string text = Encoding.UTF8.GetString(outp.ToArray());
                    Ok(text.Contains("chained-line"), "chained output printed (" + Fmt.OneLine(text, 40) + ", " + sw.ElapsedMilliseconds + " ms)");
                    for (int i = 0; i < 40 && m.UsageOf("st1") == null; i++) Thread.Sleep(25);
                    var u = m.UsageOf("st1");
                    Ok(u != null && u.Model == "Opus 4.7" && u.Pct == 42 && u.Used == 84000 && u.Size == 200000, "usage posted with the bridge token");
                    Ok(m.Quota != null && m.Quota.FiveHour.Pct == 32 && m.Quota.SevenDay.Pct == 12, "quota posted");
                    Ok(!m.Sessions.Exists(s => s.Id == "st1"), "usage never makes a session");
                    // A chained child never chains again
                    Environment.SetEnvironmentVariable(StatusLine.ChainEnv, "1");
                    outp = new MemoryStream();
                    StatusLine.Run(new MemoryStream(Encoding.UTF8.GetBytes(StatusFull)), outp);
                    Environment.SetEnvironmentVariable(StatusLine.ChainEnv, null);
                    Eq("Opus 4.7 \u00B7 ctx 42% \u00B7 5j 32% \u00B7 7h 12%", Encoding.UTF8.GetString(outp.ToArray()), "inside a chain: own line, no second chain");
                    // Previous command prints nothing: own line
                    File.WriteAllText(store, "{\".claude-kerja\":{\"had\":true,\"value\":{\"type\":\"command\",\"command\":\"exit 0\"}}}", new UTF8Encoding(false));
                    outp = new MemoryStream();
                    StatusLine.Run(new MemoryStream(Encoding.UTF8.GetBytes(StatusFull)), outp);
                    Eq("Opus 4.7 \u00B7 ctx 42% \u00B7 5j 32% \u00B7 7h 12%", Encoding.UTF8.GetString(outp.ToArray()), "empty chained output: own line");
                    // Our own command stored as "previous" is never run (no loop)
                    File.WriteAllText(store, "{\".claude-kerja\":{\"had\":true,\"value\":{\"type\":\"command\",\"command\":\"\\\"C:/x/AgentBridge.exe\\\" --ab-statusline\"}}}", new UTF8Encoding(false));
                    Eq(null, StatusSetup.Previous(".claude-kerja"), "ours is never chained");
                    // Wrong token: nothing recorded, still prints
                    c.HookToken = "wrong-token-0000000000000";
                    c.Save();
                    outp = new MemoryStream();
                    StatusLine.Run(new MemoryStream(Encoding.UTF8.GetBytes(StatusFull.Replace("st1", "st9"))), outp);
                    Thread.Sleep(300);
                    Ok(m.UsageOf("st9") == null && outp.Length > 0, "wrong token: refused, line still printed");
                }
                finally
                {
                    hub.Stop();
                    if (File.Exists(store)) File.Delete(store);
                    c.HookPort = oldPort;
                    c.HookToken = oldToken;
                    c.Save();
                }
            }
            // App not running (closed port): prints at once
            var sw2 = System.Diagnostics.Stopwatch.StartNew();
            var o2 = new MemoryStream();
            StatusLine.Run(new MemoryStream(Encoding.UTF8.GetBytes(StatusFull)), o2);
            Ok(o2.Length > 0 && sw2.ElapsedMilliseconds < 1500, "app down: own line, " + sw2.ElapsedMilliseconds + " ms");
        }

        // Hubungkan / Lepas: the old statusLine kept, chained, and put back byte for byte (temp home)
        static void StatusLink()
        {
            string keepExe = AgentSetup.ExeOverride;
            AgentSetup.ExeOverride = @"C:\Apps\Agent Bridge\AgentBridge.exe";
            string home = Config.Home;
            string a = Path.Combine(home, ".claude", "settings.json"), b = Path.Combine(home, ".claude-kerja", "settings.json"), t = Path.Combine(home, ".claude-tepi", "settings.json");
            string ta = "{\n  \"model\": \"opus\",\n  \"statusLine\": {\n    \"type\": \"command\",\n    \"command\": \"ccline --x\",\n    \"padding\": 2,\n    \"refreshInterval\": 5\n  },\n  \"theme\": \"dark\"\n}\n";
            string tb = "{\n  \"model\": \"sonnet\"\n}\n";
            string tt = "{\n  \"statusLine\": {\n    \"type\": \"command\",\n    \"command\": \"\\\"C:/Tepi/Tepi.exe\\\" --statusline\"\n  },\n  \"hooks\": {\n    \"Stop\": [\n      {\n        \"hooks\": [\n          {\n            \"type\": \"http\",\n            \"url\": \"http://127.0.0.1:47821/hook\",\n            \"headers\": {\n              \"X-Tepi-Token\": \"tepi-secret\"\n            }\n          }\n        ]\n      }\n    ]\n  }\n}\n";
            Write(a, ta);
            Write(b, tb);
            Write(t, tt);
            foreach (var f in new[] { a, b, t }) if (File.Exists(f + HookSetup.BackupSuffix)) File.Delete(f + HookSetup.BackupSuffix);
            const int port = 40124;
            const string token = "ab-token-status-123";
            Eq(3, HookSetup.Profiles().Count, "three Claude profiles");
            Ok(HookSetup.TepiPresent(), "Tepi hooks found (warning shown)");
            Eq(null, HookSetup.Install(port, token), "link Claude Code");
            Ok(HookSetup.Installed(port, token), "linked: hooks and status line in every profile");
            string want = "\"C:/Apps/Agent Bridge/AgentBridge.exe\" --ab-statusline";
            var ra = HookSetup.Load(a);
            var line = Json.Obj(ra, "statusLine");
            Eq(want, Json.Str(line, "command"), "our status line command (forward slashes, quoted)");
            Eq(2, (int)Json.Num(line, "padding", 0), "padding kept from the old line");
            Eq(5, (int)Json.Num(line, "refreshInterval", 0), "refreshInterval kept from the old line");
            Eq(want, Json.Str(Json.Obj(HookSetup.Load(b), "statusLine"), "command"), "profile without a status line gets ours");
            Eq("ccline --x", StatusSetup.Previous(".claude"), "old line stored for chaining");
            Eq(null, StatusSetup.Previous(".claude-kerja"), "nothing before: nothing chained");
            Eq("\"C:/Tepi/Tepi.exe\" --statusline", StatusSetup.Previous(".claude-tepi"), "Tepi's status line stored and chained, not taken for ours");
            Ok(StatusSetup.StoredTepi() && HookSetup.TepiPresent(), "Tepi still detected after the link");
            Eq(1, Count(File.ReadAllText(t), "X-Tepi-Token"), "Tepi hook untouched");
            // Relink (new port): the stored old line is not replaced by ours
            Eq(null, HookSetup.Install(port + 1, token), "relink");
            Eq("ccline --x", StatusSetup.Previous(".claude"), "relink keeps the original line");
            Ok(!HookSetup.Installed(port, token) && HookSetup.Installed(port + 1, token), "installed follows the port");
            // Someone removed our line by hand: not linked any more
            var rb = HookSetup.Load(b);
            rb.Remove("statusLine");
            HookSetup.Save(b, rb);
            Ok(!HookSetup.Installed(port + 1, token), "status line missing: not linked");
            HookSetup.Install(port + 1, token);
            HookSetup.Remove();
            Eq(ta, File.ReadAllText(a), "unlink: .claude restored byte for byte");
            Eq(tb, File.ReadAllText(b), "unlink: profile that had none has none again");
            Eq(tt, File.ReadAllText(t), "unlink: Tepi's line and hooks restored byte for byte");
            Ok(!File.Exists(Path.Combine(Config.Dir, "statusline.json")), "store emptied and removed");
            // $ in the path would expand in bash: refused before anything changes
            AgentSetup.ExeOverride = @"C:\Apps\$x\AgentBridge.exe";
            Ok(HookSetup.Install(port, token) != null && File.ReadAllText(a) == ta, "path with $ refused, settings untouched");
            AgentSetup.ExeOverride = keepExe;
            foreach (var f in new[] { b, t }) { File.Delete(f); Directory.Delete(Path.GetDirectoryName(f), true); }
        }

        // Phone state pv 6: sessions[].model/ctx/cost, quota, agents; no publish for the same numbers
        class CountPhone : IPhoneSink
        {
            public int N;
            public string Last = "";
            public void Publish(string state) { N++; Last = state; }
            public bool IsPaired { get { return true; } }
            public bool Online { get { return true; } }
        }

        static void StatusState()
        {
            var phone = new CountPhone();
            var m = new Manager { Phone = phone };
            m.OnHook(H("UserPromptSubmit", "u1"));
            long soon = Fmt.UnixMs(DateTime.UtcNow.AddHours(2)), past = Fmt.UnixMs(DateTime.UtcNow.AddMinutes(-5));
            Func<string, HookEvent> usage = json => new HookEvent { Agent = "claude", Name = "Usage", SessionId = Json.Str(Json.Parse(json), "session_id"), Data = Json.Parse(json) as Dictionary<string, object> };
            string body = "{\"hook_event_name\":\"Usage\",\"session_id\":\"u1\",\"model\":\"Opus 4.7\",\"ctx\":{\"used\":84000,\"size\":200000,\"pct\":42},\"cost\":0.12,\"five_hour\":{\"pct\":31,\"resetsAt\":" + soon + "},\"seven_day\":{\"pct\":12,\"resetsAt\":" + past + "}}";
            int before = phone.N;
            m.OnHook(usage(body));
            Ok(phone.N == before + 1, "usage published once");
            m.OnHook(usage(body));
            Eq(before + 1, phone.N, "same numbers again: no publish");
            var st = Json.Parse(m.StateJson()) as Dictionary<string, object>;
            Eq(6, (int)Json.Num(st, "pv", 0), "pv 6");
            var s = Array.Find(Json.Arr(st, "sessions"), x => Json.Str(x, "project") == "demo");
            Eq("Opus 4.7", Json.Str(s, "model"), "sessions[].model");
            var ctx = Json.Obj(s, "ctx");
            Ok(Json.Num(ctx, "used", 0) == 84000 && Json.Num(ctx, "size", 0) == 200000 && Json.Num(ctx, "pct", 0) == 42, "sessions[].ctx used/size/pct");
            Eq(0.12, Json.Num(s, "cost", 0), "sessions[].cost");
            var q = Json.Obj(st, "quota");
            Ok(Json.Num(Json.Obj(q, "five_hour"), "pct", 0) == 31 && (long)Json.Num(Json.Obj(q, "five_hour"), "resetsAt", 0) == soon, "quota.five_hour pct + resetsAt");
            Ok(Json.Obj(q, "seven_day") == null, "window already reset: left out");
            Ok(Json.Arr(st, "agents").Length == 0, "agents: [] until the bridge sets them");
            m.SetAgents(new List<AgentLink> { new AgentLink { Kind = "claude", Linked = true }, new AgentLink { Kind = "codex" }, new AgentLink { Kind = "wsl:Ubuntu", Linked = true } });
            int n = phone.N;
            m.SetAgents(new List<AgentLink> { new AgentLink { Kind = "claude", Linked = true }, new AgentLink { Kind = "codex" }, new AgentLink { Kind = "wsl:Ubuntu", Linked = true } });
            Eq(n, phone.N, "same agents: no publish");
            st = Json.Parse(phone.Last) as Dictionary<string, object>;
            var ag = Json.Arr(st, "agents");
            Ok(ag.Length == 3 && Json.Str(ag[0], "kind") == "claude" && Json.True(ag[0], "linked") && !Json.True(ag[1], "linked") && Json.Str(ag[2], "kind") == "wsl:Ubuntu", "agents[] kind/linked");
            // Missing fields: model only; no ctx, no cost; quota kept from before
            m.OnHook(usage("{\"hook_event_name\":\"Usage\",\"session_id\":\"u1\",\"model\":\"Sonnet 4.5\"}"));
            st = Json.Parse(m.StateJson()) as Dictionary<string, object>;
            s = Array.Find(Json.Arr(st, "sessions"), x => Json.Str(x, "project") == "demo");
            Ok(Json.Str(s, "model") == "Sonnet 4.5" && Json.Obj(s, "ctx") == null && !((Dictionary<string, object>)s).ContainsKey("cost"), "missing ctx/cost left out");
            Ok(Json.Obj(st, "quota") != null, "event without windows keeps the quota");
            // Other agents' usage and unknown sessions never touch sessions
            m.OnHook(new HookEvent { Agent = "codex", Name = "Usage", SessionId = "u1", Data = Json.Parse("{\"model\":\"x\"}") as Dictionary<string, object> });
            Eq("Sonnet 4.5", m.UsageOf("u1").Model, "codex usage ignored");
            for (int i = 0; i < Manager.UsageMax + 5; i++) m.OnHook(usage("{\"session_id\":\"z" + i + "\",\"model\":\"m\"}"));
            Ok(m.UsageOf("z0") == null && m.UsageOf("z" + (Manager.UsageMax + 4)) != null, "usage kept for at most " + Manager.UsageMax + " sessions");
            Eq(1, m.Sessions.Count, "usage made no sessions");
        }
    }
}
