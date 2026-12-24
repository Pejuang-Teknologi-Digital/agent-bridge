// Island smoke test: the layered window is created but never shown; every view is drawn through
// its morph (idle, agent pill, panel with queue, approval / question / plan cards, toasts, wizard),
// in both themes. Checks the view chosen and that the shell settles to its size.
using System;
using System.Collections.Generic;
using System.Drawing;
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

                    var s1 = new AgentSession { Id = "s1", Project = "demo", State = AgentState.Working, Tool = "Bash", Activity = "npm test", TurnStartedUtc = DateTime.UtcNow };
                    var s2 = new AgentSession { Id = "s2", Project = "api-server", Agent = "codex", State = AgentState.Ready, Dormant = true };
                    sessions[s1.Id] = s1;
                    sessions[s2.Id] = s2;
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
