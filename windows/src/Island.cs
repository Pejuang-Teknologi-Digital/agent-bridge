using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Media;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AgentBridge
{
    // The island, drawn and moved like Tepi's (MIT): at rest a small notch flush with the top edge (IslandMini.cs),
    // floating under it when it shows more, with Tepi's springs, jelly, shadow, rim and hover swell. Views: notch, idle pill, agent pill,
    // agents panel (sessions and phone queue), approval / question / plan cards with the inverted
    // reveal and halo, "done" and info toasts, and the first-run wizard (pair phone, connect agents, done).
    partial class Island : Form
    {
        enum View { Mini, Idle, Agent, Approve, Done, Info, Panel, Wiz1, Wiz2, Wiz3, Wiz0 }

        // Logical canvas; transparent pixels click through. The window is sized to the shell each frame.
        const float CanvasW = 700, CanvasH = 720, Pad = 22, Gap = 9;
        // Tepi layout constants
        const float PillEnd = 14f, CardEnd = 16f, LeadGap = 10f, RingX = PillEnd + 8.6f, RingText = PillEnd + 17.2f + LeadGap;
        const float PanelW = 560, PanelTop = 54, PageEdge = 12, PageText = 28, TabY = 10, TabH = 28, PanelMaxH = 380;
        const float ApproveW = 452, AskW = 480, AskTop = 64, AskOtherH = 34, WizW = 400;
        const int ApproveMaxLines = 10, AskQuestionLines = 4;
        const double ArmSeconds = 0.8, SnapSeconds = 0.14, HoverOpenMs = 330, LeaveCloseMs = 420;

        readonly Bridge br;
        // Settings window opener, set by Program (a page id: "akun", "agents", "messages")
        public static Action<string> OpenPrefs = delegate { };
        float scale = 1;
        int centerX, topY, canvasPxW, canvasPxH, frameLeft, frameTop;
        DibCanvas canvas;
        Bitmap bmp;
        Graphics g;
        readonly Painter p = new Painter();
        readonly StringFormat measure = new StringFormat(StringFormatFlags.LineLimit);

        // Tepi's shell springs
        readonly Spring sw = new Spring(120, 300, 26, 0.04f), sh = new Spring(34, 240, 23, 0.04f), sr = new Spring(17, 300, 26, 0.04f);
        readonly Spring opacity = new Spring(1, 260, 32, 0.004f);
        readonly Spring squish = new Spring(0, 900, 60, 0.002f), hoverIn = new Spring(0, 900, 60, 0.004f), hoverOut = new Spring(0, 900, 60, 0.004f);
        readonly Spring agentScroll = new Spring(0, 300, 30, 0.05f);
        float flipLinear, flip;
        readonly Timer anim = new Timer { Interval = 15 }, slow = new Timer { Interval = 500 };
        readonly Timer hoverTimer = new Timer { Interval = (int)HoverOpenMs }, leaveTimer = new Timer { Interval = (int)LeaveCloseMs };
        readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        long lastTick;

        // Views and the morph between them
        View current = View.Mini, previous = View.Mini;
        SizeF prevSize;
        DateTime switchUtc = DateTime.MinValue;
        bool moving;

        sealed class Hit { public RectangleF R; public string Id; public Action Act; }
        List<Hit> hits = new List<Hit>(), drawing = new List<Hit>();
        bool record;
        float ox, oy;
        PointF mouse = new PointF(-1, -1);
        string hoverKey, pressKey, squishId, hoverInId, hoverOutId;
        bool pointerOver, entered;
        RectangleF shell;

        // State
        bool panel, quiet;
        DateTime panelSince;
        int wizard; // 0 off, 1 pair, 2 agents, 3 done
        DateTime wizardCloseAt;
        string pairCode, wizardNote = "";
        bool[,] qr;
        bool hiddenFromCapture;
        List<Bridge.AgentRow> rows;

        sealed class Toast { public View V; public Note N; public AgentSession S; public DateTime Shown, Until; public char Glyph; }
        Toast toast;
        readonly Dictionary<string, AgentState> lastState = new Dictionary<string, AgentState>();
        int doneUnseen, lastAsks;
        readonly Dictionary<int, DateTime> shownAt = new Dictionary<int, DateTime>();
        readonly Dictionary<int, int> lineCount = new Dictionary<int, int>(), scrollAt = new Dictionary<int, int>();
        readonly HashSet<int> readAll = new HashSet<int>();
        string linked = "";
        DateTime linkedAt = DateTime.MinValue;
        string minute = "";

        // Agent pill: width grows at once, shrinks after quiet
        float agentHeld;
        DateTime agentFaceUtc;
        string agentFace = "";

        public Island(Bridge bridge)
        {
            br = bridge;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = App.Name;
            anim.Tick += delegate { Frame(); };
            slow.Tick += delegate { Slow(); };
            hoverTimer.Tick += delegate { hoverTimer.Stop(); HoverOpen(); };
            leaveTimer.Tick += delegate { leaveTimer.Stop(); LeaveClose(); };
            EyesInit();
            MiniInit();
            br.M.Changed += () => Post(OnChanged);
            br.M.Noted += n => Post(() => OnNote(n));
            br.Changed += () => Post(Kick);
            if (br.Link != null) br.Link.Paired += () => Post(OnPaired);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.Style = Native.WS_POPUP;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST | ExTransparent;
                // Distinct from Tepi's window class: both can run
                cp.ClassName = null;
                cp.Caption = "AgentBridge.Island";
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_MOUSEACTIVATE) { m.Result = (IntPtr)Native.MA_NOACTIVATE; return; }
            base.WndProc(ref m);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Place();
            foreach (var s in br.M.Sessions) lastState[s.Id] = s.State;
            slow.Start();
            through.Start();
            Kick();
            // Starts tucked in the notch, no morph from the default size
            sw.Snap(sw.Target);
            sh.Snap(sh.Target);
            sr.Snap(sr.Target);
            topGap.Snap(topGap.Target);
        }

        protected override void OnPaint(PaintEventArgs e) { }
        protected override void OnPaintBackground(PaintEventArgs e) { }

        void Post(Action a)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); }
            catch (Exception) { }
        }

        // Under the top edge of the chosen screen (centred unless dragged), below a top taskbar if there is one
        void Place() { Place(true); }

        // saved: from config; else the screen and centre the drag set
        void Place(bool saved)
        {
            if (saved) UsePlace();
            uint dx, dy;
            scale = 1;
            try { if (Native.GetDpiForMonitor(Monitor(), 0, out dx, out dy) == 0) scale = dx / 96f; }
            catch (Exception) { scale = DeviceDpi / 96f; }
            int pw = (int)Math.Ceiling(CanvasW * scale), ph = (int)Math.Ceiling(CanvasH * scale);
            pw -= pw & 1;
            if (canvas == null || canvasPxW != pw || canvasPxH != ph)
            {
                if (g != null) g.Dispose();
                if (bmp != null) bmp.Dispose();
                if (canvas != null) canvas.Dispose();
                canvas = new DibCanvas(pw, ph);
                bmp = canvas.Wrap();
                g = Graphics.FromImage(bmp);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                p.G = g;
                canvasPxW = pw;
                canvasPxH = ph;
                lineCount.Clear();
            }
        }

        // Settings changed how the island looks
        public static Action Repaint;

        public void ScreenChanged()
        {
            if (!IsHandleCreated) return;
            Place();
            // Back on top of everything (at sign-in the shell can come up over it), without taking focus
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            Kick();
        }

        // Hidden or not, and why: written on change so a missing notch shows up in the log
        string shownWhy = "";
        void NoteShown(bool hide)
        {
            string why = hide ? "hidden (" + (br.C.IslandHidden ? "setting" : "fullscreen") + ")" : "shown";
            if (why == shownWhy) return;
            shownWhy = why;
            Log.Write("island: " + why + " at " + frameLeft + "," + frameTop + " scale " + scale);
        }

        // What to show

        View Desired()
        {
            if (wizard == WizInvite) return View.Wiz0;
            if (wizard == 1) return View.Wiz1;
            if (wizard == 2) return View.Wiz2;
            if (wizard == 3) return View.Wiz3;
            if (br.M.Approvals.Count > 0) return View.Approve;
            if (panel) return View.Panel;
            if (toast != null) return toast.V;
            // A working agent shows its pill after a change, then tucks into the notch with a spinner
            var busy = Busy();
            if (busy != null && (AgentFresh(busy) || (current == View.Agent && MiniHeld()))) return View.Agent;
            // Brought out from the edge, or in use: the full pill
            if (miniPeek || MiniHeld()) return busy != null ? View.Agent : View.Idle;
            return View.Mini;
        }

        AgentSession Busy()
        {
            AgentSession work = null, held = null;
            foreach (var s in br.M.Sessions)
            {
                if (s.State == AgentState.Waiting) return s;
                if (s.State == AgentState.Working && work == null) work = s;
                if (s.State == AgentState.Done && held == null && Held(s)) held = s;
            }
            // A finished turn whose Stop waits for the phone stays in the pill ("Menunggu HP · m:ss")
            return work ?? held;
        }

        // The session's Stop is held for a phone reply (IslandHeld: countdown and terminal hint)
        bool Held(AgentSession s) { return s != null && s.State == AgentState.Done && br.M.HeldUntil(s.Id) > DateTime.UtcNow; }

        int BusyCount()
        {
            int n = 0;
            foreach (var s in br.M.Sessions) if (s.State == AgentState.Working || s.State == AgentState.Waiting) n++;
            return n;
        }

        SizeF ViewSize(View v)
        {
            switch (v)
            {
                case View.Mini: return MiniSize();
                case View.Idle: return new SizeF(IdleWidth(), 34);
                case View.Agent: return new SizeF(AgentWidth(), 38);
                case View.Approve: return ApproveSize();
                case View.Done: return new SizeF(414, 70);
                case View.Info: return new SizeF(InfoWidth(), 42);
                case View.Wiz0: return new SizeF(WizW, Wiz0Height());
                case View.Wiz1: return new SizeF(WizW, Wiz1Height());
                case View.Wiz2: return new SizeF(WizW + 20, Wiz2Height());
                case View.Wiz3: return new SizeF(414, 70);
                default: return new SizeF(PanelW, PanelHeight());
            }
        }

        static float ViewRadius(View v, SizeF s)
        {
            switch (v)
            {
                case View.Panel:
                case View.Approve:
                case View.Wiz0:
                case View.Wiz1:
                case View.Wiz2: return 30;
                case View.Done:
                case View.Wiz3: return 26;
            }
            return s.Height / 2;
        }

        static bool Pill(View v) { return v == View.Idle || v == View.Agent || v == View.Info; }

        // Hover swell for pills; a press sinks it
        SizeF Lifted(SizeF s)
        {
            if (!Pill(current) || !pointerOver || Anim.Reduced) return s;
            bool down = pressKey != null && pressKey == hoverKey;
            return down ? new SizeF(s.Width - 4, s.Height - 2) : new SizeF(s.Width + 8, s.Height + 3);
        }

        // Animation

        public void Kick()
        {
            if (!IsHandleCreated || g == null) return;
            var want = Desired();
            if (want != current)
            {
                previous = current;
                prevSize = new SizeF(sw.Value, sh.Value);
                prevSize = ViewSize(previous);
                current = want;
                switchUtc = Anim.Reduced ? DateTime.MinValue : DateTime.UtcNow;
                if (want == View.Panel) { doneUnseen = 0; panelSince = DateTime.UtcNow; }
                if (want == View.Idle || want == View.Mini) EyesShown();
                UpdateCapture();
            }
            var size = Lifted(ViewSize(current));
            if (size.Width != sw.Target || size.Height != sh.Target)
            {
                // Growing: width leads; shrinking: height leads (Tepi's Kick)
                bool growing = size.Width * size.Height >= sw.Target * sh.Target;
                // Into the notch without a bounce
                float zeta = current == View.Mini ? 0.95f : 0.75f;
                if (growing) { sw.Tune(300, zeta); sh.Tune(190, zeta); }
                else { sw.Tune(190, zeta); sh.Tune(300, zeta); }
                sr.Tune(300, zeta);
                sw.Target = size.Width;
                sh.Target = size.Height;
            }
            sr.Target = ViewRadius(current, size);
            // The notch hangs from the top edge; everything else floats under it (Tepi's topGap)
            topGap.Tune(380, 0.62f);
            topGap.Target = current == View.Mini ? 0 : Gap;
            bool hide = (br.C.IslandHidden || (br.C.QuietFull && quiet)) && current != View.Approve && wizard == 0;
            opacity.Target = hide ? 0 : 1;
            NoteShown(hide);
            if (Anim.Reduced) { sw.Snap(sw.Target); sh.Snap(sh.Target); sr.Snap(sr.Target); opacity.Snap(opacity.Target); topGap.Snap(topGap.Target); }
            if (!anim.Enabled) { lastTick = clock.ElapsedTicks; anim.Start(); }
            Frame();
        }

        void Frame()
        {
            long now = clock.ElapsedTicks;
            float dt = Math.Min(0.05f, Math.Max(0.001f, (now - lastTick) / (float)System.Diagnostics.Stopwatch.Frequency));
            lastTick = now;
            TrackHover();
            TrackPress();
            sw.Step(dt);
            sh.Step(dt);
            sr.Step(dt);
            opacity.Step(dt);
            topGap.Step(dt);
            squish.Step(dt);
            hoverIn.Step(dt);
            hoverOut.Step(dt);
            agentScroll.Step(dt);
            if (hoverOutId != null && hoverOut.Settled) hoverOutId = null;
            if (squishId != null && pressKey == null && squish.Settled) squishId = null;
            // Approval inverts in 0.55 s, back in 0.45 s
            float to = current == View.Approve ? 1 : 0;
            if (Anim.Reduced) flipLinear = to;
            else if (flipLinear < to) flipLinear = Math.Min(to, flipLinear + dt / 0.55f);
            else if (flipLinear > to) flipLinear = Math.Max(to, flipLinear - dt / 0.45f);
            flip = Ease.InOutCubic(flipLinear);
            Render();
            moving = !sw.Settled || !sh.Settled || !sr.Settled || !opacity.Settled || !topGap.Settled || !squish.Settled || !hoverIn.Settled ||
                     (hoverOutId != null && !hoverOut.Settled) || !agentScroll.Settled || flipLinear != to ||
                     (DateTime.UtcNow - switchUtc).TotalSeconds < 0.32;
            if (!moving && !Live())
            {
                sw.Snap(sw.Target);
                sh.Snap(sh.Target);
                topGap.Snap(topGap.Target);
                anim.Stop();
            }
            EyesSchedule();
        }

        // Spinners, halo and arming keep frames coming
        bool Live()
        {
            if (opacity.Value < 0.01f && opacity.Target == 0) return false;
            if (current == View.Approve) return !Anim.Reduced || Arming();
            if (current == View.Agent) return !Anim.Reduced;
            // Blinks, glances and gaze run as whole frames
            if (FaceView && EyesLive()) return true;
            // Working spinner in the notch
            if (current == View.Mini && !Anim.Reduced && Busy() != null) return true;
            if (current == View.Done && toast != null && (DateTime.UtcNow - toast.Shown).TotalSeconds < 0.8) return true;
            if (current == View.Panel && !Anim.Reduced) foreach (var s in br.M.Sessions) if (s.State == AgentState.Working) return true;
            return false;
        }

        void Slow()
        {
            bool dirty = false;
            var now = DateTime.UtcNow;
            if (toast != null && now > toast.Until && !(pointerOver && current == toast.V)) { toast = null; dirty = true; }
            if (wizard == 3 && now > wizardCloseAt) { CloseWizard(); return; }
            if (wizard == 1 && br.Link != null && br.Link.Code == null) { NewCode(); dirty = true; }
            if (wizard == 1 || current == View.Panel) dirty = true; // countdown, state words
            if ((current == View.Agent || current == View.Done) && Held(Busy())) dirty = true; // "Menunggu HP · m:ss"
            // Opened by the tray and never visited: closes by itself
            if (panel && !entered && !pointerOver && (now - panelSince).TotalSeconds > 8) { panel = false; dirty = true; }
            PasswordWatch.Want(EyesOn && EyesShy && !pilotAt.HasValue);
            bool full = Native.IsFullscreenOn(Monitor());
            if (full != quiet) { quiet = full; dirty = true; }
            string m = DateTime.Now.ToString("HH:mm");
            if (m != minute) { minute = m; dirty = true; }
            if (clock.ElapsedMilliseconds / 30000 != lastTickSlow)
            {
                lastTickSlow = clock.ElapsedMilliseconds / 30000;
                br.M.Tick();
                // Repaint at rest too: a layered window drawn while the desktop was still coming up can stay blank
                if (!anim.Enabled) dirty = true;
            }
            // Time-based changes (agent pill back into the notch)
            if (Desired() != current) dirty = true;
            if (dirty) Kick();
        }
        long lastTickSlow;

        // Rendering

        static float Clamp(float v, float lo, float hi) { return v < lo ? lo : v > hi ? hi : v; }

        void Render()
        {
            if (g == null) return;
            float jelly = Anim.Reduced ? 0 : 1;
            float W = Math.Max(10, sw.Value - jelly * Clamp(sh.Velocity * 0.012f, -6, 6));
            float H = Math.Max(6, sh.Value - jelly * Clamp(sw.Velocity * 0.005f, -3, 3));
            float R = Clamp(sr.Value, 0, Math.Min(W, H) / 2);
            int pxW = Math.Min(canvasPxW, 2 * (int)Math.Ceiling((W / 2 + Pad) * scale));
            // Attached (notch): no gap; floating: Gap under the top edge
            // (dragged away from the top: room for the shadow above, placed by IslandPlace)
            float gap = ShellTop();
            int pxH = Math.Min(canvasPxH, (int)Math.Ceiling((gap + H + Pad) * scale));
            frameLeft = FrameLeft(pxW);
            frameTop = FrameTop(H);
            g.ResetTransform();
            g.ResetClip();
            g.SetClip(new Rectangle(0, 0, pxW, pxH));
            g.Clear(Color.Transparent);
            g.ResetClip();
            g.ScaleTransform(scale, scale);
            p.HalfPx = 0.5f / scale;
            p.T = Ink.Base;
            drawing = new List<Hit>();
            float cx = pxW / scale / 2f;
            shell = new RectangleF(cx - W / 2, gap, W, H);
            shellR = R;
            float alpha = Ease.Clamp01(opacity.Value);
            if (alpha > 0.01f)
            {
                p.Alpha = alpha;
                ShadowLayers(shell, R, alpha);
                DrawHalo(shell, R);
                using (var path = ShellPath(shell, R, ShapeGap))
                {
                    if (flip < 0.999f)
                    {
                        FillSurface(path, shell, Ink.Base);
                        var st = g.Save();
                        g.SetClip(path, CombineMode.Intersect);
                        DrawContent(Ink.Base, flip < 0.5f, W, H, alpha);
                        g.Restore(st);
                    }
                    if (flip > 0.001f)
                    {
                        // Inversion spreads from where the island hangs
                        float ox0 = shell.X + W / 2, oy0 = GrowUp ? shell.Bottom : shell.Y;
                        float rad = flip * (float)Math.Sqrt(W * W / 4 + H * H) + 1;
                        var st = g.Save();
                        g.SetClip(path, CombineMode.Intersect);
                        using (var circle = new GraphicsPath())
                        {
                            circle.AddEllipse(ox0 - rad, oy0 - rad, rad * 2, rad * 2);
                            g.SetClip(circle, CombineMode.Intersect);
                        }
                        FillSurface(path, shell, Ink.Flip);
                        DrawContent(Ink.Flip, flip >= 0.5f, W, H, alpha);
                        g.Restore(st);
                    }
                }
            }
            p.T = Ink.Base;
            p.Alpha = 1;
            hits = alpha > 0.5f ? drawing : new List<Hit>();
            Push(pxW, pxH);
        }

        static readonly int[] ShadowAlpha = { 10, 9, 7, 5, 3, 16, 10, 6 };
        static readonly float[] ShadowGrow = { 3f, 6f, 9f, 11.5f, 13.5f, 0.5f, 1.5f, 2.5f }, ShadowDrop = { 2f, 3f, 4f, 5f, 4.5f, 1.5f, 2f, 2.5f };

        void ShadowLayers(RectangleF r, float radius, float strength)
        {
            float keep = p.Alpha;
            p.Alpha = 1;
            for (int i = 0; i < ShadowAlpha.Length; i++)
            {
                float grow = ShadowGrow[i];
                var rr = new RectangleF(r.X - grow, r.Y - grow + ShadowDrop[i], r.Width + grow * 2, r.Height + grow * 2);
                p.FillRound(rr, radius + grow, Color.FromArgb((int)(ShadowAlpha[i] * strength), 0, 0, 0));
            }
            p.Alpha = keep;
        }

        // Halo while an approval waits
        void DrawHalo(RectangleF r, float radius)
        {
            if (flip < 0.05f) return;
            float breath = Anim.Reduced ? 1 : 0.55f + 0.45f * (float)Math.Sin(clock.Elapsed.TotalSeconds * Math.PI * 1.3);
            Color c = Ink.Flip.Bg;
            float keep = p.Alpha;
            p.Alpha = 1;
            for (int i = 0; i < 16; i++)
            {
                float grow = 1f + i * 0.9f, fall = 1 - i / 16f;
                p.FillRound(RectangleF.Inflate(r, grow, grow), radius + grow, Color.FromArgb((int)(flip * breath * 36 * fall * (float)Math.Sqrt(fall) * keep), c.R, c.G, c.B));
            }
            p.Alpha = keep;
        }

        // Solid body and Tepi's rim: hairline on paper, lit top on dark
        readonly LinearGradientBrush rimBrush = new LinearGradientBrush(new RectangleF(0, 0, Ink.GradientSpan, Ink.GradientSpan), Color.White, Color.White, LinearGradientMode.Horizontal) { WrapMode = WrapMode.TileFlipXY };
        readonly Pen rimPen = new Pen(Color.White, 1f);
        readonly Blend rimBlend = new Blend(4) { Positions = new[] { 0f, 0.4f, 0.72f, 1f }, Factors = new[] { 0f, 1f, 1f, 0f } };
        readonly Color[] rimPair = new Color[2];

        void FillSurface(GraphicsPath path, RectangleF bounds, Tone tone)
        {
            bool light = tone.Bg.R > 128;
            // Glass: the body lets a little of the screen through, with a soft sheen across its top
            // (approvals stay solid so their text reads on any background)
            int see = Math.Max(0, Math.Min(60, br.C.Int("glassPct", 20)));
            bool glass = see > 0 && tone.Bg == Ink.Base.Bg && current != View.Approve;
            g.FillPath(p.B(glass ? Color.FromArgb(255 - see * 255 / 100, tone.Bg) : tone.Bg), path);
            if (glass) GlassSheen(path, bounds, light);
            if (light) { g.DrawPath(p.P(Color.FromArgb(30, 0, 0, 0), 1f), path); return; }
            const int top = 46, side = 10, lip = 22;
            float y = bounds.Y - 1, h = bounds.Height + 2;
            rimBlend.Positions[1] = Math.Max(0.05f, Math.Min(0.6f, Math.Min(26f, h * 0.4f) / h));
            rimBlend.Factors[3] = (top - lip) / (float)(top - side);
            rimBrush.Blend = rimBlend;
            rimPair[0] = Color.FromArgb((int)(top * p.Alpha), 255, 255, 255);
            rimPair[1] = Color.FromArgb((int)(side * p.Alpha), 255, 255, 255);
            rimBrush.LinearColors = rimPair;
            rimBrush.ResetTransform();
            rimBrush.TranslateTransform(0, y);
            rimBrush.ScaleTransform(1, Math.Max(0.01f, h) / Ink.GradientSpan);
            rimBrush.RotateTransform(90);
            rimPen.Brush = rimBrush;
            g.DrawPath(rimPen, path);
        }

        // Top-lit glass: a white wash fading out over the upper part of the body
        void GlassSheen(GraphicsPath path, RectangleF r, bool light)
        {
            float h = Math.Max(4f, Math.Min(r.Height * 0.55f, 34f));
            var band = new RectangleF(r.X, r.Y - 0.5f, Math.Max(1f, r.Width), h + 1f);
            int top = (int)((light ? 60 : 30) * p.Alpha);
            using (var brush = new LinearGradientBrush(band, Color.FromArgb(top, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), LinearGradientMode.Vertical))
            {
                brush.WrapMode = WrapMode.TileFlipX;
                var st = g.Save();
                g.SetClip(path, CombineMode.Intersect);
                g.FillRectangle(brush, band);
                g.Restore(st);
            }
        }

        // Old view shrinks toward 0.92 and fades; the new one settles in
        void DrawContent(Tone tone, bool rec, float W, float H, float alpha)
        {
            p.T = tone;
            double secs = (DateTime.UtcNow - switchUtc).TotalSeconds;
            if (secs >= 0 && secs < SnapSeconds && previous != current)
            {
                float k = Ease.OutCubic((float)(secs / SnapSeconds)), sc = Anim.Reduced ? 1 : 1 - 0.08f * k;
                var st = g.Save();
                float pw = prevSize.Width, ph = prevSize.Height;
                g.TranslateTransform(shell.X + W / 2, shell.Y + H / 2);
                g.ScaleTransform(sc, sc);
                g.TranslateTransform(-pw / 2, -ph / 2);
                p.Alpha = alpha * (1 - k) * 0.95f;
                record = false;
                DrawView(previous, pw, ph);
                g.Restore(st);
            }
            var size = ViewSize(current);
            float inK = Anim.Reduced || secs < 0 || secs > 1 ? 1 : Ease.OutCubic((float)((secs - 0.04) / 0.2));
            ox = shell.X + (W - size.Width) / 2;
            oy = shell.Y + (H - size.Height) / 2;
            var s2 = g.Save();
            g.TranslateTransform(ox, oy);
            p.Alpha = alpha * inK;
            record = rec;
            DrawView(current, size.Width, size.Height);
            record = false;
            g.Restore(s2);
            p.Alpha = alpha;
        }

        void DrawView(View v, float w, float h)
        {
            switch (v)
            {
                case View.Mini: DrawMini(w, h); break;
                case View.Idle: DrawIdle(w, h); break;
                case View.Agent: DrawAgent(w, h); break;
                case View.Approve: DrawApprove(w, h); break;
                case View.Done: DrawDone(w, h); break;
                case View.Info: DrawInfo(w, h); break;
                case View.Panel: DrawPanel(w, h); break;
                case View.Wiz0: DrawWiz0(w, h); break;
                case View.Wiz1: DrawWiz1(w, h); break;
                case View.Wiz2: DrawWiz2(w, h); break;
                case View.Wiz3: DrawWiz3(w, h); break;
            }
        }

        void Push(int pxW, int pxH)
        {
            var dst = new Native.POINT(frameLeft, frameTop);
            var size = new Native.SIZE(Math.Max(1, pxW), Math.Max(1, pxH));
            var src = new Native.POINT(0, 0);
            var blend = new Native.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            g.Flush(FlushIntention.Sync);
            Native.UpdateLayeredWindow(Handle, IntPtr.Zero, ref dst, ref size, canvas.Dc, ref src, 0, ref blend, Native.ULW_ALPHA);
        }

        // Pairing QR stays out of screenshots and screen shares
        void UpdateCapture()
        {
            bool want = current == View.Wiz1;
            if (want == hiddenFromCapture) return;
            hiddenFromCapture = want;
            try { SetWindowDisplayAffinity(Handle, want ? 0x11u : 0u); } catch (Exception) { }
        }

        // Shared parts (Tepi's Parts.cs)

        void AddHit(RectangleF r, string id, Action act)
        {
            if (!record || act == null) return;
            drawing.Add(new Hit { R = new RectangleF(r.X + ox, r.Y + oy, r.Width, r.Height), Id = id, Act = act });
        }

        bool Hover(string id) { return id != null && hoverKey == id; }
        bool Pressed(string id) { return pressKey == id && hoverKey == id; }

        void TrackHover()
        {
            if (hoverKey == hoverInId) return;
            float back = hoverKey != null && hoverKey == hoverOutId ? hoverOut.Value : 0;
            if (hoverInId != null)
            {
                hoverOutId = hoverInId;
                hoverOut.Value = hoverIn.Value;
                hoverOut.Velocity = 0;
                Springs.Tune(hoverOut, 0.22f, 1f);
                hoverOut.Target = 0;
            }
            else if (back > 0) hoverOutId = null;
            hoverInId = hoverKey;
            hoverIn.Value = back;
            hoverIn.Velocity = 0;
            Springs.Tune(hoverIn, 0.12f, 1f);
            hoverIn.Target = hoverKey != null ? 1 : 0;
        }

        void TrackPress()
        {
            string held = pressKey != null && pressKey == hoverKey ? pressKey : null;
            if (held != null && held != squishId)
            {
                squishId = held;
                Springs.Tune(squish, 0.1f, 1f);
                squish.Target = 1;
            }
            else if (held == null && squishId != null && squish.Target != 0)
            {
                // Release springs back past rest
                Springs.Tune(squish, 0.34f, 0.52f);
                squish.Target = 0;
            }
        }

        float HoverK(string id)
        {
            if (id == null) return 0;
            if (Anim.Reduced) return Hover(id) ? 1 : 0;
            if (id == hoverInId) return Ease.Clamp01(hoverIn.Value);
            if (id == hoverOutId) return Ease.Clamp01(hoverOut.Value);
            return 0;
        }

        Color SoftFill(string id) { return Pressed(id) ? p.T.FillHover : Ink.A(p.T.Fill, HoverK(id)); }
        Color SoftInk(string id) { return Ink.Mix(p.T.Sub, p.T.Text, HoverK(id)); }

        float Squish(string id, RectangleF r, float depth)
        {
            float s = id == null || id != squishId || Anim.Reduced ? 1 : 1 - (1 - depth) * squish.Value;
            if (Math.Abs(s - 1) < 0.0005f) return 1;
            float cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
            g.TranslateTransform(cx, cy);
            g.ScaleTransform(s, s);
            g.TranslateTransform(-cx, -cy);
            return s;
        }

        void Unsquish(RectangleF r, float s)
        {
            if (s == 1) return;
            float cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
            g.TranslateTransform(cx, cy);
            g.ScaleTransform(1 / s, 1 / s);
            g.TranslateTransform(-cx, -cy);
        }

        // Filled (text colour) or outlined, radius 10 (Tepi's panel Button)
        void Button(RectangleF r, string id, string label, bool filled, bool enabled, Action act)
        {
            float hk = HoverK(id);
            bool down = Pressed(id);
            if (enabled) AddHit(r, id, act);
            float s = enabled ? Squish(id, r, 0.95f) : 1;
            if (!enabled)
            {
                p.StrokeRound(r, 10, p.T.Faint, 1.2f);
                p.TextCenter(label, Ink.Semi(13f), p.T.Faint, r.X + r.Width / 2, r.Y + r.Height / 2);
            }
            else if (filled)
            {
                p.FillRound(r, 10, down ? Ink.A(p.T.Text, 0.68f) : Ink.A(p.T.Text, 1 - 0.18f * hk));
                p.TextCenter(label, Ink.Semi(13f), p.T.Bg, r.X + r.Width / 2, r.Y + r.Height / 2);
            }
            else
            {
                if (hk > 0 || down) p.FillRound(r, 10, SoftFill(id));
                p.StrokeRound(r, 10, p.T.Sub, 1.2f);
                p.TextCenter(label, Ink.Semi(13f), p.T.Text, r.X + r.Width / 2, r.Y + r.Height / 2);
            }
            Unsquish(r, s);
        }

        float ButtonW(string label, float min) { return Math.Max(min, p.Measure(label, Ink.Semi(13f)) + 28); }

        // Buttons centred as one row
        void CenterButtons(float w, float y, params object[] spec)
        {
            // spec: label, id, filled, enabled, action, ...
            int n = spec.Length / 5;
            var widths = new float[n];
            float total = 0;
            for (int i = 0; i < n; i++) { widths[i] = ButtonW((string)spec[i * 5], 92); total += widths[i] + (i > 0 ? 8 : 0); }
            float x = (w - total) / 2;
            for (int i = 0; i < n; i++)
            {
                Button(new RectangleF(x, y, widths[i], 32), (string)spec[i * 5 + 1], (string)spec[i * 5], (bool)spec[i * 5 + 2], (bool)spec[i * 5 + 3], (Action)spec[i * 5 + 4]);
                x += widths[i] + 8;
            }
        }

        void TextEnd(string s, Font f, Color c, float x, float cy, float maxWidth) { p.Text(s, f, c, x + Ink.BearRight(s, f), cy, maxWidth, StringAlignment.Far); }

        void CalmSpinner(float cx, float cy, float r, Color c)
        {
            float phase = Anim.Reduced ? 0.12f : (float)(clock.Elapsed.TotalSeconds / 1.8 % 1);
            p.Orbit(cx, cy, r, phase, c);
        }

        static float Pop(float t)
        {
            t = Ease.Clamp01(t);
            const float c1 = 1.70158f, c3 = c1 + 1;
            float u = t - 1;
            return 1 + c3 * u * u * u + c1 * u * u;
        }

        static string Duration(TimeSpan t)
        {
            if (t.TotalSeconds < 60) return Math.Max(1, (int)t.TotalSeconds) + Lang.T(" dtk");
            if (t.TotalMinutes < 60) return (int)t.TotalMinutes + Lang.T(" mnt");
            return (int)t.TotalHours + Lang.T(" jam ") + t.Minutes + Lang.T(" mnt");
        }

        static string TurnRecap(AgentSession s)
        {
            var parts = new List<string>();
            if (s.TurnFiles.Count > 0) parts.Add(Lang.F("{0} berkas berubah", s.TurnFiles.Count));
            if (s.TurnCommands > 0) parts.Add(Lang.F("{0} perintah", s.TurnCommands));
            if (s.TurnFailed > 0) parts.Add(Lang.F("{0} gagal", s.TurnFailed));
            return string.Join(" · ", parts.ToArray());
        }

        static string AgentKind(AgentSession s) { return AgentKinds.Tag(s.Agent); }

        string AgentLine(AgentSession s)
        {
            if (Held(s)) return HeldLine(s);
            if (s.State == AgentState.Waiting) return s.Activity.Length > 0 ? s.Activity : Lang.T("Menunggu izin");
            if (s.Tool.Length == 0) return s.Activity;
            string label = Tools.Label(s.Tool);
            return Fmt.Visible(s.Activity.Length > 0 ? label + " " + s.Activity : label);
        }

        // Views: idle

        bool Paired { get { return br.Link != null && br.Link.IsPaired; } }
        bool Online { get { return Paired && br.Link.Online; } }

        // Tepi's idle size: 96 with the eyes (112 with the clock), +44 for the unread count
        float IdleWidth() { return (EyesOn ? 96 : 112) + (doneUnseen > 0 ? 44 : 0); }

        void DrawIdle(float w, float h)
        {
            float cy = h / 2;
            bool right = doneUnseen > 0;
            // Room evened out like Tepi's IdleLean: the face sits in what the count leaves
            float face = right ? (w - 44) / 2 + 6 : w / 2;
            if (EyesOn) DrawEyes(face, cy, IdleEyeK);
            else p.TextCenter(DateTime.Now.ToString("HH:mm"), Ink.Display(15.5f), p.T.Text, face, cy);
            if (right)
            {
                string s = doneUnseen > 9 ? "9+" : doneUnseen.ToString();
                p.Circle(w - 22, cy, 8.5f, p.T.Text);
                p.TextCenter(s, Ink.Semi(10.5f), p.T.Bg, w - 22, cy);
            }
            AddHit(new RectangleF(0, 0, w, h), "idle", OpenPanel);
        }

        // Views: agent pill

        float AgentNeed(AgentSession s, int more)
        {
            float a = Math.Min(160, p.Measure(s.Project, Ink.Semi(13f))), b = Math.Min(230, p.Measure(AgentLine(s), Ink.Mono(12f)) + 2);
            var u = br.M.UsageOf(s.Id);
            float k = UsageWidth(KindModel(s, u), u, Ink.Small(11f), 130) + 10;
            return Clamp(RingText + a + 8 + k + b + PillEnd + (more > 0 ? 26 : 0), 180, 600);
        }

        float AgentWidth()
        {
            var s = Busy();
            if (s == null || p.G == null) return 200;
            float need = AgentNeed(s, BusyCount() - 1);
            string face = s.Id + "|" + s.State + "|" + AgentLine(s);
            if (face != agentFace) { agentFace = face; agentFaceUtc = DateTime.UtcNow; }
            if (need >= agentHeld || (DateTime.UtcNow - agentFaceUtc).TotalSeconds >= 10) agentHeld = need;
            return agentHeld;
        }

        void DrawAgent(float w, float h)
        {
            var s = Busy();
            if (s == null) return;
            float cy = h / 2;
            bool waiting = s.State == AgentState.Waiting || Held(s);
            if (waiting) p.Icon(Ink.IcoTerminal, 13f, p.T.Text, PillEnd + Ink.IconHalf(Ink.IcoTerminal, 13f), cy);
            else CalmSpinner(RingX, cy, 7.5f, p.T.Text);
            float x = RingText, right = w - PillEnd;
            var semi = Ink.Semi(13f);
            p.Text(s.Project, semi, p.T.Text, x, cy, 160, StringAlignment.Near);
            x += Math.Min(160, p.Measure(s.Project, semi)) + 8;
            // Agent kind, model and context window (status line)
            var u = br.M.UsageOf(s.Id);
            x += DrawUsage(x, cy, KindModel(s, u), u, Ink.Small(11f), 130) + 10;
            int more = BusyCount() - 1;
            if (more > 0) { TextEnd("+" + more, Ink.Small(11.5f), p.T.Sub, right, cy, 2000); right -= 26; }
            string line = AgentLine(s);
            if (more == 0) TextEnd(line, Ink.Mono(12f), p.T.Sub, right, cy, right - x);
            else p.Text(line, Ink.Mono(12f), p.T.Sub, x, cy, right - x, StringAlignment.Near);
            AddHit(new RectangleF(0, 0, w, h), "agentView", OpenPanel);
        }

        // Views: toasts

        float InfoWidth()
        {
            if (toast == null || toast.N == null || p.G == null) return 220;
            var n = toast.N;
            float t = p.Measure(n.Title, Ink.Semi(13.5f)) + (n.Detail.Length > 0 ? 14 + Math.Min(216, p.Measure(Fmt.Visible(n.Detail), Ink.Text(12.5f))) : 0);
            return Clamp(t + 34 + 48, 160, 460);
        }

        void DrawInfo(float w, float h)
        {
            if (toast == null || toast.N == null) return;
            var n = toast.N;
            float cy = h / 2;
            var semi = Ink.Semi(13.5f);
            string detail = Fmt.Visible(n.Detail);
            // Glyph, title and detail centred as one
            float tw = p.Measure(n.Title, semi), dw = detail.Length > 0 ? 14 + Math.Min(216, p.Measure(detail, Ink.Text(12.5f))) : 0;
            float lead = 11.5f * 2 + 8;
            float x = Math.Max(PillEnd, (w - (lead + tw + dw)) / 2);
            p.Circle(x + 11.5f, cy, 11.5f, Ink.A(p.T.Text, 0.12f));
            p.Icon(toast.Glyph, 12.5f, p.T.Text, x + 11.5f, cy);
            x += lead;
            p.Text(n.Title, semi, p.T.Text, x, cy, w - x - PillEnd + 2, StringAlignment.Near);
            if (detail.Length > 0)
            {
                float dx = x + tw + 14;
                p.Text(detail, Ink.Text(12.5f), p.T.Sub, dx, cy, Math.Min(216, w - dx - PillEnd), StringAlignment.Near);
            }
            AddHit(new RectangleF(0, 0, w, h), "info", () => { toast = null; OpenPanel(); });
        }

        void DrawDone(float w, float h)
        {
            var s = toast != null ? toast.S : null;
            if (s == null) return;
            float cy = h / 2;
            float k = (float)((DateTime.UtcNow - toast.Shown).TotalSeconds / 0.6);
            float pop = Anim.Reduced ? 1 : Pop(Ease.Clamp01(k * 1.6f));
            const float cx = CardEnd + 15, tx = CardEnd + 41;
            p.Circle(cx, cy, 15 * pop, p.T.Text);
            if (s.Failed) p.Cross(cx, cy, 13, p.T.Bg);
            else p.Check(cx, cy, 14, p.T.Bg, Anim.Reduced ? 1 : Ease.OutCubic(k - 0.15f));
            string title = (s.Failed ? Lang.T("Berhenti, ada galat · ") : Lang.T("Selesai · ")) + s.Project;
            string tail = AgentKind(s) + (s.TurnStartedUtc > DateTime.MinValue ? " · " + Duration(s.LastUtc - s.TurnStartedUtc) : "");
            float tw = p.Measure(tail, Ink.Small(11.5f));
            p.Text(title, Ink.Semi(13.5f), p.T.Text, tx, cy - 10, w - tx - CardEnd - tw - 10, StringAlignment.Near);
            TextEnd(tail, Ink.Small(11.5f), p.T.Sub, w - CardEnd, cy - 10, 2000);
            string recap = TurnRecap(s);
            string body = s.LastMessage.Length > 0 ? Fmt.Visible(Fmt.OneLine(s.LastMessage, 200)) : Lang.T("Menunggu balasanmu");
            // Waiting for the phone: how to take the terminal back instead
            if (Held(s)) { body = HeldHint; recap = ""; }
            p.Text(recap.Length > 0 ? recap + " · " + body : body, Ink.Text(12f), p.T.Sub, tx, cy + 10, w - tx - CardEnd, StringAlignment.Near);
            AddHit(new RectangleF(0, 0, w, h), "done", () => { toast = null; OpenPanel(); });
        }

        // Views: approval card (Tepi's DrawApprove)

        Approval Front { get { var list = br.M.Approvals; return list.Count > 0 ? list[0] : null; } }

        DateTime ShownAt(Approval a)
        {
            DateTime t;
            if (!shownAt.TryGetValue(a.Id, out t)) { t = DateTime.UtcNow; shownAt[a.Id] = t; }
            return t;
        }

        bool Arming()
        {
            var a = Front;
            return a != null && (DateTime.UtcNow - ShownAt(a)).TotalSeconds < ArmSeconds + 0.18;
        }

        static string ApproveText(Approval a) { return Fmt.Visible(a.Kind == "plan" && a.Plan.Length > 0 ? a.Plan : a.Detail); }

        static int ScrollMax(Approval a) { return a.Kind == "plan" ? 900 : 300; }

        float LineH { get { return Ink.Mono(12f).GetHeight(g); } }

        int ApproveLines(Approval a)
        {
            int n;
            if (lineCount.TryGetValue(a.Id, out n)) return n;
            int chars, lines;
            string t = ApproveText(a);
            if (t.Length == 0) lines = 1;
            else g.MeasureString(t, Ink.Mono(12f), new SizeF(ApproveW - 56, 1000000), measure, out chars, out lines);
            n = Math.Max(1, lines);
            lineCount[a.Id] = n;
            return n;
        }

        SizeF ApproveSize()
        {
            var a = Front;
            if (a == null) return new SizeF(ApproveW, 172);
            if (a.Kind == "question") return new SizeF(AskW, AskHeight(a));
            int total = ApproveLines(a), shown = Math.Min(total, ApproveMaxLines);
            return new SizeF(ApproveW, 64 + shown * LineH + 20 + (total > shown || a.Truncated ? 22 : 0) + 10 + 32 + 16);
        }

        bool ScrollApproval(int delta)
        {
            var a = Front;
            if (a == null || a.Kind == "question") return false;
            int total = ApproveLines(a), shown = Math.Min(total, ApproveMaxLines);
            if (total <= shown || total > ScrollMax(a)) return false;
            int step = delta / 40;
            if (step == 0) step = Math.Sign(delta);
            int at;
            scrollAt.TryGetValue(a.Id, out at);
            at = Math.Max(0, Math.Min(total - shown, at - step));
            scrollAt[a.Id] = at;
            // Reaching the end counts as having read it
            if (at >= total - shown) readAll.Add(a.Id);
            Kick();
            return true;
        }

        void DrawApprove(float w, float h)
        {
            var a = Front;
            if (a == null) return;
            if (a.Kind == "question") { DrawAsk(a, w, h); return; }
            bool plan = a.Kind == "plan";
            var shownUtc = ShownAt(a);
            bool armed = (DateTime.UtcNow - shownUtc).TotalSeconds >= ArmSeconds;
            int count = br.M.Approvals.Count;
            string who = a.Project + (a.Profile.Length > 0 ? " · " + a.Profile : "");
            if (count > 1) who = "1/" + count + " · " + who;
            p.Text(a.Agent + (plan ? Lang.T(" punya rencana") : Lang.T(" minta izin")), Ink.Semi(14.5f), p.T.Text, 28, 28, w - 204, StringAlignment.Near);
            p.TextRight(who, Ink.Small(11.5f), p.T.Sub, w - 28, 28);
            string label = Tools.Label(a.Tool);
            p.Text(label, Ink.Semi(12f), p.T.Text, 28, 51, 140, StringAlignment.Near);
            float lx = 28 + Math.Min(140, p.Measure(label, Ink.Semi(12f))) + 8;
            // Risk leads: it decides the answer
            if (a.Risk != null)
            {
                string risk = Lang.T("berisiko: ") + a.Risk;
                p.Text(risk, Ink.Semi(12f), p.T.Negative, lx, 51, w - lx - 20, StringAlignment.Near);
                lx += Math.Min(w - lx - 20, p.Measure(risk, Ink.Semi(12f)) + 10);
            }
            // Flags first: they change what runs
            if (a.Flags.Count > 0)
            {
                string flags = string.Join(" · ", a.Flags.ToArray());
                p.Text(flags, Ink.Semi(12f), p.T.Text, lx, 51, w - lx - 20, StringAlignment.Near);
                lx += Math.Min(w - lx - 20, p.Measure(flags, Ink.Semi(12f)) + 8);
            }
            p.Text(a.Note, Ink.Text(12f), p.T.Sub, lx, 51, w - lx - 20, StringAlignment.Near);

            // Whole command readable before allowing; long ones scroll
            int total = ApproveLines(a), shown = Math.Min(total, ApproveMaxLines), scroll;
            scrollAt.TryGetValue(a.Id, out scroll);
            bool clipped = total > shown, scrollable = clipped && total <= ScrollMax(a), seen = readAll.Contains(a.Id);
            float lineH = LineH;
            var box = new RectangleF(16, 64, w - 32, shown * lineH + 20);
            p.FillRound(box, 12, p.T.Fill);
            var inner = new RectangleF(box.X + 12, box.Y + 10, box.Width - 24, shown * lineH + 1);
            var st = g.Save();
            g.IntersectClip(inner);
            float top = scrollable ? scroll * lineH : 0;
            p.TextBox(ApproveText(a), Ink.Mono(12f), p.T.Text, new RectangleF(inner.X, inner.Y - top, inner.Width, (scrollable ? total : shown) * lineH + 1));
            g.Restore(st);
            if (scrollable)
            {
                float track = box.Height - 16, thumb = Math.Max(14, track * shown / total);
                float ty = box.Y + 8 + (track - thumb) * scroll / Math.Max(1, total - shown);
                p.FillRound(new RectangleF(box.Right - 6, ty, 3, thumb), 1.5f, p.T.Sub);
            }
            float y = box.Bottom + 10;
            if (a.Truncated)
            {
                p.Text(Lang.T("Terlalu panjang untuk island. Baca utuh di terminal."), Ink.Small(11.5f), p.T.Text, 28, y + 4, w - 48, StringAlignment.Near);
                y += 22;
            }
            else if (clipped && !seen)
            {
                string more = scrollable ? Lang.F("Gulir untuk membaca {0} baris lagi.", total - shown - scroll)
                                         : Lang.F("Masih ada {0} baris lagi. Baca utuh di terminal.", total - shown);
                p.Text(more, Ink.Small(11.5f), p.T.Text, 28, y + 4, w - 48, StringAlignment.Near);
                y += 22;
            }
            else if (clipped) y += 22;

            string allowText = plan ? Lang.T("Setujui rencana") : Lang.T("Izinkan"), denyText = plan ? Lang.T("Lanjut rencanakan") : Lang.T("Tolak");
            // "Similar" needs room: the other buttons get narrower
            bool offer = !plan && a.Similar != null;
            float allowW = plan ? Math.Max(112, p.Measure(allowText, Ink.Semi(13f)) + 28) : offer ? 100 : 112, denyW = plan ? Math.Max(92, p.Measure(denyText, Ink.Semi(13f)) + 28) : offer ? 80 : 92;
            float alwaysW = offer ? 72 : 84, similarW = offer ? Math.Max(76, p.Measure(Lang.T("Sejenis"), Ink.Semi(13f)) + 24) : 0;
            var allow = new RectangleF(w - 16 - allowW, y, allowW, 32);
            var deny = new RectangleF(allow.X - 8 - denyW, y, denyW, 32);
            var always = plan ? new RectangleF(deny.X - 8, y, 0, 32) : new RectangleF(deny.X - 8 - alwaysW, y, alwaysW, 32);
            var similar = offer ? new RectangleF(always.X - 8 - similarW, y, similarW, 32) : new RectangleF(always.X, y, 0, 32);
            // Unseen text is never allowed here
            bool locked = (clipped && !seen) || !armed || a.Truncated;
            float sa = Squish("allow", allow, 0.95f);
            if (locked)
            {
                p.StrokeRound(allow, 10, p.T.Faint, 1.2f);
                // Arming wait fills left to right
                float arm = clipped && !seen || a.Truncated ? 0 : Ease.Clamp01((float)(DateTime.UtcNow - shownUtc).TotalSeconds / (float)ArmSeconds);
                if (arm > 0 && !Anim.Reduced) p.FillRound(allow, 10, p.Split(allow.X, allow.Width, allow.X + allow.Width * Ease.InOutCubic(arm), Ink.A(p.T.Text, 0.16f * p.Alpha), Color.Transparent));
            }
            else
            {
                float lit = Ease.Clamp01(((float)(DateTime.UtcNow - shownUtc).TotalSeconds - (float)ArmSeconds) / 0.15f);
                p.FillRound(allow, 10, Pressed("allow") ? Ink.A(p.T.Text, 0.68f) : Ink.A(p.T.Text, (1 - 0.18f * HoverK("allow")) * (Anim.Reduced ? 1 : 0.16f + 0.84f * lit)));
            }
            p.TextCenter(allowText, Ink.Semi(13f), locked ? p.T.Faint : p.T.Bg, allow.X + allow.Width / 2, allow.Y + 16);
            Unsquish(allow, sa);
            float sd = Squish("deny", deny, 0.95f);
            if (HoverK("deny") > 0 || Pressed("deny")) p.FillRound(deny, 10, SoftFill("deny"));
            p.StrokeRound(deny, 10, p.T.Sub, 1.2f);
            p.TextCenter(denyText, Ink.Semi(13f), p.T.Text, deny.X + deny.Width / 2, deny.Y + 16);
            Unsquish(deny, sd);
            bool once = locked || a.Risk != null || plan || a.Truncated;
            if (!plan)
            {
                float sw2 = once ? 1 : Squish("always", always, 0.95f);
                if (!once && (HoverK("always") > 0 || Pressed("always"))) p.FillRound(always, 10, SoftFill("always"));
                p.StrokeRound(always, 10, once ? p.T.Faint : p.T.Sub, 1.2f);
                p.TextCenter(Lang.T("Selalu"), Ink.Semi(13f), once ? p.T.Faint : p.T.Text, always.X + always.Width / 2, always.Y + 16);
                Unsquish(always, sw2);
            }
            // Same tool and pattern for 10 minutes, this session only
            if (offer)
            {
                float sw3 = once ? 1 : Squish("similar", similar, 0.95f);
                if (!once && (HoverK("similar") > 0 || Pressed("similar"))) p.FillRound(similar, 10, SoftFill("similar"));
                p.StrokeRound(similar, 10, once ? p.T.Faint : p.T.Sub, 1.2f);
                p.TextCenter(Lang.T("Sejenis"), Ink.Semi(13f), once ? p.T.Faint : p.T.Text, similar.X + similar.Width / 2, similar.Y + 16);
                Unsquish(similar, sw3);
            }
            var term = new RectangleF(16, y, (offer ? similar.X : always.X) - 8 - 16, 32);
            if (HoverK("term") > 0 || Pressed("term")) p.FillRound(term, 10, SoftFill("term"));
            p.Icon(Ink.IcoTerminal, 12f, p.T.Sub, term.X + 17.2f, term.Y + 16);
            // Narrow: icon only
            if (term.Width - 33 >= p.Measure(Lang.T("Terminal"), Ink.Small(12f)))
                p.Text(Lang.T("Terminal"), Ink.Small(12f), (clipped && !scrollable) || a.Truncated ? p.T.Text : SoftInk("term"), term.X + 31.2f, term.Y + 16, term.Width - 33, StringAlignment.Near);
            int id = a.Id;
            if (!locked) AddHit(allow, "allow", () => { if (plan) br.M.Answer(id, null); else br.M.Decide(id, "allow"); });
            if (!once) AddHit(always, "always", () => br.M.AllowAlways(id));
            if (!once && offer) AddHit(similar, "similar", () => br.M.AllowSimilar(id));
            // Plan: optional feedback, sent as the reason to keep planning (as Tepi)
            AddHit(deny, "deny", () => { if (plan) PlanFeedback(a); else br.M.Decide(id, "deny"); });
            AddHit(new RectangleF(14, y, term.Right - 14, 32), "term", () => br.M.Decide(id, null));
        }

        // Views: question card (Tepi's DrawAsk)

        static AskQuestion AskPage(Approval a)
        {
            a.Page = Math.Max(0, Math.Min(a.Questions.Count - 1, a.Page));
            return a.Questions[a.Page];
        }

        float AskQuestionH(AskQuestion q)
        {
            var f = Ink.Text(13.5f);
            float lh = f.GetHeight(g);
            float h = p.WrapHeight(Fmt.Visible(q.Question), f, AskW - 56);
            return Math.Min(Math.Max(lh, h), lh * AskQuestionLines);
        }

        static float AskOptionH(AskOption o) { return o.Description.Length > 0 ? 46 : 34; }

        float AskHeight(Approval a)
        {
            if (a.Questions == null || a.Questions.Count == 0) return 172;
            var q = AskPage(a);
            float y = AskTop + AskQuestionH(q) + 12;
            foreach (var o in q.Options) y += AskOptionH(o) + 6;
            return y + AskOtherH + 12 + 32 + 16;
        }

        void DrawAsk(Approval a, float w, float h)
        {
            if (a.Questions == null || a.Questions.Count == 0) return;
            bool armed = (DateTime.UtcNow - ShownAt(a)).TotalSeconds >= ArmSeconds;
            var q = AskPage(a);
            int n = a.Questions.Count, page = a.Page;
            while (a.Picked.Count < n) a.Picked.Add(new List<int>());
            while (a.Other.Count < n) a.Other.Add("");
            var picked = a.Picked[page];
            string other = a.Other[page];
            int count = br.M.Approvals.Count;
            string who = a.Project + (a.Profile.Length > 0 ? " · " + a.Profile : "");
            if (count > 1) who = "1/" + count + " · " + who;
            p.Text(a.Agent + Lang.T(" bertanya"), Ink.Semi(14.5f), p.T.Text, 28, 28, w - 204, StringAlignment.Near);
            p.TextRight(who, Ink.Small(11.5f), p.T.Sub, w - 28, 28);

            string head = q.Header.Length > 0 ? q.Header : Lang.T("Pertanyaan");
            float pagerW = n > 1 ? 86 : 0;
            p.Text(head, Ink.Semi(12f), p.T.Text, 28, 51, Math.Min(200, w - 56 - pagerW), StringAlignment.Near);
            float lx = 28 + Math.Min(200, p.Measure(head, Ink.Semi(12f))) + 8;
            p.Text(q.Multi ? Lang.T("pilih beberapa") : Lang.T("pilih satu"), Ink.Text(12f), p.T.Sub, lx, 51, w - lx - 28 - pagerW, StringAlignment.Near);
            if (n > 1)
            {
                var prev = new RectangleF(w - 28 - pagerW, 40, 24, 22);
                var next = new RectangleF(w - 28 - 24, 40, 24, 22);
                if (page > 0 && (HoverK("askPrev") > 0 || Pressed("askPrev"))) p.FillRound(prev, 8, SoftFill("askPrev"));
                if (page < n - 1 && (HoverK("askNext") > 0 || Pressed("askNext"))) p.FillRound(next, 8, SoftFill("askNext"));
                p.TextCenter("‹", Ink.Semi(14f), page > 0 ? p.T.Text : p.T.Faint, prev.X + 12, 51);
                p.TextCenter((page + 1) + "/" + n, Ink.Small(11.5f), p.T.Sub, (prev.Right + next.X) / 2, 51);
                p.TextCenter("›", Ink.Semi(14f), page < n - 1 ? p.T.Text : p.T.Faint, next.X + 12, 51);
                if (page > 0) AddHit(prev, "askPrev", () => { a.Page--; Kick(); });
                if (page < n - 1) AddHit(next, "askNext", () => { a.Page++; Kick(); });
            }

            float qh = AskQuestionH(q);
            var st = g.Save();
            g.IntersectClip(new RectangleF(28, AskTop - 2, w - 56, qh + 4));
            p.TextBox(Fmt.Visible(q.Question), Ink.Text(13.5f), p.T.Text, new RectangleF(28, AskTop, w - 56, qh + 60));
            g.Restore(st);

            float y = AskTop + qh + 12;
            for (int i = 0; i < q.Options.Count; i++)
            {
                var o = q.Options[i];
                var r = new RectangleF(16, y, w - 32, AskOptionH(o));
                int at = i;
                AskRow(r, "askOpt" + i, Fmt.Visible(o.Label), Fmt.Visible(o.Description), picked.Contains(i), q.Multi, () => AskPick(a, at));
                y += r.Height + 6;
            }
            var or = new RectangleF(16, y, w - 32, AskOtherH);
            AskRow(or, "askOther", other.Length > 0 ? Lang.T("Lainnya: ") + other : Lang.T("Lainnya…"), "", other.Length > 0, q.Multi, () => AskOther(a));
            y += AskOtherH + 12;

            bool last = page == n - 1;
            bool ready = last ? AgentAsk.Answers(a) != null : AgentAsk.Value(q, picked, other) != null;
            bool locked = !ready || (last && !armed);
            var send = new RectangleF(w - 16 - 112, y, 112, 32);
            var deny = new RectangleF(send.X - 8 - 92, y, 92, 32);
            float ss = Squish("askSend", send, 0.95f);
            if (locked) p.StrokeRound(send, 10, p.T.Faint, 1.2f);
            else p.FillRound(send, 10, Pressed("askSend") ? Ink.A(p.T.Text, 0.68f) : Ink.A(p.T.Text, 1 - 0.18f * HoverK("askSend")));
            p.TextCenter(last ? Lang.T("Kirim") : Lang.T("Lanjut"), Ink.Semi(13f), locked ? p.T.Faint : p.T.Bg, send.X + send.Width / 2, send.Y + 16);
            Unsquish(send, ss);
            float sd = Squish("deny", deny, 0.95f);
            if (HoverK("deny") > 0 || Pressed("deny")) p.FillRound(deny, 10, SoftFill("deny"));
            p.StrokeRound(deny, 10, p.T.Sub, 1.2f);
            p.TextCenter(Lang.T("Tolak"), Ink.Semi(13f), p.T.Text, deny.X + deny.Width / 2, deny.Y + 16);
            Unsquish(deny, sd);
            var term = new RectangleF(16, y, deny.X - 8 - 16, 32);
            if (HoverK("term") > 0 || Pressed("term")) p.FillRound(term, 10, SoftFill("term"));
            p.Icon(Ink.IcoTerminal, 12f, p.T.Sub, term.X + 17.2f, term.Y + 16);
            p.Text(Lang.T("Jawab di terminal"), Ink.Small(12f), SoftInk("term"), term.X + 31.2f, term.Y + 16, term.Width - 33, StringAlignment.Near);
            int id = a.Id;
            if (!locked)
                AddHit(send, "askSend", () =>
                {
                    if (!last) { a.Page++; Kick(); return; }
                    var answers = AgentAsk.Answers(a);
                    if (answers != null) br.M.Answer(id, answers);
                });
            AddHit(deny, "deny", () => br.M.Decide(id, "deny"));
            AddHit(term, "term", () => br.M.Decide(id, null));
        }

        // One option: radio or checkbox, label, description
        void AskRow(RectangleF r, string id, string label, string desc, bool on, bool multi, Action act)
        {
            float sq = Squish(id, r, 0.98f);
            p.FillRound(r, 12, Pressed(id) ? p.T.FillHover : Ink.Mix(p.T.Fill, p.T.FillHover, HoverK(id)));
            if (on) p.StrokeRound(r, 12, p.T.Text, 1.4f);
            float cx = r.X + 20, cy = desc.Length > 0 ? r.Y + 16 : r.Y + r.Height / 2;
            var mark = new RectangleF(cx - 7, cy - 7, 14, 14);
            if (multi)
            {
                if (on) { p.FillRound(mark, 4, p.T.Text); p.Check(cx, cy, 10, p.T.Bg, 1); }
                else p.StrokeRound(mark, 4, p.T.Sub, 1.4f);
            }
            else
            {
                p.StrokeRound(mark, 7, on ? p.T.Text : p.T.Sub, 1.4f);
                if (on) p.Circle(cx, cy, 3.6f, p.T.Text);
            }
            p.Text(label, Ink.Semi(13f), p.T.Text, r.X + 38, cy, r.Width - 50, StringAlignment.Near);
            if (desc.Length > 0) p.Text(desc, Ink.Small(11.5f), p.T.Sub, r.X + 38, cy + 17, r.Width - 50, StringAlignment.Near);
            Unsquish(r, sq);
            AddHit(r, id, act);
        }

        void AskPick(Approval a, int i)
        {
            var q = AskPage(a);
            var list = a.Picked[a.Page];
            if (q.Multi) { if (!list.Remove(i)) list.Add(i); }
            else
            {
                list.Clear();
                list.Add(i);
                a.Other[a.Page] = "";
            }
            Kick();
        }

        KitPrompt askLine;

        // "Keep planning": a small box for what to change; empty is fine
        void PlanFeedback(Approval a)
        {
            int id = a.Id;
            if (askLine != null && !askLine.IsDisposed) askLine.Close();
            askLine = new KitPrompt(Lang.T("Apa yang perlu diubah? (boleh kosong)"), "", Lang.T("Lanjut rencanakan"), text => br.M.PlanFeedback(id, text));
            askLine.Show();
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            int x = Math.Max(area.X, Math.Min(area.Right - askLine.Width, Cursor.Position.X - askLine.Width / 2));
            int y = Math.Max(area.Y, Math.Min(area.Bottom - askLine.Height, Cursor.Position.Y + 24));
            askLine.Location = new Point(x, y);
            askLine.Activate();
        }

        // "Other": free text, replaces the pick in single-select
        void AskOther(Approval a)
        {
            var q = AskPage(a);
            int page = a.Page;
            if (askLine != null && !askLine.IsDisposed) askLine.Close();
            askLine = new KitPrompt(Lang.T("Jawaban lain"), a.Other[page], Lang.T("Pakai"), text =>
            {
                if (!br.M.Approvals.Contains(a)) return;
                a.Other[page] = AgentAsk.Clean(text);
                if (!q.Multi && a.Other[page].Length > 0) a.Picked[page].Clear();
                Kick();
            });
            askLine.Show();
            // Under the pointer, inside the screen
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            int x = Math.Max(area.X, Math.Min(area.Right - askLine.Width, Cursor.Position.X - askLine.Width / 2));
            int y = Math.Max(area.Y, Math.Min(area.Bottom - askLine.Height, Cursor.Position.Y + 24));
            askLine.Location = new Point(x, y);
            askLine.Activate();
        }

        // Views: agents panel (Tepi's DrawAgentsPage)

        string Linked()
        {
            if ((DateTime.UtcNow - linkedAt).TotalSeconds < 5) return linked;
            linkedAt = DateTime.UtcNow;
            var names = new List<string>();
            try { foreach (var a in br.Agents()) if (a.Linked) names.Add(a.Label); }
            catch (Exception ex) { Log.Write("island agents: " + ex.Message); }
            linked = string.Join(", ", names.ToArray());
            return linked;
        }

        static float RowH(AgentSession s, int queued) { return 56 + queued * 24; }

        float PanelContentH()
        {
            float h = 0;
            foreach (var s in br.M.Sessions) h += RowH(s, br.M.QueueOf(s).Count);
            return h;
        }

        string PanelError { get { return br.HubError ?? (br.Link != null ? br.Link.Error : null); } }

        float PanelHeight()
        {
            var list = br.M.Sessions;
            if (list.Count == 0 || br.HubError != null) return 252;
            return Math.Min(PanelMaxH, PanelTop - 1 + PanelContentH() + 9 + (PanelError != null ? 24 : 0));
        }

        void DrawPanel(float w, float h)
        {
            // Header: one tab, phone chip, settings
            string tab = Lang.T("Agen");
            float tw = p.Measure(tab, Ink.Semi(12.5f)) + 28;
            var tabR = new RectangleF(PageEdge + 4, TabY, tw, TabH);
            p.FillRound(tabR, TabH / 2, p.T.Fill);
            p.TextCenter(tab, Ink.Semi(12.5f), p.T.Text, tabR.X + tabR.Width / 2, tabR.Y + TabH / 2);
            var gear = new RectangleF(w - PageEdge - 4 - TabH, TabY, TabH, TabH);
            float gs = Squish("gear", gear, 0.9f);
            if (HoverK("gear") > 0 || Pressed("gear")) p.FillRound(gear, TabH / 2, SoftFill("gear"));
            p.Icon('\uE713', 13f, SoftInk("gear"), gear.X + TabH / 2, gear.Y + TabH / 2);
            Unsquish(gear, gs);
            AddHit(gear, "gear", () => OpenPrefs("agents"));
            string phone = !Paired ? Lang.T("Pasangkan HP") : Online ? Lang.T("HP tersambung") : Lang.T("HP terputus");
            float cw = p.Measure(phone, Ink.Small(11.5f)) + 40;
            var chip = new RectangleF(gear.X - 6 - cw, TabY, cw, TabH);
            float cs = Squish("phone", chip, 0.95f);
            if (HoverK("phone") > 0 || Pressed("phone")) p.FillRound(chip, TabH / 2, SoftFill("phone"));
            p.Icon('\uE8EA', 12f, Online ? p.T.Text : p.T.Sub, chip.X + 17, chip.Y + TabH / 2);
            p.Text(phone, Ink.Small(11.5f), SoftInk("phone"), chip.X + 29, chip.Y + TabH / 2, cw - 32, StringAlignment.Near);
            Unsquish(chip, cs);
            AddHit(chip, "phone", () => { if (!Paired) StartWizard(); else OpenPrefs("akun"); });
            // Claude plan usage (status line): between the tab and the phone chip
            string quota = QuotaText(br.M.Quota, false);
            if (quota.Length > 0)
            {
                float qx = tabR.Right + 12, room = chip.X - 10 - qx;
                if (room > 60) p.Text(quota, Ink.Small(11.5f), p.T.Sub, qx, tabR.Y + TabH / 2, room, StringAlignment.Near);
            }

            if (br.HubError != null)
            {
                float hy = Empty(w, Ink.IcoTerminal, Lang.T("Server hook mati"), br.HubError, true, h);
                Button(new RectangleF(w / 2 - 80, hy, 160, 34), "agentPort", Lang.T("Pengaturan"), false, true, () => OpenPrefs("agents"));
                return;
            }
            var list = br.M.Sessions;
            if (list.Count == 0)
            {
                string l = Linked();
                float ay = Empty(w, Ink.IcoTerminal, Lang.T("Belum ada sesi agen"), l.Length > 0 ? Lang.T("Terhubung: ") + l : Lang.T("Belum terhubung"), l.Length == 0, h);
                if (l.Length == 0) Button(new RectangleF(w / 2 - 80, ay, 160, 34), "agentLink", Lang.T("Hubungkan agen"), true, true, () => OpenPrefs("agents"));
                return;
            }
            string err = PanelError;
            float foot = err != null ? 24 : 0;
            var area = new RectangleF(10, PanelTop - 1, w - 20, h - PanelTop - 9 - foot);
            float contentH = PanelContentH();
            float maxScroll = Math.Max(0, contentH - area.Height);
            if (agentScroll.Target > maxScroll) agentScroll.Target = maxScroll;
            var st = g.Save();
            g.IntersectClip(area);
            float y = area.Y - Math.Min(agentScroll.Value, maxScroll);
            for (int i = 0; i < list.Count; i++)
            {
                var s = list[i];
                var queue = br.M.QueueOf(s);
                float rowH = RowH(s, queue.Count);
                float top = y;
                y += rowH;
                if (top + rowH < area.Top || top > area.Bottom) continue;
                DrawAgentRow(s, queue, w, top, rowH, i < list.Count - 1, area);
            }
            g.Restore(st);
            if (err != null) p.Text(err, Ink.Small(11f), p.T.Negative, PageText, h - 9 - 12, w - 2 * PageText, StringAlignment.Near);
        }

        float Empty(float w, char glyph, string title, string detail, bool button, float foot)
        {
            var df = Ink.Text(12.5f);
            bool one = p.Measure(detail, df) <= PanelW - 96;
            float head = TabY + TabH;
            float tall = button ? 136 : detail.Length == 0 ? 47.3f : one ? 69.5f : 86;
            float top = (head + foot - tall) / 2;
            p.Icon(glyph, 20f, p.T.Sub, w / 2, top + 10);
            p.TextCenter(title, Ink.Semi(15f), p.T.Text, w / 2, top + 42);
            if (one) p.TextCenter(detail, df, p.T.Sub, w / 2, top + 65.1f);
            else p.TextBox(detail, df, p.T.Sub, new RectangleF(48, top + 56, w - 96, 38), StringAlignment.Center);
            return top + 102;
        }

        void DrawAgentRow(AgentSession s, List<QueueItem> queue, float w, float y, float rowH, bool divider, RectangleF area)
        {
            float cy = y + 28;
            float right = w - PageText;
            var row = new RectangleF(PageEdge, y + 3, w - 2 * PageEdge, rowH - 6);
            DrawStateMark(s, PageText + 10, cy);
            var semi = Ink.Semi(13.5f);
            string project = s.Project.Length > 0 ? s.Project : "—";
            p.Text(project, semi, p.T.Text, 60, cy - 10, 220, StringAlignment.Near);
            float px = 60 + Math.Min(220, p.Measure(project, semi)) + 8;
            // Kind, model (status line) and profile; context bar left of the state word
            var u = br.M.UsageOf(s.Id);
            string word = StateWord(s);
            var sf = Ink.Small(11f);
            float ww = p.Measure(word, sf);
            // "Opus · 7h 18% · ctx 63%": the model gives way first
            float kindMax = Math.Max(40, Math.Min(220, right - ww - 12 - px - UsageTailW(u, sf)));
            DrawUsage(px, cy - 9.5f, KindModel(s, u) + (s.Profile.Length > 0 ? " · " + s.Profile : ""), u, sf, kindMax);
            TextEnd(word, sf, p.T.Sub, right, cy - 10, 2000);
            string meta = queue.Count > 0 ? Lang.F("{0} antre", queue.Count) : "";
            var mf = Ink.Small(11f);
            float lineW = right - 60 - (meta.Length > 0 ? p.Measure(meta, mf) + 12 : 0);
            if (meta.Length > 0) TextEnd(meta, mf, p.T.Hint, right, cy + 10, 2000);
            string line;
            if (s.Idle) line = queue.Count > 0 ? Lang.T("diam — dikirim saat sesi dipakai lagi") : s.Activity;
            else if (Held(s)) line = HeldLine(s) + " · " + HeldHint;
            else if ((s.State == AgentState.Done || s.State == AgentState.Ended) && s.LastMessage.Length > 0) line = Fmt.Visible(Fmt.OneLine(s.LastMessage, 200));
            else line = AgentLine(s);
            if (s.State == AgentState.Done || s.Idle) p.Text(line, Ink.Text(12f), p.T.Sub, 60, cy + 10, lineW, StringAlignment.Near);
            else p.Text(line, Ink.Mono(11.5f), p.T.Sub, 60, cy + 10, lineW, StringAlignment.Near);
            // Phone commands waiting for this session; × drops one
            float qy = y + 56;
            foreach (var q in queue)
            {
                float qc = qy + 10;
                p.Text("↳ " + Fmt.Visible(Fmt.OneLine(q.Text, 120)), Ink.Small(11.5f), p.T.Sub, 60, qc, right - 60 - 30, StringAlignment.Near);
                var x = new RectangleF(right - 22, qc - 11, 22, 22);
                string xid = "q" + q.Id;
                if (HoverK(xid) > 0 || Pressed(xid)) p.FillRound(x, 11, SoftFill(xid));
                p.Symbol(Sym.Xmark, x.X + 11, x.Y + 11, 8, Hover(xid) ? p.T.Negative : p.T.Faint);
                int qid = q.Id;
                if (area.Contains(x.X + 11, x.Y + 11)) AddHit(x, xid, () => br.M.QueueCancel(qid));
                qy += 24;
            }
            if (divider) g.DrawLine(p.P(p.T.Line, 1f), 60, y + rowH - 0.5f, right, y + rowH - 0.5f);
        }

        void DrawStateMark(AgentSession s, float cx, float cy)
        {
            switch (s.State)
            {
                case AgentState.Working: CalmSpinner(cx, cy, 8f, p.T.Text); break;
                case AgentState.Waiting: p.Icon(Ink.IcoTerminal, 14f, p.T.Text, cx, cy); break;
                case AgentState.Done:
                    p.Circle(cx, cy, 10, p.T.Text);
                    if (s.Failed) p.Cross(cx, cy, 9, p.T.Bg);
                    else p.Check(cx, cy, 10, p.T.Bg, 1);
                    break;
                case AgentState.Ready: g.DrawEllipse(p.P(s.Dormant ? p.T.Faint : p.T.Sub, 1.6f), cx - 8, cy - 8, 16, 16); break;
                default: g.DrawLine(p.P(p.T.Faint, 2f), cx - 6, cy, cx + 6, cy); break;
            }
        }

        static string StateWord(AgentSession s)
        {
            // Restored or found at start: no hook yet
            if (s.Idle) return Lang.T("diam");
            switch (s.State)
            {
                case AgentState.Working: return Lang.T("bekerja · ") + Duration(DateTime.UtcNow - (s.TurnStartedUtc > DateTime.MinValue ? s.TurnStartedUtc : s.StartedUtc));
                case AgentState.Waiting: return Lang.T("menunggu izin");
                case AgentState.Done: return Lang.T("selesai · ") + Fmt.Ago(s.LastUtc);
                case AgentState.Ready: return Lang.T("siap");
            }
            return Lang.T("ditutup · ") + Fmt.Ago(s.LastUtc);
        }

        void OpenPanel()
        {
            panel = true;
            entered = pointerOver;
            panelSince = DateTime.UtcNow;
            toast = null;
            Kick();
        }

        public void TogglePanel()
        {
            if (panel) { panel = false; Kick(); return; }
            OpenPanel();
        }

        // Wizard, in Tepi's card look; everything centred

        public void StartWizard()
        {
            panel = false;
            // No relay yet: the team invite code first (IslandInvite.cs), then the QR
            if (StartInvite()) return;
            wizard = 1;
            wizardNote = "";
            NewCode();
            Kick();
        }

        void NewCode()
        {
            if (br.Link == null) return;
            string code;
            string link = br.NewPairLink(out code);
            pairCode = code;
            try { qr = Qr.Encode(link); }
            catch (Exception ex) { Log.Write("qr: " + ex.Message); qr = null; }
        }

        void OnPaired()
        {
            if (wizard == 1 || wizard == WizInvite) ToAgents();
            Kick();
        }

        void ToAgents()
        {
            wizard = 2;
            wizardNote = "";
            rows = br.Agents();
            Kick();
        }

        void CloseWizard()
        {
            wizard = 0;
            br.C.WizardDone = true;
            br.C.Save();
            Kick();
        }

        float Wiz1Height() { return 330 + (PanelError != null ? 20 : 0) + 32 + 22; }

        void DrawWiz1(float w, float h)
        {
            p.TextCenter(Lang.T("Pasangkan HP"), Ink.Semi(14.5f), p.T.Text, w / 2, 28);
            p.TextCenter(Lang.T("Pindai dengan app Agent Bridge di HP"), Ink.Small(11.5f), p.T.Sub, w / 2, 48);
            const float size = 200;
            var box = new RectangleF((w - size) / 2, 66, size, size);
            p.FillRound(box, 14, Color.White);
            if (qr != null)
            {
                int n = qr.GetLength(0);
                float m = (float)Math.Floor((size - 24) / n * scale) / scale;
                float side = m * n, x0 = box.X + (size - side) / 2, y0 = box.Y + (size - side) / 2;
                var old = g.SmoothingMode;
                g.SmoothingMode = SmoothingMode.None;
                var ink = p.B(Color.Black);
                for (int i = 0; i < n; i++)
                    for (int j = 0; j < n; j++)
                        if (qr[i, j]) g.FillRectangle(ink, x0 + j * m, y0 + i * m, m + 0.02f, m + 0.02f);
                g.SmoothingMode = old;
            }
            float y = box.Bottom + 20;
            p.TextCenter(pairCode ?? "", Ink.Mono(15f), p.T.Text, w / 2, y);
            y += 22;
            int left = br.Link == null ? 0 : Math.Max(0, (int)(br.Link.CodeUntilUtc - DateTime.UtcNow).TotalSeconds);
            string how = br.RelayUsable ? Lang.T("Relay") + ": " + br.RelayStatus : Lang.T("HP harus di Wi-Fi yang sama");
            p.TextCenter(Lang.F("Berlaku {0}:{1:00}", left / 60, left % 60) + "  ·  " + how, Ink.Small(11f), p.T.Sub, w / 2, y);
            y += 18;
            string err = PanelError;
            if (err != null) { p.Text(err, Ink.Small(11f), p.T.Negative, w / 2, y, w - 56, StringAlignment.Center); y += 20; }
            y += 6;
            CenterButtons(w, y, Lang.T("Lewati"), "wizSkip", false, true, (Action)ToAgents, Lang.T("Tutup"), "wizClose", false, true, (Action)CloseWizard);
        }

        float Wiz2Height()
        {
            int n = 0;
            if (rows != null) foreach (var a in rows) if (a.Present || a.Id == "claude") n++;
            return 66 + Math.Max(1, n) * 46 + (wizardNote.Length > 0 ? 40 : 0) + 10 + 32 + 16;
        }

        void DrawWiz2(float w, float h)
        {
            p.TextCenter(Lang.T("Hubungkan agen"), Ink.Semi(14.5f), p.T.Text, w / 2, 28);
            p.TextCenter(Lang.T("Agen yang ditemukan di PC ini"), Ink.Small(11.5f), p.T.Sub, w / 2, 48);
            float y = 66;
            bool any = false, todo = false;
            if (rows != null)
                foreach (var a in rows)
                {
                    if (!a.Present && a.Id != "claude") continue;
                    any |= a.Present;
                    todo |= a.Present && !a.Linked;
                    var row = new RectangleF(16, y, w - 32, 40);
                    p.FillRound(row, 12, p.T.Fill);
                    p.Icon(Ink.IcoTerminal, 13f, a.Present ? p.T.Text : p.T.Faint, row.X + 20, row.Y + 20);
                    p.Text(a.Label, Ink.Semi(13f), a.Present ? p.T.Text : p.T.Faint, row.X + 40, row.Y + 20, row.Width - 170, StringAlignment.Near);
                    string st = !a.Present ? Lang.T("tidak ada") : a.Linked ? Lang.T("terhubung") : Lang.T("belum");
                    TextEnd(st, Ink.Small(11.5f), a.Linked ? p.T.Text : p.T.Sub, row.Right - 16, row.Y + 20, 120);
                    y += 46;
                }
            if (!any) { p.TextCenter(Lang.T("Tidak ada agen ditemukan"), Ink.Text(12.5f), p.T.Sub, w / 2, y + 14); if (rows == null || rows.Count == 0) y += 46; }
            if (wizardNote.Length > 0) { p.TextBox(wizardNote, Ink.Small(11.5f), p.T.Negative, new RectangleF(28, y + 2, w - 56, 36), StringAlignment.Center); y += 40; }
            y = h - 16 - 32;
            if (todo) CenterButtons(w, y, Lang.T("Hubungkan semua"), "wizAll", true, true, (Action)ConnectAll, Lang.T("Lewati"), "wizSkip2", false, true, (Action)Finish);
            else CenterButtons(w, y, Lang.T("Lanjut"), "wizNext", true, true, (Action)Finish, Lang.T("Lewati"), "wizSkip2", false, true, (Action)Finish);
        }

        void ConnectAll()
        {
            string err;
            br.ConnectAll(out err);
            rows = br.Agents();
            linkedAt = DateTime.MinValue;
            if (err != null) { wizardNote = err; Kick(); return; }
            Finish();
        }

        void Finish()
        {
            wizard = 3;
            wizardCloseAt = DateTime.UtcNow.AddSeconds(5);
            wizardShown = DateTime.UtcNow;
            Kick();
        }
        DateTime wizardShown;

        void DrawWiz3(float w, float h)
        {
            float cy = h / 2;
            float k = (float)((DateTime.UtcNow - wizardShown).TotalSeconds / 0.6);
            float pop = Anim.Reduced ? 1 : Pop(Ease.Clamp01(k * 1.6f));
            const float cx = CardEnd + 15, tx = CardEnd + 41;
            p.Circle(cx, cy, 15 * pop, p.T.Text);
            p.Check(cx, cy, 14, p.T.Bg, Anim.Reduced ? 1 : Ease.OutCubic(k - 0.15f));
            p.Text(Lang.T("Siap dipakai"), Ink.Semi(13.5f), p.T.Text, tx, cy - 10, w - tx - CardEnd, StringAlignment.Near);
            var names = new List<string>();
            if (rows != null) foreach (var a in rows) if (a.Linked) names.Add(a.Label);
            string s = (Paired ? Lang.T("HP dipasangkan") : Lang.T("HP belum dipasangkan")) + (names.Count > 0 ? " · " + string.Join(", ", names.ToArray()) : "");
            p.Text(s, Ink.Text(12f), p.T.Sub, tx, cy + 10, w - tx - CardEnd, StringAlignment.Near);
            AddHit(new RectangleF(0, 0, w, h), "wizDone", CloseWizard);
        }

        // News from the manager

        void OnChanged()
        {
            var cfg = br.C;
            var seen = new HashSet<string>();
            foreach (var s in br.M.Sessions)
            {
                seen.Add(s.Id);
                AgentState was;
                bool known = lastState.TryGetValue(s.Id, out was);
                lastState[s.Id] = s.State;
                if (!known || s.State != AgentState.Done || (was != AgentState.Working && was != AgentState.Waiting)) continue;
                if (current != View.Panel) doneUnseen++;
                if (cfg.ToastOn && cfg.DoneToast && current != View.Panel)
                    toast = new Toast { V = View.Done, S = s, Shown = DateTime.UtcNow, Until = DateTime.UtcNow.AddSeconds(6) };
                if (cfg.SoundOn) Play(SystemSounds.Asterisk);
                // Back to idle: a smile, or a sad face for a failed turn
                EyesReact(EyeMood.Happy, 0, s.Failed);
            }
            foreach (var id in new List<string>(lastState.Keys)) if (!seen.Contains(id)) lastState.Remove(id);
            var asks = br.M.Approvals;
            if (asks.Count > lastAsks && cfg.SoundOn) Play(SystemSounds.Exclamation);
            if (asks.Count > lastAsks) EyesReact(EyeMood.Surprised, 0);
            QuotaMood();
            lastAsks = asks.Count;
            // Forget cards that are gone
            var live = new HashSet<int>();
            foreach (var a in asks) live.Add(a.Id);
            foreach (var id in new List<int>(shownAt.Keys)) if (!live.Contains(id)) { shownAt.Remove(id); lineCount.Remove(id); scrollAt.Remove(id); readAll.Remove(id); }
            Kick();
        }

        static void Play(SystemSound s)
        {
            try { s.Play(); } catch (Exception) { }
        }

        void OnNote(Note n)
        {
            if (n.Kind == "ask") { Kick(); return; }
            if (!br.C.ToastOn) { Kick(); return; }
            EyesReact(EyeMood.Glance, 1);
            char glyph = n.Kind == "delivered" ? '\uE8C8' : n.Kind == "similar" ? Ink.IcoTimer : '\uE8EA';
            toast = new Toast { V = View.Info, N = n, Glyph = glyph, Shown = DateTime.UtcNow, Until = DateTime.UtcNow.AddSeconds(4) };
            Kick();
        }

        // Mouse

        string HitAt(PointF pt)
        {
            for (int i = hits.Count - 1; i >= 0; i--) if (hits[i].R.Contains(pt)) return hits[i].Id;
            return null;
        }

        bool InShape(PointF pt) { return InShell(pt); }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            // Dragged sideways: follows the pointer, no hover or click
            if (DragMove()) return;
            mouse = new PointF(e.X / scale, e.Y / scale);
            bool over = InShape(mouse);
            string hk = over ? HitAt(mouse) : null;
            bool changed = hk != hoverKey || over != pointerOver;
            hoverKey = hk;
            if (over != pointerOver) { pointerOver = over; if (over) Entered(); else PointerLeft(); }
            // Resting on the pill opens the panel (Tepi: 330 ms)
            if (over && (current == View.Idle || current == View.Agent) && !panel) { hoverTimer.Stop(); hoverTimer.Start(); }
            if (changed) Kick();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            mouse = new PointF(-1, -1);
            hoverKey = null;
            pressKey = null;
            if (pointerOver) { pointerOver = false; PointerLeft(); }
            Kick();
        }

        void Entered()
        {
            leaveTimer.Stop();
            if (panel) entered = true;
        }

        void PointerLeft()
        {
            hoverTimer.Stop();
            if (panel && entered) { leaveTimer.Stop(); leaveTimer.Start(); }
        }

        void HoverOpen()
        {
            if (!pointerOver || panel || (current != View.Idle && current != View.Agent)) return;
            panel = true;
            entered = true;
            panelSince = DateTime.UtcNow;
            Kick();
        }

        void LeaveClose()
        {
            if (pointerOver || !panel) return;
            panel = false;
            // Closed by leaving: straight back into the notch
            miniPeek = false;
            Kick();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            hoverTimer.Stop();
            pressKey = hoverKey;
            if (InShape(new PointF(e.X / scale, e.Y / scale))) DragDown();
            Kick();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            if (DragUp()) { pressKey = null; return; }
            var pt = new PointF(e.X / scale, e.Y / scale);
            string down = pressKey;
            pressKey = null;
            for (int i = hits.Count - 1; i >= 0; i--)
                if (hits[i].R.Contains(pt))
                {
                    if (hits[i].Id != down) break;
                    try { hits[i].Act(); }
                    catch (Exception ex) { Log.Write("island click: " + ex); }
                    break;
                }
            Kick();
        }

        // Capture lost mid-drag (another window took it): keep where it got to
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture && dragArm) { DragUp(); pressKey = null; }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (current == View.Approve) { ScrollApproval(e.Delta); return; }
            if (current == View.Panel)
            {
                agentScroll.Target = Math.Max(0, agentScroll.Target - e.Delta / 120f * 56);
                if (Anim.Reduced) agentScroll.Snap(agentScroll.Target);
                Kick();
            }
        }

        // Tray: hide or show the island; approvals still come through
        public void SetHidden(bool hidden)
        {
            br.C.IslandHidden = hidden;
            br.C.Save();
            Kick();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                anim.Dispose();
                slow.Dispose();
                eyeTimer.Dispose();
                eyeShape.Dispose();
                hoverTimer.Dispose();
                through.Dispose();
                leaveTimer.Dispose();
                p.Dispose();
                measure.Dispose();
                rimBrush.Dispose();
                rimPen.Dispose();
                if (g != null) g.Dispose();
                if (bmp != null) bmp.Dispose();
                if (canvas != null) canvas.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
