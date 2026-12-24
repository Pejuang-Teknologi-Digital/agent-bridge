using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AgentBridge
{
    // The island: a layered, never-activating notch at the top of the main screen.
    // Idle pill, agent panel (sessions and phone queue), approval / question / plan cards,
    // toasts, and the first-run wizard (pair phone, connect agents, done).
    class Island : Form
    {
        // Logical canvas; transparent pixels click through
        const int W = 460, H = 640;
        const float Pad = 16;

        readonly Bridge br;
        float scale = 1;
        Native.POINT origin;
        DibCanvas canvas;
        Bitmap bmp;
        Graphics g;
        readonly Painter pt = new Painter();
        readonly Spring sw = new Spring(150, 300, 30, 0.3f), sh = new Spring(30, 300, 30, 0.3f), fade = new Spring(1, 260, 32, 0.01f);
        readonly Timer anim = new Timer { Interval = 15 }, slow = new Timer { Interval = 1000 };
        int lastTick;
        string viewKey = "";
        int ticks;

        sealed class Hit { public RectangleF R; public Action Act; }
        List<Hit> hits = new List<Hit>(), drawing = new List<Hit>();
        PointF mouse = new PointF(-1, -1);
        bool hidden;

        // UI state
        bool panel;
        int wizard; // 0 off, 1 pair, 2 agents, 3 done
        DateTime wizardCloseAt;
        string pairLink, pairCode, wizardNote = "";
        bool[,] qr;
        List<Bridge.AgentRow> rows;
        Note toast;
        DateTime toastUntil;

        public Island(Bridge bridge)
        {
            br = bridge;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = App.Name;
            Springs.Snappy(sw);
            Springs.Snappy(sh);
            Springs.Smooth(fade);
            anim.Tick += delegate { Frame(); };
            slow.Tick += delegate { Slow(); };
            br.M.Changed += () => Post(Kick);
            br.M.Noted += n => Post(() => OnNote(n));
            br.Changed += () => Post(Kick);
            br.Link.Paired += () => Post(OnPaired);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.Style = Native.WS_POPUP;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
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
            slow.Start();
            Kick();
        }

        protected override void OnPaint(PaintEventArgs e) { }
        protected override void OnPaintBackground(PaintEventArgs e) { }

        void Post(Action a)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); }
            catch (Exception) { }
        }

        IntPtr Monitor()
        {
            var b = Screen.PrimaryScreen.Bounds;
            return Native.MonitorFromPoint(new Native.POINT(b.Left + b.Width / 2, b.Top + 1), 2);
        }

        void Place()
        {
            uint dx, dy;
            scale = 1;
            try { if (Native.GetDpiForMonitor(Monitor(), 0, out dx, out dy) == 0) scale = dx / 96f; }
            catch (Exception) { scale = DeviceDpi / 96f; }
            int pw = (int)Math.Ceiling(W * scale), ph = (int)Math.Ceiling(H * scale);
            if (canvas == null || canvas.Width != pw || canvas.Height != ph)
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
                pt.G = g;
            }
            var s = Screen.PrimaryScreen.Bounds;
            origin = new Native.POINT(s.Left + (s.Width - pw) / 2, s.Top);
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, origin.X, origin.Y, pw, ph, Native.SWP_NOACTIVATE);
        }

        public void ScreenChanged() { if (IsHandleCreated) { Place(); Kick(); } }

        // Animation

        public void Kick()
        {
            if (!anim.Enabled) { lastTick = Environment.TickCount; anim.Start(); }
            Frame();
        }

        void Frame()
        {
            int now = Environment.TickCount;
            float dt = Math.Min(0.05f, Math.Max(0.001f, (now - lastTick) / 1000f));
            lastTick = now;
            sw.Step(dt);
            sh.Step(dt);
            fade.Step(dt);
            Render();
            if (sw.Settled && sh.Settled && fade.Settled && Math.Abs(sw.Target - sw.Value) < 0.5f && Math.Abs(sh.Target - sh.Value) < 0.5f)
            {
                sw.Snap(sw.Target);
                sh.Snap(sh.Target);
                fade.Snap(fade.Target);
                Render();
                anim.Stop();
            }
        }

        void Slow()
        {
            bool dirty = false;
            if (toast != null && DateTime.UtcNow > toastUntil) { toast = null; dirty = true; }
            if (wizard == 3 && DateTime.UtcNow > wizardCloseAt) { CloseWizard(); dirty = true; }
            if (wizard == 1 && br.Link.Code == null) { NewCode(); dirty = true; }
            bool full = br.M.Approvals.Count == 0 && wizard == 0 && Native.IsFullscreenOn(Monitor());
            if (full != hidden) { hidden = full; dirty = true; }
            if (++ticks % 30 == 0) br.M.Tick();
            if (wizard == 1 || panel || br.M.Finished.Count > 0) dirty = true; // countdowns, relay status
            if (dirty) Kick();
        }

        // Rendering

        Tone T { get { return Ink.Base; } }

        void Render()
        {
            if (g == null) return;
            g.ResetTransform();
            g.ResetClip();
            g.Clear(Color.Transparent);
            g.ScaleTransform(scale, scale);
            drawing = new List<Hit>();

            float tw, th;
            string key;
            Action<RectangleF> body = Choose(out tw, out key);
            if (key != viewKey)
            {
                // The pairing QR stays out of screenshots and screen shares
                if ((key == "wiz1") != (viewKey == "wiz1"))
                    try { SetWindowDisplayAffinity(Handle, key == "wiz1" ? 0x11u : 0u); } catch (Exception) { }
                viewKey = key;
                fade.Snap(0);
                fade.Target = 1;
                if (!anim.Enabled) { lastTick = Environment.TickCount; anim.Start(); }
            }
            if (hidden && key.StartsWith("idle")) { sw.Snap(0); sh.Snap(0); Push(); return; }

            float w = Math.Max(40, sw.Value), h = Math.Max(10, sh.Value);
            var shape = new RectangleF((W - w) / 2, 0, w, h);
            float radius = Math.Min(h / 2, key.StartsWith("idle") ? h / 2 : 26);
            using (var path = Ink.Notch(shape, radius, Math.Min(10, h / 3)))
            {
                pt.Alpha = 1;
                pt.T = T;
                g.FillPath(pt.B(T.Bg), path);
                using (var line = new Pen(Ink.A(T.Line, 1f), 1f / scale)) g.DrawPath(line, path);
                g.SetClip(path);
                pt.Alpha = Ease.Clamp01(fade.Value);
                var inner = new RectangleF((W - tw) / 2, 0, tw, H);
                body(inner);
                // The body reports its bottom while drawing; the shape follows it
                th = Math.Max(28, lastBottomOf(viewKey));
            }
            g.ResetClip();
            pt.Alpha = 1;
            sw.Target = tw;
            sh.Target = Math.Min(H - 2, th);
            hits = fade.Value > 0.6f ? drawing : new List<Hit>();
            Push();
        }

        // Height of each view, as its body last reported
        readonly Dictionary<string, float> bottoms = new Dictionary<string, float>();

        float lastBottomOf(string key) { float b; return bottoms.TryGetValue(key, out b) ? b : 60; }

        void SetBottom(float y)
        {
            if (bottoms.Count > 64) bottoms.Clear();
            bottoms[viewKey] = y;
        }

        void Push()
        {
            var dst = origin;
            var size = new Native.SIZE(canvas.Width, canvas.Height);
            var src = new Native.POINT(0, 0);
            var blend = new Native.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            g.Flush();
            Native.UpdateLayeredWindow(Handle, IntPtr.Zero, ref dst, ref size, canvas.Dc, ref src, 0, ref blend, Native.ULW_ALPHA);
        }

        Action<RectangleF> Choose(out float width, out string key)
        {
            if (wizard == 1) { width = 380; key = "wiz1"; return Wizard1; }
            if (wizard == 2) { width = 400; key = "wiz2"; return Wizard2; }
            if (wizard == 3) { width = 340; key = "wiz3"; return Wizard3; }
            var asks = br.M.Approvals;
            if (asks.Count > 0)
            {
                var a = asks[0];
                width = 440;
                key = "ask" + a.Id + "." + a.Page;
                int more = asks.Count - 1;
                if (a.Kind == "question") return r => Question(r, a, more);
                if (a.Kind == "plan") return r => Plan(r, a, more);
                return r => Permission(r, a, more);
            }
            if (panel) { width = 420; key = "panel"; return Panel; }
            if (toast != null) { width = 360; key = "toast" + toast.GetHashCode(); var n = toast; return r => Toast(r, n); }
            var busy = Busy();
            if (busy != null) { width = 300; key = "idle.busy"; return r => Pill(r, busy); }
            width = Over(new RectangleF((W - 170) / 2, 0, 170, 34)) ? 190 : 170;
            key = "idle";
            return r => Pill(r, null);
        }

        AgentSession Busy()
        {
            foreach (var s in br.M.Sessions) if (s.State == AgentState.Working || s.State == AgentState.Waiting) return s;
            return null;
        }

        // Pieces

        bool Over(RectangleF r) { return r.Contains(mouse); }

        void Btn(RectangleF r, string label, bool primary, bool enabled, Action act)
        {
            bool hot = enabled && Over(r);
            Color fill = primary ? (enabled ? T.Accent : T.Quaternary) : (hot ? T.FillHover : T.Fill);
            if (primary && hot) fill = Ink.Mix(T.Accent, T.Bg, 0.12f);
            pt.FillRound(r, Math.Min(r.Height / 2, Ink.RadiusControl), fill);
            Color ink = primary ? T.OnAccent : enabled ? T.Text : T.Faint;
            pt.Text(label, Ink.Semi(12.5f), ink, r.X + r.Width / 2, r.Y + r.Height / 2, r.Width - 12, StringAlignment.Center);
            if (enabled && act != null) drawing.Add(new Hit { R = r, Act = act });
        }

        sealed class B { public string Label; public bool Primary, Enabled = true; public Action Act; }

        static B Bt(string label, Action act, bool primary = false, bool enabled = true) { return new B { Label = label, Act = act, Primary = primary, Enabled = enabled }; }

        float Buttons(RectangleF r, float y, params B[] list)
        {
            var shown = new List<B>();
            foreach (var b in list) if (b != null) shown.Add(b);
            if (shown.Count == 0) return y;
            float gap = 8, h = 34, bw = (r.Width - 2 * Pad - gap * (shown.Count - 1)) / shown.Count;
            for (int i = 0; i < shown.Count; i++)
                Btn(new RectangleF(r.X + Pad + i * (bw + gap), y, bw, h), shown[i].Label, shown[i].Primary, shown[i].Enabled, shown[i].Act);
            return y + h;
        }

        float Wrap(string s, Font f, Color c, RectangleF r, float y, float maxH)
        {
            if (string.IsNullOrEmpty(s)) return y;
            float w = r.Width - 2 * Pad;
            float h = Math.Min(maxH, pt.WrapHeight(s, f, w) + 2);
            pt.TextBox(s, f, c, new RectangleF(r.X + Pad, y, w, h));
            return y + h;
        }

        void Line(string s, Font f, Color c, RectangleF r, float y, float h, StringAlignment align = StringAlignment.Near)
        {
            float x = align == StringAlignment.Center ? r.X + r.Width / 2 : align == StringAlignment.Far ? r.Right - Pad : r.X + Pad;
            pt.Text(s, f, c, x, y + h / 2, r.Width - 2 * Pad, align);
        }

        Color StateColor(AgentState s)
        {
            switch (s)
            {
                case AgentState.Waiting: return T.Warning;
                case AgentState.Working: return T.Accent;
                case AgentState.Done: return T.Positive;
                default: return T.Faint;
            }
        }

        Color PhoneColor { get { return !br.Link.IsPaired ? T.Faint : br.Link.Online ? T.Positive : T.Warning; } }

        string PhoneText { get { return !br.Link.IsPaired ? Lang.T("HP belum dipasangkan") : br.Link.Online ? Lang.T("HP tersambung") : Lang.T("HP terputus"); } }

        // Views

        void Pill(RectangleF r, AgentSession busy)
        {
            float h = 34;
            if (busy == null)
            {
                pt.Circle(r.X + 22, h / 2, 4, PhoneColor);
                Line(App.Name, Ink.SmallSemi(12), T.Sub, new RectangleF(r.X + 14, 0, r.Width - 14, h), 0, h);
            }
            else
            {
                pt.Circle(r.X + 22, h / 2, 4, StateColor(busy.State));
                string what = busy.State == AgentState.Waiting ? Lang.T("Menunggu") : Fmt.OneLine(busy.Activity, 60);
                Line(busy.Project, Ink.SmallSemi(12), T.Text, new RectangleF(r.X + 14, 0, 110, h), 0, h);
                pt.Text(what, Ink.Small(12), T.Sub, r.Right - Pad, h / 2, r.Width - 150, StringAlignment.Far);
            }
            drawing.Add(new Hit { R = new RectangleF(r.X, 0, r.Width, h), Act = () => { panel = true; Kick(); } });
            SetBottom(h);
        }

        void Panel(RectangleF r)
        {
            float y = 12;
            Line(Lang.T("Agen"), Ink.Semi(15), T.Text, r, y, 24);
            pt.Circle(r.Right - Pad - 150, y + 12, 4, PhoneColor);
            pt.Text(PhoneText, Ink.Small(11.5f), T.Sub, r.Right - Pad - 22, y + 12, 128, StringAlignment.Far);
            var close = new RectangleF(r.Right - Pad - 18, y + 3, 18, 18);
            pt.Symbol(Sym.Xmark, close.X + 9, close.Y + 9, 9, Over(close) ? T.Text : T.Sub);
            drawing.Add(new Hit { R = close, Act = () => { panel = false; Kick(); } });
            y += 32;

            var list = br.M.Sessions;
            if (list.Count == 0)
            {
                Line(Lang.T("Belum ada sesi agen"), Ink.Text(12.5f), T.Hint, r, y, 26);
                y += 30;
            }
            int shown = 0;
            foreach (var s in list)
            {
                if (++shown > 6) break;
                var row = new RectangleF(r.X + Pad - 6, y, r.Width - 2 * Pad + 12, 44);
                pt.FillRound(row, Ink.RadiusControl, T.Fill);
                pt.Circle(row.X + 14, y + 15, 4, StateColor(s.State));
                pt.Text(s.Project.Length > 0 ? s.Project : "—", Ink.SmallSemi(12.5f), T.Text, row.X + 26, y + 15, row.Width - 120, StringAlignment.Near);
                pt.Text(AgentKinds.Tag(s.Agent), Ink.Small(11), T.Faint, row.Right - 10, y + 15, 90, StringAlignment.Far);
                string act = s.State == AgentState.Waiting ? Lang.T("Menunggu izin di terminal") : s.State == AgentState.Done ? (s.LastMessage.Length > 0 ? s.LastMessage : Lang.T("Selesai")) : s.Activity;
                pt.Text(Fmt.Visible(Fmt.OneLine(act, 120)), Ink.Small(11.5f), T.Sub, row.X + 26, y + 32, row.Width - 36, StringAlignment.Near);
                y += 48;
                foreach (var q in br.M.QueueOf(s))
                {
                    var qr_ = new RectangleF(r.X + Pad + 18, y, r.Width - 2 * Pad - 18, 24);
                    pt.Text("↳ " + Fmt.Visible(Fmt.OneLine(q.Text, 80)), Ink.Small(11.5f), T.AccentText, qr_.X, y + 12, qr_.Width - 30, StringAlignment.Near);
                    var x = new RectangleF(qr_.Right - 20, y + 3, 18, 18);
                    pt.Symbol(Sym.Xmark, x.X + 9, x.Y + 9, 8, Over(x) ? T.Negative : T.Faint);
                    int id = q.Id;
                    drawing.Add(new Hit { R = x, Act = () => br.M.QueueCancel(id) });
                    y += 24;
                }
            }
            y += 6;
            string relay = br.C.RelayOn ? Lang.T("Relay") + ": " + br.RelayStatus : "";
            if (relay.Length > 0) { Line(relay, Ink.Small(11), T.Hint, r, y, 18); y += 22; }
            string err = br.HubError ?? br.Link.Error;
            if (err != null) { Line(err, Ink.Small(11), T.Negative, r, y, 18); y += 22; }
            y = Buttons(r, y, br.Link.IsPaired ? null : Bt(Lang.T("Pasangkan HP"), StartWizard, true), Bt(Lang.T("Pengaturan"), () => Program.ShowPrefs()));
            SetBottom(y + Pad);
        }

        void Toast(RectangleF r, Note n)
        {
            float y = 12;
            Color c = n.Kind == "failed" ? T.Negative : n.Kind == "done" ? T.Positive : T.Accent;
            pt.Circle(r.X + Pad + 5, y + 11, 5, c);
            string title = n.Kind == "done" ? Lang.T("Selesai") + " · " + n.Title : n.Kind == "failed" ? Lang.T("Gagal") + " · " + n.Title : n.Title;
            pt.Text(title, Ink.Semi(13.5f), T.Text, r.X + Pad + 18, y + 11, r.Width - 2 * Pad - 18, StringAlignment.Near);
            y += 26;
            y = Wrap(Fmt.Visible(n.Detail), Ink.Small(12), T.Sub, r, y, 52);
            drawing.Add(new Hit { R = new RectangleF(r.X, 0, r.Width, y + 12), Act = () => { toast = null; panel = true; Kick(); } });
            SetBottom(y + 14);
        }

        float Header(RectangleF r, Approval a, int more, string title)
        {
            float y = 12;
            string who = a.Agent + (a.Profile.Length > 0 && a.Agent == "Claude" ? " · " + a.Profile : "") + (a.Project.Length > 0 ? " · " + a.Project : "");
            Line(who, Ink.Small(11.5f), T.Sub, r, y, 18);
            if (more > 0) pt.Text("+" + more, Ink.SmallSemi(11.5f), T.Warning, r.Right - Pad, y + 9, 40, StringAlignment.Far);
            y += 22;
            Line(title, Ink.Semi(16), T.Text, r, y, 24);
            return y + 28;
        }

        void Permission(RectangleF r, Approval a, int more)
        {
            float y = Header(r, a, more, Tools.Label(a.Tool));
            if (a.Note.Length > 0) y = Wrap(a.Note, Ink.Small(12), T.Sub, r, y, 34) + 4;
            if (a.Detail.Length > 0)
            {
                float w = r.Width - 2 * Pad - 20;
                float h = Math.Min(150, pt.WrapHeight(a.Detail, Ink.Mono(11.5f), w) + 4);
                pt.FillRound(new RectangleF(r.X + Pad, y, r.Width - 2 * Pad, h + 16), Ink.RadiusControl, T.Fill);
                pt.TextBox(a.Detail, Ink.Mono(11.5f), T.Text, new RectangleF(r.X + Pad + 10, y + 8, w, h));
                y += h + 22;
            }
            if (a.Flags.Count > 0) { Line(string.Join(" · ", a.Flags.ToArray()), Ink.Small(11), T.Hint, r, y, 16); y += 20; }
            if (a.Risk != null) { y = Wrap("⚠ " + a.Risk, Ink.SmallSemi(12), T.Warning, r, y, 36) + 6; }
            int id = a.Id;
            y = Buttons(r, y, Bt(Lang.T("Izinkan"), () => br.M.Decide(id, "allow"), true), Bt(Lang.T("Tolak"), () => br.M.Decide(id, "deny"))) + 8;
            bool safe = !a.Truncated && a.Risk == null;
            y = Buttons(r, y, safe ? Bt(Lang.T("Selalu"), () => br.M.AllowAlways(id)) : null,
                        safe && a.Similar != null ? Bt(Lang.T("Sejenis 10 mnt"), () => br.M.AllowSimilar(id)) : null,
                        Bt(Lang.T("Terminal"), () => br.M.Decide(id, null)));
            SetBottom(y + Pad);
        }

        void Question(RectangleF r, Approval a, int more)
        {
            int page = Math.Min(a.Page, a.Questions.Count - 1);
            var q = a.Questions[page];
            string title = q.Header.Length > 0 ? q.Header : Lang.T("Pertanyaan");
            if (a.Questions.Count > 1) title += "  " + (page + 1) + "/" + a.Questions.Count;
            float y = Header(r, a, more, title);
            y = Wrap(Fmt.Visible(q.Question) + (q.Multi ? Lang.T(" (pilih beberapa)") : ""), Ink.Text(13), T.Text, r, y, 80) + 8;
            var picked = a.Picked[page];
            for (int i = 0; i < q.Options.Count && i < 8; i++)
            {
                var o = q.Options[i];
                bool has = o.Description.Length > 0, on = picked.Contains(i);
                var row = new RectangleF(r.X + Pad, y, r.Width - 2 * Pad, has ? 44 : 32);
                pt.FillRound(row, Ink.RadiusControl, Over(row) ? T.FillHover : T.Fill);
                if (on) pt.StrokeRound(row, Ink.RadiusControl, T.Accent, 1.5f);
                pt.Text(Fmt.Visible(o.Label), Ink.SmallSemi(12.5f), on ? T.AccentText : T.Text, row.X + 12, row.Y + (has ? 14 : 16), row.Width - 24, StringAlignment.Near);
                if (has) pt.Text(Fmt.Visible(Fmt.OneLine(o.Description, 140)), Ink.Small(11), T.Sub, row.X + 12, row.Y + 31, row.Width - 24, StringAlignment.Near);
                int k = i;
                drawing.Add(new Hit
                {
                    R = row,
                    Act = () =>
                    {
                        if (q.Multi) { if (picked.Contains(k)) picked.Remove(k); else picked.Add(k); }
                        else { picked.Clear(); picked.Add(k); }
                        Kick();
                    }
                });
                y += row.Height + 6;
            }
            y += 4;
            int id = a.Id;
            bool last = page >= a.Questions.Count - 1, ready = picked.Count > 0;
            y = Buttons(r, y,
                last ? Bt(Lang.T("Kirim"), () => { var ans = AgentAsk.Answers(a); if (ans != null) br.M.Answer(id, ans); }, true, ready && AgentAsk.Answers(a) != null)
                     : Bt(Lang.T("Lanjut"), () => { a.Page = page + 1; Kick(); }, true, ready),
                page > 0 ? Bt("‹", () => { a.Page = page - 1; Kick(); }) : null,
                Bt(Lang.T("Terminal"), () => br.M.Decide(id, null)));
            SetBottom(y + Pad);
        }

        void Plan(RectangleF r, Approval a, int more)
        {
            float y = Header(r, a, more, Lang.T("Rencana"));
            if (a.Note.Length > 0) { Line(a.Note, Ink.Small(11.5f), T.Sub, r, y, 16); y += 20; }
            string text = a.Detail.Length > 2500 ? a.Detail.Substring(0, 2500) + "…" : a.Detail;
            float w = r.Width - 2 * Pad - 20;
            float h = Math.Min(260, pt.WrapHeight(text, Ink.Text(12), w) + 4);
            pt.FillRound(new RectangleF(r.X + Pad, y, r.Width - 2 * Pad, h + 16), Ink.RadiusControl, T.Fill);
            pt.TextBox(text, Ink.Text(12), T.Text, new RectangleF(r.X + Pad + 10, y + 8, w, h));
            y += h + 24;
            int id = a.Id;
            y = Buttons(r, y, Bt(Lang.T("Setujui rencana"), () => br.M.Answer(id, null), true, !a.Truncated),
                        Bt(Lang.T("Tolak"), () => br.M.Decide(id, "deny")), Bt(Lang.T("Terminal"), () => br.M.Decide(id, null)));
            SetBottom(y + Pad);
        }

        // Wizard

        public void StartWizard()
        {
            panel = false;
            wizard = 1;
            wizardNote = "";
            NewCode();
            Kick();
        }

        void NewCode()
        {
            string code;
            pairLink = br.NewPairLink(out code);
            pairCode = code;
            try { qr = Qr.Encode(pairLink); }
            catch (Exception ex) { Log.Write("qr: " + ex.Message); qr = null; }
        }

        void OnPaired()
        {
            if (wizard == 1) ToAgents();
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

        void Wizard1(RectangleF r)
        {
            float y = 14;
            Line(Lang.T("Pasangkan HP"), Ink.Semi(16), T.Text, r, y, 24, StringAlignment.Center);
            y += 26;
            Line(Lang.T("Pindai dengan app Agent Bridge di HP"), Ink.Small(12), T.Sub, r, y, 18, StringAlignment.Center);
            y += 28;
            float size = 216;
            var box = new RectangleF(r.X + (r.Width - size) / 2, y, size, size);
            pt.FillRound(box, 16, Color.White);
            if (qr != null)
            {
                int n = qr.GetLength(0);
                float m = (size - 24) / n;
                using (var ink = new SolidBrush(Ink.A(Color.Black, pt.Alpha)))
                {
                    var old = g.SmoothingMode;
                    g.SmoothingMode = SmoothingMode.None;
                    for (int i = 0; i < n; i++)
                        for (int j = 0; j < n; j++)
                            if (qr[i, j]) g.FillRectangle(ink, box.X + 12 + j * m, box.Y + 12 + i * m, m + 0.3f, m + 0.3f);
                    g.SmoothingMode = old;
                }
            }
            y += size + 12;
            Line(pairCode ?? "", Ink.Mono(17), T.Text, r, y, 26, StringAlignment.Center);
            y += 28;
            int left = Math.Max(0, (int)(br.Link.CodeUntilUtc - DateTime.UtcNow).TotalSeconds);
            string how = br.RelayUsable ? Lang.T("Relay") + ": " + br.RelayStatus : Lang.T("HP harus di Wi-Fi yang sama");
            Line(Lang.T("Kode berlaku 5 menit") + " · " + left / 60 + ":" + (left % 60).ToString("00") + "  ·  " + how, Ink.Small(11), T.Hint, r, y, 16, StringAlignment.Center);
            y += 24;
            string err = br.HubError ?? br.Link.Error;
            if (err != null) { Line(err, Ink.Small(11), T.Negative, r, y, 16, StringAlignment.Center); y += 20; }
            y = Buttons(r, y, Bt(Lang.T("Lewati"), ToAgents), Bt(Lang.T("Tutup"), CloseWizard));
            SetBottom(y + Pad);
        }

        void Wizard2(RectangleF r)
        {
            float y = 14;
            Line(Lang.T("Agen yang ditemukan"), Ink.Semi(16), T.Text, r, y, 24);
            y += 34;
            bool any = false, todo = false;
            foreach (var a in rows)
            {
                if (!a.Present && a.Id != "claude") continue;
                any |= a.Present;
                todo |= a.Present && !a.Linked;
                var row = new RectangleF(r.X + Pad, y, r.Width - 2 * Pad, 34);
                pt.FillRound(row, Ink.RadiusControl, T.Fill);
                pt.Text(a.Label, Ink.SmallSemi(12.5f), a.Present ? T.Text : T.Faint, row.X + 12, row.Y + 17, row.Width - 120, StringAlignment.Near);
                string st = !a.Present ? Lang.T("tidak ada") : a.Linked ? Lang.T("terhubung") : Lang.T("belum");
                pt.Text(st, Ink.Small(11.5f), a.Linked ? T.Positive : T.Sub, row.Right - 12, row.Y + 17, 110, StringAlignment.Far);
                y += 40;
            }
            if (!any) { Line(Lang.T("Tidak ada agen ditemukan"), Ink.Small(12), T.Hint, r, y, 18); y += 24; }
            if (wizardNote.Length > 0) { y = Wrap(wizardNote, Ink.Small(11.5f), T.Negative, r, y, 40) + 4; }
            y += 4;
            y = Buttons(r, y, todo ? Bt(Lang.T("Hubungkan semua"), ConnectAll, true) : Bt(Lang.T("Lanjut"), Done, true), Bt(Lang.T("Lewati"), Done));
            SetBottom(y + Pad);
        }

        void ConnectAll()
        {
            string err;
            br.ConnectAll(out err);
            rows = br.Agents();
            if (err != null) { wizardNote = err; Kick(); return; }
            Done();
        }

        void Done()
        {
            wizard = 3;
            wizardCloseAt = DateTime.UtcNow.AddSeconds(5);
            Kick();
        }

        void Wizard3(RectangleF r)
        {
            float y = 14;
            pt.Check(r.X + Pad + 10, y + 12, 9, T.Positive, 1);
            pt.Text(Lang.T("Siap dipakai"), Ink.Semi(15), T.Text, r.X + Pad + 28, y + 12, r.Width - 2 * Pad - 28, StringAlignment.Near);
            y += 30;
            var linked = new List<string>();
            if (rows != null) foreach (var a in rows) if (a.Linked) linked.Add(a.Label);
            string s = (br.Link.IsPaired ? Lang.T("HP dipasangkan") : Lang.T("HP belum dipasangkan")) + (linked.Count > 0 ? " · " + string.Join(", ", linked.ToArray()) : "");
            y = Wrap(s, Ink.Small(12), T.Sub, r, y, 40) + 6;
            drawing.Add(new Hit { R = new RectangleF(r.X, 0, r.Width, y), Act = CloseWizard });
            SetBottom(y + 8);
        }

        // Notes

        void OnNote(Note n)
        {
            if (n.Kind == "ask") { Kick(); return; }
            toast = n;
            toastUntil = DateTime.UtcNow.AddSeconds(n.Kind == "done" || n.Kind == "failed" ? 6 : 4);
            Kick();
        }

        // Mouse

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            mouse = new PointF(e.X / scale, e.Y / scale);
            Kick();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            mouse = new PointF(-1, -1);
            Kick();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            var p = new PointF(e.X / scale, e.Y / scale);
            for (int i = hits.Count - 1; i >= 0; i--)
                if (hits[i].R.Contains(p))
                {
                    try { hits[i].Act(); }
                    catch (Exception ex) { Log.Write("island click: " + ex); }
                    Kick();
                    return;
                }
        }

        public void TogglePanel() { panel = !panel; if (panel) toast = null; Kick(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                anim.Dispose();
                slow.Dispose();
                pt.Dispose();
                if (g != null) g.Dispose();
                if (bmp != null) bmp.Dispose();
                if (canvas != null) canvas.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
