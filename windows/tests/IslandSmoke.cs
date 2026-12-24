// Island smoke test: the layered window is created but never shown; every view is drawn through
// its morph (idle, agent pill, panel with queue, approval / question / plan cards, toasts, wizard),
// in both themes. Checks the view chosen and that the shell settles to its size.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;

namespace AgentBridge
{
    static class IslandSmoke
    {
        public static void Run(Action<bool, string> ok)
        {
            Exception err = null;
            var t = new Thread(() =>
            {
                try { Body(ok); }
                catch (Exception ex) { err = ex; }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
            if (err != null) ok(false, "island: exception " + err);
        }

        const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        static object Get(object o, string name) { return o.GetType().GetField(name, Any).GetValue(o); }
        static void Set(object o, string name, object v) { o.GetType().GetField(name, Any).SetValue(o, v); }
        static object Call(object o, string name, params object[] args) { return o.GetType().GetMethod(name, Any).Invoke(o, args); }

        static void Body(Action<bool, string> ok)
        {
            Ink.Init();
            Lang.Use("id");
            var br = new Bridge();
            var sessions = (Dictionary<string, AgentSession>)Get(br.M, "sessions");
            var approvals = (List<Approval>)Get(br.M, "approvals");
            foreach (bool light in new[] { false, true })
            {
                Ink.Apply(light);
                string tag = light ? " (light)" : "";
                sessions.Clear();
                approvals.Clear();
                using (var isl = new Island(br))
                {
                    var handle = isl.Handle;
                    ok(handle != IntPtr.Zero && !isl.Visible, "island built offscreen" + tag);
                    View(ok, isl, "Idle", "idle" + tag, null);
                    // Idle eyes: Tepi's small capsule, painted and scheduled
                    ok(Math.Abs(((Spring)Get(isl, "sw")).Target - 96) < 0.01f && Math.Abs(((Spring)Get(isl, "sh")).Target - 34) < 0.01f, "idle eyes capsule 96x34" + tag);
                    ok((DateTime)Get(isl, "eyeDueUtc") != DateTime.MaxValue && (double)Get(isl, "eyeWait") > 0, "idle eyes painted, next blink scheduled" + tag);
                    Set(isl, "blinkUtc", DateTime.UtcNow.AddMilliseconds(-40));
                    isl.Kick();
                    Call(isl, "Frame");
                    ok((bool)Call(isl, "EyesLive"), "mid-blink: frames keep coming" + tag);
                    Call(isl, "EyesReact", EyeMood.Happy, 0, true);
                    for (int i = 0; i < 30; i++) { Call(isl, "Frame"); Thread.Sleep(12); }
                    ok(Get(isl, "mood").ToString() == "Sad", "failed turn: sad face" + tag);
                    br.C.Set("idleEyes", false);
                    View(ok, isl, "Idle", "idle clock (eyes off)" + tag, null);
                    ok(Math.Abs(((Spring)Get(isl, "sw")).Target - 112) < 0.01f, "clock capsule 112 wide" + tag);
                    br.C.Set("idleEyes", true);
                    View(ok, isl, "Idle", "idle eyes again" + tag, null);
                    if (!light) Drag(ok, br, isl);

                    var s1 = new AgentSession { Id = "s1", Project = "demo", State = AgentState.Working, Tool = "Bash", Activity = "npm test", TurnStartedUtc = DateTime.UtcNow };
                    var s2 = new AgentSession { Id = "s2", Project = "api-server", Agent = "codex", State = AgentState.Ready, Dormant = true };
                    sessions[s1.Id] = s1;
                    sessions[s2.Id] = s2;
                    // Status line data: model and context bar in the pill and the panel, quota in the header
                    br.M.OnHook(new HookEvent { Agent = "claude", Name = "Usage", SessionId = "s1", Data = Json.Parse("{\"model\":\"Opus 4.7\",\"ctx\":{\"used\":170000,\"size\":200000,\"pct\":85},\"five_hour\":{\"pct\":40}}") as Dictionary<string, object> });
                    View(ok, isl, "Agent", "agent pill" + tag, () => Call(isl, "OnChanged"));
                    s1.Queue.Add(new QueueItem { Text = "jalankan tes lagi" });
                    View(ok, isl, "Panel", "panel with queue" + tag, () => isl.TogglePanel());
                    View(ok, isl, "Agent", "panel closed" + tag, () => isl.TogglePanel());

                    var lines = new List<string>();
                    for (int i = 0; i < 40; i++) lines.Add("echo baris " + i + " && dir C:\\proyek\\demo\\src");
                    approvals.Add(new Approval { SessionId = "s1", Project = "demo", Tool = "Bash", Detail = string.Join("\n", lines.ToArray()), Note = "jalankan skrip", Similar = "echo *" });
                    View(ok, isl, "Approve", "approval, long command" + tag, null);
                    ok(Math.Abs((float)Call(isl, "get_LineH") * 10 + 64 + 20 + 22 + 10 + 32 + 16 - ShellH(isl)) < 1.5f, "approval card height settles" + tag);
                    approvals.Clear();
                    var q = new AskQuestion { Question = "Pakai database apa untuk proyek ini?", Header = "Database" };
                    q.Options.Add(new AskOption { Label = "Postgres", Description = "relasional, sudah dipakai di server" });
                    q.Options.Add(new AskOption { Label = "SQLite" });
                    approvals.Add(new Approval { SessionId = "s1", Project = "demo", Tool = "AskUserQuestion", Kind = "question", Questions = new List<AskQuestion> { q, q } });
                    View(ok, isl, "Approve", "question card" + tag, null);
                    approvals.Clear();
                    approvals.Add(new Approval { SessionId = "s1", Project = "demo", Tool = "ExitPlanMode", Kind = "plan", Plan = "# Rencana\n1. Tambah tabel\n2. Migrasi\n3. Tes" });
                    View(ok, isl, "Approve", "plan card" + tag, null);
                    approvals.Clear();

                    br.C.ToastOn = true;
                    br.C.DoneToast = true;
                    br.C.SoundOn = false;
                    View(ok, isl, "Info", "info toast" + tag, () => Call(isl, "OnNote", new Note { Kind = "delivered", Title = "Berkas masuk", Detail = "laporan.pdf" }));
                    Set(isl, "toast", null);
                    s1.State = AgentState.Done;
                    s1.LastMessage = "Semua tes lulus.";
                    s1.Queue.Clear();
                    View(ok, isl, "Done", "done toast" + tag, () => Call(isl, "OnChanged"));
                    Set(isl, "toast", null);

                    View(ok, isl, "Wiz1", "wizard: pair" + tag, () => isl.StartWizard());
                    View(ok, isl, "Wiz2", "wizard: agents" + tag, () => Call(isl, "ToAgents"));
                    View(ok, isl, "Wiz3", "wizard: done" + tag, () => Call(isl, "Finish"));
                    View(ok, isl, "Idle", "wizard closed" + tag, () => Call(isl, "CloseWizard"));
                    ok(br.C.WizardDone, "wizard close saves" + tag);

                    br.C.IslandHidden = true;
                    View(ok, isl, "Idle", "hidden from tray" + tag, null);
                    var op = (Spring)Get(isl, "opacity");
                    ok(op.Value < 0.05f, "hidden island fades out" + tag);
                    approvals.Add(new Approval { SessionId = "s1", Project = "demo", Tool = "Bash", Detail = "rm -rf build" });
                    View(ok, isl, "Approve", "approval shows while hidden" + tag, null);
                    ok(op.Value > 0.95f, "hidden island returns for approvals" + tag);
                    approvals.Clear();
                    br.C.IslandHidden = false;
                }
            }
            Ink.Apply(false);
        }

        static float ShellH(Island isl) { return ((RectangleF)Get(isl, "shell")).Height; }

        // Dragged along the top edge: saved per screen, kept on screen, back to the middle
        static void Drag(Action<bool, string> ok, Bridge br, Island isl)
        {
            var scr = (System.Windows.Forms.Screen)Get(isl, "screen");
            ok(scr != null, "island on a screen (" + (scr == null ? "-" : scr.Bounds.ToString()) + ")");
            if (scr == null) return;
            var b = scr.Bounds;
            int mid = b.Left + b.Width / 2;
            ok((int)Get(isl, "centerX") == mid && isl.Centered, "starts centred");
            // A drag that ended a quarter in from the left
            Set(isl, "centerX", b.Left + b.Width / 4);
            Set(isl, "dragArm", true);
            Set(isl, "dragging", true);
            ok((bool)Call(isl, "DragUp"), "drag release is not a click");
            int off = br.C.Int("islandX", 0);
            ok(off == -250 && br.C.Str("islandScreen", "x") == (scr.Primary ? "" : scr.DeviceName), "position saved: islandX " + off);
            ok(!isl.Centered && File.ReadAllText(Path.Combine(Config.Dir, "config.json")).Contains("\"islandX\": -250"), "saved in config.json");
            // Next start: the same place
            Set(isl, "centerX", 0);
            isl.GetType().GetMethod("Place", Any, null, Type.EmptyTypes, null).Invoke(isl, null);
            ok(Math.Abs((int)Get(isl, "centerX") - (b.Left + b.Width / 4)) <= 1, "restored from config");
            // Wide cards never hang off the screen edge
            Set(isl, "centerX", b.Left + 3);
            int left = (int)Call(isl, "FrameLeft", 900);
            ok(left >= b.Left && left + 900 <= b.Right || 900 > b.Width, "card kept on screen at the edge (left " + left + ")");
            Set(isl, "centerX", b.Right - 3);
            left = (int)Call(isl, "FrameLeft", 600);
            ok(left + 600 <= b.Right && left >= b.Left, "card kept on screen at the right edge");
            // An unplugged monitor: back to the main screen
            br.C.Set("islandScreen", @"\\.\DISPLAY-GONE");
            isl.GetType().GetMethod("Place", Any, null, Type.EmptyTypes, null).Invoke(isl, null);
            ok(((System.Windows.Forms.Screen)Get(isl, "screen")).Primary, "missing monitor: main screen");
            isl.ResetPlace();
            ok(isl.Centered && (int)Get(isl, "centerX") == System.Windows.Forms.Screen.PrimaryScreen.Bounds.Left + System.Windows.Forms.Screen.PrimaryScreen.Bounds.Width / 2, "back to the middle");
            View(ok, isl, "Idle", "idle after the drag", null);
        }

        // Act, then run frames until the shell settles (about 1.5 s of animation)
        static void View(Action<bool, string> ok, Island isl, string want, string what, Action act)
        {
            if (act != null) act();
            isl.Kick();
            for (int i = 0; i < 100; i++) { Call(isl, "Frame"); Thread.Sleep(12); }
            string got = Get(isl, "current").ToString();
            var sw = (Spring)Get(isl, "sw");
            var sh = (Spring)Get(isl, "sh");
            bool settled = Math.Abs(sw.Value - sw.Target) < 0.6f && Math.Abs(sh.Value - sh.Target) < 0.6f;
            ok(got == want && settled, "island " + what + (got == want ? "" : ": view " + got + ", want " + want) + (settled ? "" : ": shell still moving"));
        }
    }
}
