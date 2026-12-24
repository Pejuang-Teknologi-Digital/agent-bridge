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

        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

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
                    View(ok, isl, "Mini", "idle notch" + tag, null);
                    // Idle eyes: a small notch flush with the work-area top, clicks pass through
                    ok(Math.Abs(((Spring)Get(isl, "sw")).Target - 40) < 0.01f && Math.Abs(((Spring)Get(isl, "sh")).Target - 14) < 0.01f, "idle eyes notch 40x14" + tag);
                    Attached(ok, isl, tag);
                    ok((DateTime)Get(isl, "eyeDueUtc") != DateTime.MaxValue && (double)Get(isl, "eyeWait") > 0, "idle eyes painted, next blink scheduled" + tag);
                    Set(isl, "blinkUtc", DateTime.UtcNow.AddMilliseconds(-40));
                    isl.Kick();
                    Call(isl, "Frame");
                    ok((bool)Call(isl, "EyesLive"), "mid-blink: frames keep coming" + tag);
                    Call(isl, "EyesReact", EyeMood.Happy, 0, true);
                    for (int i = 0; i < 30; i++) { Call(isl, "Frame"); Thread.Sleep(12); }
                    ok(Get(isl, "mood").ToString() == "Sad", "failed turn: sad face" + tag);
                    br.C.Set("idleEyes", false);
                    View(ok, isl, "Mini", "idle clock notch (eyes off)" + tag, null);
                    ok(Math.Abs(((Spring)Get(isl, "sw")).Target - 50) < 0.01f, "clock notch 50 wide" + tag);
                    br.C.Set("idleEyes", true);
                    View(ok, isl, "Mini", "idle eyes again" + tag, null);
                    Peek(ok, isl, tag);
                    if (!light) Drag(ok, br, isl);
                    if (!light) Float(ok, br, isl, approvals);

                    var s1 = new AgentSession { Id = "s1", Project = "demo", State = AgentState.Working, Tool = "Bash", Activity = "npm test", TurnStartedUtc = DateTime.UtcNow };
                    var s2 = new AgentSession { Id = "s2", Project = "api-server", Agent = "codex", State = AgentState.Ready, Dormant = true };
                    sessions[s1.Id] = s1;
                    sessions[s2.Id] = s2;
                    // Status line data: model and context bar in the pill and the panel, quota in the header
                    br.M.OnHook(new HookEvent { Agent = "claude", Name = "Usage", SessionId = "s1", Data = Json.Parse("{\"model\":\"Opus 4.7\",\"ctx\":{\"used\":170000,\"size\":200000,\"pct\":85},\"five_hour\":{\"pct\":40}}") as Dictionary<string, object> });
                    View(ok, isl, "Agent", "agent pill" + tag, () => Call(isl, "OnChanged"));
                    // Pill label: model, then context (no plan quota known yet)
                    float tailCtx = (float)Call(isl, "UsageTailW", br.M.UsageOf("s1"), Ink.Small(11f));
                    ok((int)Call(isl, "SevenPct") == -1 && tailCtx > 30, "pill: model · ctx 85% (no weekly use known)" + tag);
                    br.M.OnHook(new HookEvent { Agent = "claude", Name = "Usage", SessionId = "s1", Data = Json.Parse("{\"model\":\"Opus 4.7\",\"ctx\":{\"used\":170000,\"size\":200000,\"pct\":85},\"five_hour\":{\"pct\":40},\"seven_day\":{\"pct\":18}}") as Dictionary<string, object> });
                    float tailWeek = (float)Call(isl, "UsageTailW", br.M.UsageOf("s1"), Ink.Small(11f));
                    ok((int)Call(isl, "SevenPct") == 18 && tailWeek > tailCtx + 20, "pill: model · 7h 18% · ctx 85%" + tag);
                    Lang.Use("en");
                    ok((string)Call(isl, "SevenText", 18) == "7d 18%", "weekly label in English: 7d");
                    Lang.Use("id");
                    ok((string)Call(isl, "SevenText", 92) == "7h 92%", "weekly label: 7h");
                    var ink = Ink.Base;
                    ok((Color)Call(isl, "SevenInk", 92) == ink.Negative && (Color)Call(isl, "SevenInk", 80) == ink.Warning && (Color)Call(isl, "SevenInk", 18) == ink.Sub, "weekly: amber from 75%, red from 90%" + tag);
                    View(ok, isl, "Agent", "agent pill with weekly use" + tag, () => Call(isl, "OnChanged"));
                    // No change for a while: back into the notch with a spinner; a change brings the pill back
                    Set(isl, "agentSeenUtc", DateTime.UtcNow.AddSeconds(-10));
                    View(ok, isl, "Mini", "agent pill tucks back after quiet" + tag, () => Call(isl, "Slow"));
                    ok(Math.Abs(((Spring)Get(isl, "sw")).Target - 56) < 0.01f && ((Spring)Get(isl, "topGap")).Value < 0.1f, "working notch: eyes and spinner, attached" + tag);
                    var s3 = new AgentSession { Id = "s3", Project = "web", State = AgentState.Working, Tool = "Edit", TurnStartedUtc = DateTime.UtcNow };
                    sessions[s3.Id] = s3;
                    View(ok, isl, "Agent", "agent change: pill again" + tag, () => Call(isl, "OnChanged"));
                    sessions.Remove("s3");
                    Call(isl, "OnChanged");
                    s1.Queue.Add(new QueueItem { Text = "jalankan tes lagi" });
                    View(ok, isl, "Panel", "panel with queue" + tag, () => isl.TogglePanel());
                    Through(ok, isl, tag);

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
                    ok(((Spring)Get(isl, "topGap")).Value > 8.5f, "toast floats under the edge" + tag);
                    double infoSecs = ToastSeconds(isl);
                    ok(infoSecs > 3.5 && infoSecs < 4.5, "info toast lasts about 4 s (" + infoSecs.ToString("0.0") + ")" + tag);
                    // Timer elapsed (simulated): back into the notch by itself
                    Set(isl, "agentSeenUtc", DateTime.UtcNow.AddSeconds(-10));
                    View(ok, isl, "Mini", "info toast times out into the notch" + tag, () => { Expire(isl); Call(isl, "Slow"); });
                    s1.State = AgentState.Done;
                    s1.LastMessage = "Semua tes lulus.";
                    s1.Queue.Clear();
                    View(ok, isl, "Done", "done toast" + tag, () => Call(isl, "OnChanged"));
                    double doneSecs = ToastSeconds(isl);
                    ok(doneSecs >= 5.5 && doneSecs <= 8.5, "done toast lasts 6-8 s (" + doneSecs.ToString("0.0") + ")" + tag);
                    // Hovered: stays past its time
                    Expire(isl);
                    Set(isl, "pointerOver", true);
                    View(ok, isl, "Done", "hovered toast stays" + tag, () => Call(isl, "Slow"));
                    Set(isl, "pointerOver", false);
                    View(ok, isl, "Mini", "done toast times out into the notch" + tag, () => Call(isl, "Slow"));
                    Attached(ok, isl, " after the toast" + tag);

                    // No relay yet: the team invite step first; a bad code stays there with a note
                    View(ok, isl, "Wiz0", "wizard: team invite" + tag, () => isl.StartWizard());
                    float bare = ShellH(isl);
                    View(ok, isl, "Wiz0", "wizard: bad invite stays" + tag, () => { Set(isl, "inviteText", "ab1-abcde"); Call(isl, "JoinInvite"); });
                    ok(((string)Get(isl, "inviteNote")).Length > 0 && ShellH(isl) > bare && !br.C.RelayOn, "wizard: invite error shown, card grows, nothing saved" + tag);
                    View(ok, isl, "Wiz1", "wizard: pair" + tag, () => Call(isl, "SkipInvite"));
                    View(ok, isl, "Wiz2", "wizard: agents" + tag, () => Call(isl, "ToAgents"));
                    View(ok, isl, "Wiz3", "wizard: done" + tag, () => Call(isl, "Finish"));
                    View(ok, isl, "Mini", "wizard closed" + tag, () => Call(isl, "CloseWizard"));
                    ok(br.C.WizardDone, "wizard close saves" + tag);

                    br.C.IslandHidden = true;
                    View(ok, isl, "Mini", "hidden from tray" + tag, null);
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

        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);

        static bool ExThrough(Island isl) { return (GetWindowLong(isl.Handle, -20) & 0x20) != 0; }

        static RectangleF ShellPx(Island isl) { return (RectangleF)Call(isl, "ShellOnScreen"); }

        static Point Mid(RectangleF r) { return new Point((int)(r.X + r.Width / 2), (int)(r.Y + r.Height / 2)); }

        static void Pilot(Island isl, int x, int y, bool down)
        {
            Set(isl, "pilotAt", new Point(x, y));
            Set(isl, "pilotDown", down);
            Call(isl, "PollPointer");
        }

        static double ToastSeconds(Island isl)
        {
            var t = Get(isl, "toast");
            if (t == null) return -1;
            return ((DateTime)Get(t, "Until") - (DateTime)Get(t, "Shown")).TotalSeconds;
        }

        // The toast's time is up (as if the timer had run)
        static void Expire(Island isl)
        {
            var t = Get(isl, "toast");
            if (t != null) Set(t, "Until", DateTime.UtcNow.AddSeconds(-1));
        }

        // Idle: flush with the work-area top (below a top taskbar), no gap, every click passes through
        static void Attached(Action<bool, string> ok, Island isl, string tag)
        {
            var scr = (System.Windows.Forms.Screen)Get(isl, "screen");
            int top = (int)Get(isl, "frameTop");
            var shell = (RectangleF)Get(isl, "shell");
            ok(scr != null && top == scr.WorkingArea.Top && (int)Get(isl, "topY") == scr.WorkingArea.Top, "notch window at the work-area top (y " + top + ")" + tag);
            ok(Math.Abs(shell.Y) < 0.05f && ((Spring)Get(isl, "topGap")).Value < 0.05f, "notch attached: gap 0 (shell y " + shell.Y.ToString("0.00") + ")" + tag);
            ok((bool)Get(isl, "clickThrough") && ExThrough(isl), "notch is click-through (WS_EX_TRANSPARENT)" + tag);
            ok(!(bool)Call(isl, "TakesClickAt", Mid(ShellPx(isl))), "click on the notch passes to the window behind" + tag);
        }

        // Pointer held still at the edge beside the notch: the pill comes out; away: back in.
        // A click there (a browser tab) blocks it until the pointer leaves.
        static void Peek(Action<bool, string> ok, Island isl, string tag)
        {
            float scale = (float)Get(isl, "scale");
            var s = ShellPx(isl);
            int topY = (int)Get(isl, "topY");
            int bx = (int)(s.Right + 20 * scale);
            Pilot(isl, bx, topY, true);
            ok((bool)Get(isl, "miniBlocked"), "click at the edge: a tab, no reveal" + tag);
            Pilot(isl, bx, topY, false);
            Set(isl, "miniDwellUtc", DateTime.UtcNow.AddSeconds(-2));
            Pilot(isl, bx, topY, false);
            ok(Get(isl, "current").ToString() == "Mini", "blocked until the pointer leaves the edge" + tag);
            Pilot(isl, bx, topY + 300, false);
            ok(!(bool)Get(isl, "miniBlocked"), "left the edge: unblocked" + tag);
            Pilot(isl, bx, topY, false);
            Set(isl, "miniDwellUtc", DateTime.UtcNow.AddSeconds(-2));
            Pilot(isl, bx, topY, false);
            View(ok, isl, "Idle", "still pointer at the edge: pill comes out" + tag, null);
            ok(((Spring)Get(isl, "topGap")).Value > 8.5f, "pill floats under the edge (gap 9)" + tag);
            Pilot(isl, bx, topY + 400, false);
            Set(isl, "miniNearUtc", DateTime.UtcNow.AddSeconds(-2));
            Pilot(isl, bx, topY + 400, false);
            View(ok, isl, "Mini", "pointer away: back into the notch" + tag, null);
            Set(isl, "pilotAt", null);
        }

        // Panel: shadow and corners pass clicks; the body takes them; leaving closes it
        static void Through(Action<bool, string> ok, Island isl, string tag)
        {
            float scale = (float)Get(isl, "scale");
            var s = ShellPx(isl);
            var mid = Mid(s);
            Pilot(isl, mid.X, (int)(s.Bottom + 6 * scale), false);
            ok((bool)Get(isl, "clickThrough") && ExThrough(isl) && !(bool)Call(isl, "TakesClickAt", new Point(mid.X, (int)(s.Bottom + 6 * scale))), "shadow under the panel: click passes through" + tag);
            ok(!(bool)Call(isl, "TakesClickAt", new Point((int)s.Left + 1, (int)s.Bottom - 1)), "outside the rounded corner: passes through" + tag);
            ok(!(bool)Call(isl, "TakesClickAt", new Point((int)(s.Left - 10 * scale), mid.Y)), "beside the panel: passes through" + tag);
            Pilot(isl, mid.X, mid.Y, false);
            ok(!(bool)Get(isl, "clickThrough") && !ExThrough(isl) && (bool)Get(isl, "pointerOver"), "pointer on the panel: it takes clicks, hover starts" + tag);
            Pilot(isl, mid.X, (int)(s.Bottom + 200 * scale), false);
            var leave = (System.Windows.Forms.Timer)Get(isl, "leaveTimer");
            ok(!(bool)Get(isl, "pointerOver") && leave.Enabled && (bool)Get(isl, "clickThrough"), "pointer left: close timer runs" + tag);
            leave.Stop();
            Set(isl, "agentSeenUtc", DateTime.UtcNow.AddSeconds(-10));
            View(ok, isl, "Mini", "panel closes after the pointer leaves" + tag, () => Call(isl, "LeaveClose"));
            Set(isl, "pilotAt", null);
            // Opened from the tray, never visited: closes by itself
            isl.TogglePanel();
            Set(isl, "panelSince", DateTime.UtcNow.AddSeconds(-9));
            Set(isl, "agentSeenUtc", DateTime.UtcNow.AddSeconds(-10));
            View(ok, isl, "Mini", "unvisited panel closes by itself" + tag, () => Call(isl, "Slow"));
        }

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
            View(ok, isl, "Mini", "idle after the drag: back in the notch", () => Set(isl, "miniPeek", false));
        }

        // A drag released with the body centre at (x, y) (pointer steered by the test)
        static void DropAt(Island isl, int x, int y)
        {
            Set(isl, "pilotAt", new Point(x, y));
            Set(isl, "dragArm", true);
            Set(isl, "dragging", true);
            Set(isl, "dragGrab", 0);
            Set(isl, "dragGrabY", 0);
            Call(isl, "DragMove");
            Call(isl, "DragUp");
            Set(isl, "pilotAt", null);
        }

        static bool Inside(RectangleF s, Rectangle wa) { return s.Left >= wa.Left - 1 && s.Top >= wa.Top - 1 && s.Right <= wa.Right + 1 && s.Bottom <= wa.Bottom + 1; }

        // Free placement: near the top edge it attaches, elsewhere it floats; cards open toward the room left
        static void Float(Action<bool, string> ok, Bridge br, Island isl, List<Approval> approvals)
        {
            var scr = (System.Windows.Forms.Screen)Get(isl, "screen");
            if (scr == null) { ok(false, "float: no screen"); return; }
            var b = scr.Bounds;
            var wa = scr.WorkingArea;
            float scale = (float)Get(isl, "scale");
            int rest = (int)Math.Round(17 * scale);

            // Released close to the top edge: attached notch at that x
            DropAt(isl, wa.Left + wa.Width / 3, wa.Top + (int)(10 * scale));
            ok(!(bool)Get(isl, "floating") && br.C.Str("islandMode", "") == "top" && br.C.Int("islandY", 0) < 0 && br.C.Int("islandX", 0) < 0, "float: release near the top attaches (islandX " + br.C.Int("islandX", 0) + ")");
            View(ok, isl, "Mini", "float: attached drop tucks into the notch", () => Set(isl, "miniPeek", false));
            Attached(ok, isl, " (dropped at the top)");

            // Released mid-screen (upper half): floating capsule there, mode and y saved
            int fx = b.Left + b.Width / 2 + b.Width / 5, fy = wa.Top + wa.Height * 3 / 10;
            DropAt(isl, fx, fy);
            View(ok, isl, "Idle", "float: mid-screen drop shows the capsule", null);
            int y = br.C.Int("islandY", -1);
            ok((bool)Get(isl, "floating") && br.C.Str("islandMode", "") == "float" && Math.Abs(y - 300) <= 3 && !isl.Centered, "float: mode float, islandY " + y + " saved");
            ok(File.ReadAllText(Path.Combine(Config.Dir, "config.json")).Contains("\"islandMode\": \"float\""), "float: saved in config.json");
            var s = ShellPx(isl);
            var mid = Mid(s);
            ok(Math.Abs(mid.X - fx) <= 2 && Math.Abs(mid.Y - fy) <= 2 && Math.Abs(s.Height - 34 * scale) < 1.5f, "float: capsule 34 high at the drop point (" + mid + ")");
            ok((float)Call(isl, "get_ShapeGap") > 2 && (int)Get(isl, "frameTop") > wa.Top, "float: rounded capsule, off the top edge");
            ok((bool)Call(isl, "TakesClickAt", mid) && !(bool)Call(isl, "TakesClickAt", new Point((int)(s.Left - 6 * scale), mid.Y)), "float: body takes clicks, beside it passes through");
            Pilot(isl, mid.X, mid.Y, false);
            ok(!(bool)Get(isl, "clickThrough"), "float: pointer on the capsule: not click-through");
            Pilot(isl, mid.X, (int)(s.Bottom + 120 * scale), false);
            ok((bool)Get(isl, "clickThrough"), "float: pointer away: click-through again");
            Set(isl, "pilotAt", null);
            // Upper half: the approval card opens downward from the capsule
            approvals.Add(new Approval { SessionId = "s1", Project = "demo", Tool = "Bash", Detail = "npm run build" });
            View(ok, isl, "Approve", "float: approval card (upper half)", null);
            var c = ShellPx(isl);
            ok(Math.Abs(c.Top - (fy - rest)) <= 2 && c.Height > 60 * scale && Inside(c, wa), "float: card opens downward from the capsule, inside the work area");
            approvals.Clear();
            View(ok, isl, "Idle", "float: card closed, back to the capsule", null);
            ok(Math.Abs(Mid(ShellPx(isl)).Y - fy) <= 2, "float: capsule back at its point");

            // Next start: the same floating point
            Set(isl, "floating", false);
            Set(isl, "centerY", 0);
            isl.GetType().GetMethod("Place", Any, null, Type.EmptyTypes, null).Invoke(isl, null);
            ok((bool)Get(isl, "floating") && Math.Abs((int)Get(isl, "centerY") - fy) <= 2 && Math.Abs((int)Get(isl, "centerX") - fx) <= 2, "float: restored from config");

            // Lower-left corner: snaps to the edges, cards open upward and stay on screen
            var sh = (RectangleF)Get(isl, "shell");
            int hw = (int)Math.Round(sh.Width * scale / 2);
            DropAt(isl, wa.Left + hw + (int)(13 * scale), wa.Bottom - (int)(30 * scale));
            View(ok, isl, "Idle", "float: lower-left drop", null);
            s = ShellPx(isl);
            ok(Math.Abs(s.Left - (wa.Left + 8 * scale)) <= 2 && Math.Abs(s.Bottom - (wa.Bottom - 8 * scale)) <= 2, "float: snapped to the left and bottom edges (" + s + ")");
            ok((bool)Call(isl, "get_GrowUp") && br.C.Int("islandY", 0) > 900, "float: lower half, opens upward (islandY " + br.C.Int("islandY", 0) + ")");
            float restBottom = s.Bottom;
            var lines = new List<string>();
            for (int i = 0; i < 40; i++) lines.Add("echo baris " + i);
            approvals.Add(new Approval { SessionId = "s1", Project = "demo", Tool = "Bash", Detail = string.Join("\n", lines.ToArray()) });
            View(ok, isl, "Approve", "float: approval card (lower half)", null);
            c = ShellPx(isl);
            ok(Math.Abs(c.Bottom - restBottom) <= 2 && c.Top < s.Top - 100 * scale && Inside(c, wa), "float: card opens upward, inside the work area (" + c + ")");
            approvals.Clear();
            View(ok, isl, "Panel", "float: panel (lower half)", () => isl.TogglePanel());
            c = ShellPx(isl);
            ok(Math.Abs(c.Bottom - restBottom) <= 2 && Inside(c, wa), "float: panel opens upward, shifted onto the work area (" + c + ")");
            View(ok, isl, "Idle", "float: panel closed, capsule again", () => isl.TogglePanel());
            ok(Math.Abs(ShellPx(isl).Bottom - restBottom) <= 2, "float: capsule back in the corner");

            // Work area shrinks (resolution change): the saved point comes back into view
            br.C.Set("islandMode", "float");
            br.C.Set("islandX", 480);
            br.C.Set("islandY", 980);
            var small = new Rectangle(wa.Left, wa.Top, wa.Width / 2, wa.Height / 2);
            Set(isl, "pilotWork", (Rectangle?)small);
            isl.GetType().GetMethod("Place", Any, null, Type.EmptyTypes, null).Invoke(isl, null);
            View(ok, isl, "Idle", "float: smaller work area", null);
            ok(Inside(ShellPx(isl), small), "float: clamped into the smaller work area (" + ShellPx(isl) + ")");
            approvals.Add(new Approval { SessionId = "s1", Project = "demo", Tool = "Bash", Detail = "rm -rf build" });
            View(ok, isl, "Approve", "float: card in the smaller work area", null);
            ok(Inside(ShellPx(isl), small), "float: card kept inside the smaller work area (" + ShellPx(isl) + ")");
            approvals.Clear();
            Set(isl, "pilotWork", null);

            // Back to the middle: attached top centre
            isl.ResetPlace();
            ok(isl.Centered && !(bool)Get(isl, "floating") && br.C.Str("islandMode", "") == "top" && br.C.Int("islandY", 0) < 0, "float: reset returns to the top");
            View(ok, isl, "Mini", "float: reset, back in the notch", () => Set(isl, "miniPeek", false));
            Attached(ok, isl, " (after reset)");
            ok((int)Get(isl, "centerX") == b.Left + b.Width / 2, "float: reset centred");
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
