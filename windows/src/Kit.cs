using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AgentBridge
{
    // Tepi's window kit (Kit.cs, KitFlow.cs, KitField, KitQr, MenuLook), MIT: the same controls,
    // trimmed to what the Agent Bridge settings use.

    // Opaque window colours from island tokens
    static class KitInk
    {
        // Last input was the mouse: no rings
        public static bool ByMouse;

        static Color O(Color c) { return Color.FromArgb(255, c.R, c.G, c.B); }
        public static Color Window { get { return O(Ink.Mix(Ink.Base.Bg, Ink.Base.Text, Ink.Light ? 0.0f : 0.04f)); } }
        public static Color Side { get { return O(Ink.Mix(Ink.Base.Bg, Ink.Base.Text, Ink.Light ? 0.05f : 0.07f)); } }
        public static Color Group { get { return O(Ink.Mix(Ink.Base.Bg, Ink.Base.Text, Ink.Light ? 0.035f : 0.09f)); } }
        public static Color Line { get { return O(Ink.Mix(Ink.Base.Bg, Ink.Base.Text, Ink.Light ? 0.12f : 0.15f)); } }
        public static Color Hover { get { return O(Ink.Mix(Ink.Base.Bg, Ink.Base.Text, Ink.Light ? 0.09f : 0.16f)); } }
        // Selected segment, lifted above its track
        public static Color Raised { get { return Ink.Light ? Color.White : O(Ink.Mix(Ink.Base.Bg, Ink.Base.Text, 0.3f)); } }
        public static Color Text { get { return O(Ink.Base.Text); } }
        public static Color Sub { get { return O(Ink.Mix(Ink.Base.Bg, Ink.Base.Text, 0.62f)); } }
        public static Color Faint { get { return O(Ink.Mix(Ink.Base.Bg, Ink.Base.Text, 0.38f)); } }
        // Monochrome accent: switches use text colour
        public static Color Accent { get { return O(Ink.Base.Accent); } }
        public static Color OnAccent { get { return O(Ink.Base.OnAccent); } }
        public static Color Positive { get { return O(Ink.Base.Positive); } }
        public static Color Negative { get { return O(Ink.Base.Negative); } }

        // First opaque colour behind a control
        public static Color Under(Control c)
        {
            for (var p = c.Parent; p != null; p = p.Parent)
            {
                if (p is KitGroup) return Group;
                if (p.BackColor.A == 255) return p.BackColor;
            }
            return Window;
        }

        public static void Smooth(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        }

        static StringFormat glyphFormat;

        public static void Draw(Graphics g, string s, Font f, Color c, RectangleF r, ContentAlignment align)
        {
            // Lone icon glyph: centre its ink, not its line box
            if (s != null && s.Length == 1 && align == ContentAlignment.MiddleCenter && f.Name == Ink.IconFamily)
            {
                if (glyphFormat == null)
                {
                    glyphFormat = (StringFormat)StringFormat.GenericTypographic.Clone();
                    glyphFormat.FormatFlags |= StringFormatFlags.NoWrap;
                    glyphFormat.Alignment = StringAlignment.Center;
                    glyphFormat.LineAlignment = StringAlignment.Center;
                }
                var n = Ink.IconNudge(s[0], f.Size);
                float half = g.PixelOffsetMode == PixelOffsetMode.HighQuality || g.PixelOffsetMode == PixelOffsetMode.Half ? 0.5f : 0;
                float cx = r.X + r.Width / 2 + n.X + half, cy = r.Y + r.Height / 2 + n.Y + half;
                using (var b = new SolidBrush(c)) g.DrawString(s, f, b, new RectangleF(cx - f.Size, cy - f.Size, f.Size * 2, f.Size * 2), glyphFormat);
                return;
            }
            var flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            if (align == ContentAlignment.MiddleCenter) flags |= TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter;
            else if (align == ContentAlignment.MiddleRight) flags |= TextFormatFlags.Right | TextFormatFlags.VerticalCenter;
            else flags |= TextFormatFlags.VerticalCenter;
            TextRenderer.DrawText(g, s, f, Rectangle.Round(r), c, flags);
        }
    }

    // Shared tick for Kit controls; stops when idle
    static class KitMotion
    {
        static Timer timer;
        static readonly List<Func<float, bool>> live = new List<Func<float, bool>>();
        static DateTime last;

        public static void Run(Func<float, bool> step)
        {
            if (!live.Contains(step)) live.Add(step);
            if (timer == null) { timer = new Timer { Interval = 15 }; timer.Tick += Tick; }
            if (timer.Enabled) return;
            last = DateTime.UtcNow;
            timer.Start();
        }

        static void Tick(object sender, EventArgs e)
        {
            var now = DateTime.UtcNow;
            float dt = Math.Min(0.05f, Math.Max(0.001f, (float)(now - last).TotalSeconds));
            last = now;
            for (int i = live.Count - 1; i >= 0; i--)
            {
                bool more;
                try { more = live[i](dt); } catch (ObjectDisposedException) { more = false; }
                if (!more) live.RemoveAt(i);
            }
            if (live.Count == 0) timer.Stop();
        }
    }

    // Time-based approach; snaps under reduced motion
    class Glide
    {
        public float Value, Target;
        readonly float tau;

        public Glide(float tau) { this.tau = tau; }

        public bool Step(float dt)
        {
            if (Anim.Reduced) { Value = Target; return false; }
            Value += (Target - Value) * (1 - (float)Math.Exp(-dt / (tau * Anim.Pace)));
            if (Math.Abs(Target - Value) < 0.004f) { Value = Target; return false; }
            return true;
        }

        public void Snap(float v) { Value = Target = v; }
    }

    // TextBox with Ctrl+Backspace and Ctrl+Delete, and a readable placeholder
    class KitText : TextBox
    {
        string cue = "";

        public string Cue { get { return cue; } set { cue = value ?? ""; Invalidate(); } }

        protected override void OnTextChanged(EventArgs e)
        {
            if (cue.Length > 0 && TextLength <= 1) Invalidate();
            base.OnTextChanged(e);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            bool print = m.Msg == 0x0318;
            if ((m.Msg != 0x000F && !print) || cue.Length == 0 || TextLength > 0) return;
            using (var g = print ? Graphics.FromHdc(m.WParam) : Graphics.FromHwnd(Handle))
                TextRenderer.DrawText(g, cue, Font, new Rectangle(0, 0, ClientSize.Width, Font.Height), KitInk.Sub, BackColor, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.Control && !e.Alt && (e.KeyCode == Keys.Back || e.KeyCode == Keys.Delete) && !ReadOnly)
            {
                DeleteWord(e.KeyCode == Keys.Back);
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }
            base.OnKeyDown(e);
        }

        static int Kind(char c) { return char.IsWhiteSpace(c) ? 0 : char.IsLetterOrDigit(c) || c == '_' ? 1 : 2; }

        void DeleteWord(bool back)
        {
            if (SelectionLength == 0)
            {
                string x = Text;
                int at = SelectionStart, i = at;
                if (back)
                {
                    while (i > 0 && Kind(x[i - 1]) == 0) i--;
                    if (i > 0) { int k = Kind(x[i - 1]); while (i > 0 && Kind(x[i - 1]) == k) i--; }
                    Select(i, at - i);
                }
                else
                {
                    while (i < x.Length && Kind(x[i]) == 0) i++;
                    if (i < x.Length) { int k = Kind(x[i]); while (i < x.Length && Kind(x[i]) == k) i++; }
                    Select(at, i - at);
                }
            }
            SelectedText = "";
        }
    }

    abstract class KitControl : Control
    {
        protected KitControl()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.Selectable | ControlStyles.SupportsTransparentBackColor, true);
            TabStop = true;
            BackColor = Color.Transparent;
        }

        public float Ui { get { var w = FindForm() as KitWindow; return w != null ? w.Ui : 1f; } }
        protected bool Hovered;

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Hovered = false; Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { KitInk.ByMouse = true; base.OnMouseDown(e); }
        protected override void OnKeyUp(KeyEventArgs e) { if (KitInk.ByMouse) { KitInk.ByMouse = false; Invalidate(); } base.OnKeyUp(e); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        // Focus ring only for keyboard use
        protected void Ring(Graphics g, RectangleF r, float radius)
        {
            if (!Focused || !ShowFocusCues || KitInk.ByMouse) return;
            var ring = Inside(RectangleF.Inflate(r, 2, 2), Width, Height);
            using (var path = Ink.Round(ring, Math.Min(radius + 2, ring.Height / 2)))
            using (var pen = new Pen(KitInk.Text, 2f)) g.DrawPath(pen, path);
        }

        // Rings stay whole inside the control
        public static RectangleF Inside(RectangleF r, int w, int h)
        {
            float x0 = Math.Max(r.Left, 1f), y0 = Math.Max(r.Top, 1f), x1 = Math.Min(r.Right, w - 1.5f), y1 = Math.Min(r.Bottom, h - 1.5f);
            return RectangleF.FromLTRB(x0, y0, Math.Max(x0 + 1, x1), Math.Max(y0 + 1, y1));
        }

        protected void Fill(Graphics g, RectangleF r, float radius, Color c)
        {
            using (var path = Ink.Round(r, radius))
            using (var b = new SolidBrush(c)) g.FillPath(b, path);
        }
    }

    // iOS switch over CheckBox for readers
    class KitSwitch : CheckBox
    {
        protected override void OnMouseDown(MouseEventArgs e)
        {
            KitInk.ByMouse = true;
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) { press.Target = 1; Go(); }
        }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); press.Target = 0; Go(); }
        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover.Target = 1; Go(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover.Target = 0; press.Target = 0; Go(); }
        protected override void OnKeyUp(KeyEventArgs e) { if (KitInk.ByMouse) { KitInk.ByMouse = false; Invalidate(); } base.OnKeyUp(e); }

        // Knob springs; press stretches it
        readonly Spring knob = new Spring(0, 420, 31, 0.002f);
        readonly Glide press = new Glide(0.05f), hover = new Glide(0.08f), ena = new Glide(0.09f);
        readonly Func<float, bool> step;

        public KitSwitch()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Text = "";
            step = Step;
            ena.Snap(1);
            EnabledChanged += delegate { ena.Target = Enabled ? 1 : 0; if (IsHandleCreated) Go(); else ena.Snap(ena.Target); };
            CheckedChanged += delegate
            {
                knob.K = 420 / (Anim.Pace * Anim.Pace);
                knob.D = Anim.Damping(0.75f) * 2 * (float)Math.Sqrt(knob.K);
                knob.Target = Checked ? 1 : 0;
                if (!IsHandleCreated) knob.Snap(knob.Target);
                Go();
            };
        }

        void Go()
        {
            if (Anim.Reduced || !IsHandleCreated) { knob.Snap(knob.Target); press.Snap(press.Target); hover.Snap(hover.Target); ena.Snap(ena.Target); Invalidate(); return; }
            KitMotion.Run(step);
        }

        bool Step(float dt)
        {
            if (IsDisposed) return false;
            knob.Step(dt);
            bool a = press.Step(dt), b = hover.Step(dt), c = ena.Step(dt);
            Invalidate();
            return a || b || c || !knob.Settled;
        }

        protected override void OnCreateControl() { base.OnCreateControl(); knob.Snap(Checked ? 1 : 0); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            KitInk.Smooth(g);
            g.Clear(KitInk.Under(this));
            float s = Height / 24f, k = Math.Max(-0.05f, Math.Min(1.05f, knob.Value)), kc = Ease.Clamp01(k);
            var track = new RectangleF(1, (Height - 22 * s) / 2, 40 * s, 22 * s);
            Color off = Ink.Mix(KitInk.Line, KitInk.Sub, 0.3f * hover.Value), on = Ink.Mix(KitInk.Accent, KitInk.Window, 0.12f * hover.Value);
            using (var path = Ink.Round(track, 11 * s))
            using (var b = new SolidBrush(Ink.Mix(KitInk.Line, Ink.Mix(off, on, kc), ena.Value))) g.FillPath(b, path);
            float r = 9 * s, stretch = 5 * s * press.Value;
            float cx = track.X + 11 * s + k * 18 * s, cy = track.Y + 11 * s;
            var pill = RectangleF.FromLTRB(cx - r - stretch * kc, cy - r, cx + r + stretch * (1 - kc), cy + r);
            using (var path = Ink.Round(pill, r))
            using (var b = new SolidBrush(Ink.Mix(KitInk.Sub, Ink.Mix(KitInk.Text, KitInk.OnAccent, kc), ena.Value))) g.FillPath(b, path);
            if (Focused && ShowFocusCues && !KitInk.ByMouse)
            {
                var ring = KitControl.Inside(RectangleF.Inflate(track, 2, 2), Width, Height);
                using (var path = Ink.Round(ring, ring.Height / 2))
                using (var pen = new Pen(KitInk.Text, 1.6f)) g.DrawPath(pen, path);
            }
        }
    }

    // Pill choices; arrows move between
    class KitSegmented : KitControl
    {
        public string[] Items = new string[0];
        int selected, hot = -1;
        public event Action<int> Changed;

        readonly Spring pill = new Spring(0, 520, 40, 0.002f);
        readonly Glide hotFade = new Glide(0.07f);
        readonly Func<float, bool> step;

        public KitSegmented() { step = Step; }

        public int Selected
        {
            get { return selected; }
            set
            {
                if (value == selected) return;
                selected = value;
                pill.K = 520 / (Anim.Pace * Anim.Pace);
                pill.D = Anim.Damping(0.82f) * 2 * (float)Math.Sqrt(pill.K);
                pill.Target = value;
                if (!IsHandleCreated || Anim.Reduced) pill.Snap(value);
                else KitMotion.Run(step);
                Invalidate();
            }
        }

        bool Step(float dt)
        {
            if (IsDisposed) return false;
            pill.Step(dt);
            bool more = hotFade.Step(dt);
            Invalidate();
            return more || !pill.Settled;
        }

        void Hot(int i)
        {
            if (i == hot && hotFade.Target == (i >= 0 ? 1 : 0)) return;
            if (i >= 0) { if (i != hot) hotFade.Value = 0; hot = i; }
            hotFade.Target = i >= 0 ? 1 : 0;
            if (Anim.Reduced) { hotFade.Snap(hotFade.Target); Invalidate(); }
            else KitMotion.Run(step);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int at = -1;
            for (int i = 0; i < Items.Length; i++) if (Cell(i).Contains(e.Location)) at = i;
            Hot(at);
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Hot(-1); }

        RectangleF Cell(int i)
        {
            float w = (Width - 1f) / Math.Max(1, Items.Length);
            return new RectangleF(i * w, 0, w, Height - 1);
        }

        void Pick(int i)
        {
            if (i < 0 || i >= Items.Length || i == selected) return;
            Selected = i;
            var h = Changed;
            if (h != null) h(i);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            for (int i = 0; i < Items.Length; i++) if (Cell(i).Contains(e.Location)) { Pick(i); return; }
        }

        protected override bool IsInputKey(Keys key) { return key == Keys.Left || key == Keys.Right || base.IsInputKey(key); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Left) Pick(selected - 1);
            else if (e.KeyCode == Keys.Right) Pick(selected + 1);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            KitInk.Smooth(g);
            g.Clear(KitInk.Under(this));
            var box = new RectangleF(0, 0, Width - 1, Height - 1);
            Fill(g, box, Height / 2f, KitInk.Line);
            using (var f = new Font(Ink.MenuFamily, 12.5f * Ui, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                float w = (Width - 1f) / Math.Max(1, Items.Length);
                if (hot >= 0 && hot < Items.Length && hot != selected && hotFade.Value > 0)
                {
                    var hc = RectangleF.Inflate(Cell(hot), -2, -2);
                    Fill(g, hc, hc.Height / 2, Ink.Mix(KitInk.Line, KitInk.Hover, hotFade.Value));
                }
                if (Items.Length > 0)
                {
                    float at = Math.Max(-0.1f, Math.Min(Items.Length - 0.9f, pill.Value));
                    var pr = new RectangleF(at * w, 0, w, Height - 1);
                    Fill(g, pr, pr.Height / 2, KitInk.Raised);
                }
                for (int i = 0; i < Items.Length; i++)
                {
                    float near = Ease.Clamp01(1 - Math.Abs(pill.Value - i));
                    KitInk.Draw(g, Items[i], f, Ink.Mix(KitInk.Sub, KitInk.Text, near), Cell(i), ContentAlignment.MiddleCenter);
                }
            }
            Ring(g, box, Height / 2f);
        }
    }

    // Slider: arrows, Home/End, drag
    class KitSlider : KitControl
    {
        public int Minimum, Maximum = 100, Step = 1, Value;
        public Func<int, string> Format = v => v.ToString();
        public bool ShowValue;
        public event Action<int> Changed;
        bool dragging;

        readonly Glide shown = new Glide(0.045f), grow = new Glide(0.07f), ena = new Glide(0.09f);
        Func<float, bool> step;
        bool seeded;

        bool Tick(float dt)
        {
            if (IsDisposed) return false;
            bool a = shown.Step(dt), b = grow.Step(dt), c = ena.Step(dt);
            Invalidate();
            return a || b || c;
        }

        void Go()
        {
            if (step == null) step = Tick;
            grow.Target = dragging ? 1 : Hovered ? 0.5f : 0;
            shown.Target = Frac;
            ena.Target = Enabled ? 1 : 0;
            if (!seeded || Anim.Reduced) { seeded = true; shown.Snap(shown.Target); grow.Snap(grow.Target); ena.Snap(ena.Target); Invalidate(); return; }
            KitMotion.Run(step);
        }

        float Frac { get { return (float)(Value - Minimum) / Math.Max(1, Maximum - Minimum); } }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Go(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Go(); }

        void Set(int v)
        {
            v = Math.Max(Minimum, Math.Min(Maximum, (int)Math.Round((double)(v - Minimum) / Step) * Step + Minimum));
            if (v == Value) return;
            Value = v;
            Go();
            var h = Changed;
            if (h != null) h(v);
        }

        float LabelW { get { return ShowValue ? 84 * Ui : 0; } }
        RectangleF Track { get { float s = Ui, l = LabelW; return new RectangleF(l + 10 * s, Height / 2f - 3 * s, Width - l - 12 * s, 6 * s); } }
        float KnobR { get { return 8 * Ui; } }

        int At(int x) { var t = Track; return Minimum + (int)Math.Round((Maximum - Minimum) * Ease.Clamp01((x - t.X - KnobR) / Math.Max(1, t.Width - 2 * KnobR))); }

        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); Focus(); dragging = true; Capture = true; Go(); Set(At(e.X)); }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (dragging) Set(At(e.X)); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); dragging = false; Capture = false; Go(); }

        protected override bool IsInputKey(Keys key) { return key == Keys.Left || key == Keys.Right || key == Keys.Home || key == Keys.End || base.IsInputKey(key); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Left) Set(Value - Step);
            else if (e.KeyCode == Keys.Right) Set(Value + Step);
            else if (e.KeyCode == Keys.Home) Set(Minimum);
            else if (e.KeyCode == Keys.End) Set(Maximum);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            KitInk.Smooth(g);
            g.Clear(KitInk.Under(this));
            if (!seeded) { seeded = true; shown.Snap(Frac); ena.Snap(Enabled ? 1 : 0); }
            else if (shown.Target != Frac || ena.Target != (Enabled ? 1 : 0)) Go();
            float s = Ui, f = shown.Value;
            var t = Track;
            Fill(g, t, t.Height / 2, KitInk.Line);
            float r = (8 + 2 * grow.Value) * s, cx = t.X + KnobR + (t.Width - 2 * KnobR) * f, cy = t.Y + t.Height / 2;
            Fill(g, new RectangleF(t.X, t.Y, cx - t.X, t.Height), t.Height / 2, Ink.Mix(KitInk.Faint, KitInk.Text, ena.Value));
            using (var b = new SolidBrush(KitInk.Text)) g.FillEllipse(b, cx - r, cy - r, r * 2, r * 2);
            using (var pen = new Pen(KitInk.Line, 1f)) g.DrawEllipse(pen, cx - r, cy - r, r * 2, r * 2);
            if (ShowValue)
                using (var f2 = new Font(Ink.MenuFamily, 12f * s, GraphicsUnit.Pixel))
                    TextRenderer.DrawText(g, Format(Value), f2, new Rectangle(0, 0, (int)LabelW, Height), Ink.Mix(KitInk.Faint, KitInk.Sub, ena.Value),
                        TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            Ring(g, new RectangleF(1, 1, Width - 3, Height - 3), Height / 2f);
        }
    }

    // Pill-drawn real Button for focus, readers
    class KitButton : Button
    {
        public bool Primary;
        readonly Glide hover = new Glide(0.07f), press = new Glide(0.04f), ena = new Glide(0.09f);
        readonly Func<float, bool> step;

        public KitButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            BackColor = Color.Transparent;
            UseVisualStyleBackColor = false;
            step = Step;
            ena.Snap(1);
            EnabledChanged += delegate { ena.Target = Enabled ? 1 : 0; if (IsHandleCreated) Go(); else ena.Snap(ena.Target); };
        }

        bool Step(float dt)
        {
            if (IsDisposed) return false;
            bool a = hover.Step(dt), b = press.Step(dt), c = ena.Step(dt);
            Invalidate();
            return a || b || c;
        }

        void Go()
        {
            if (Anim.Reduced) { hover.Snap(hover.Target); press.Snap(press.Target); ena.Snap(ena.Target); Invalidate(); return; }
            KitMotion.Run(step);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover.Target = 1; Go(); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            KitInk.ByMouse = true;
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) { press.Target = 1; Go(); }
        }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); press.Target = 0; Go(); }
        protected override void OnKeyDown(KeyEventArgs e) { base.OnKeyDown(e); if (e.KeyCode == Keys.Space) { press.Target = 1; Go(); } }
        protected override void OnKeyUp(KeyEventArgs e)
        {
            if (KitInk.ByMouse) { KitInk.ByMouse = false; Invalidate(); }
            if (e.KeyCode == Keys.Space) { press.Target = 0; Go(); }
            base.OnKeyUp(e);
        }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover.Target = 0; press.Target = 0; Go(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            KitInk.Smooth(g);
            g.Clear(KitInk.Under(this));
            bool ringOn = Focused && ShowFocusCues && !KitInk.ByMouse;
            var r = ringOn ? new RectangleF(3.5f, 3.5f, Width - 7, Height - 7) : new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
            float sink = 1.5f * press.Value;
            r = RectangleF.Inflate(r, -sink * 1.6f, -sink);
            float h = hover.Value, p = press.Value;
            Color bg = Primary ? Ink.Mix(KitInk.Text, KitInk.Window, 0.15f * h + 0.12f * p) : Ink.Mix(Ink.Mix(KitInk.Line, KitInk.Hover, h), KitInk.Faint, 0.25f * p);
            bg = Ink.Mix(KitInk.Line, bg, ena.Value);
            using (var path = Ink.Round(r, r.Height / 2f))
            using (var b = new SolidBrush(bg)) g.FillPath(b, path);
            Caption(g, r, Ink.Mix(KitInk.Faint, Primary ? KitInk.Window : KitInk.Text, ena.Value));
            if (ringOn)
            {
                var ring = new RectangleF(1, 1, Width - 2.5f, Height - 2.5f);
                using (var path = Ink.Round(ring, ring.Height / 2f))
                using (var pen = new Pen(KitInk.Text, 1.6f)) g.DrawPath(pen, path);
            }
        }

        // Label and arrow centred as one
        void Caption(Graphics g, RectangleF r, Color ink)
        {
            if (!Text.EndsWith("  ▾", StringComparison.Ordinal)) { KitInk.Draw(g, Text, Font, ink, r, ContentAlignment.MiddleCenter); return; }
            const TextFormatFlags tight = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
            string label = Text.Substring(0, Text.Length - 3);
            float s = Font.Size / 12.5f, arrow = 7 * s, gap = 8 * s;
            float w = Math.Min(TextRenderer.MeasureText(g, label, Font, Size.Empty, tight).Width, r.Width - arrow - gap - 20 * s);
            float x = r.X + (r.Width - w - gap - arrow) / 2, ax = x + w + gap, cy = r.Y + r.Height / 2;
            TextRenderer.DrawText(g, label, Font, new Rectangle((int)Math.Round(x), (int)Math.Round(r.Y), (int)Math.Ceiling(w) + 1, (int)Math.Round(r.Height)), ink, tight | TextFormatFlags.EndEllipsis);
            using (var b = new SolidBrush(ink)) g.FillPolygon(b, new[] { new PointF(ax, cy - 2 * s), new PointF(ax + arrow, cy - 2 * s), new PointF(ax + arrow / 2, cy + 2 * s) });
        }
    }

    // List choice: button opening styled menu
    class KitPopup : KitButton
    {
        public string[] Items = new string[0];
        int selected;
        public event Action<int> Changed;

        public int Selected { get { return selected; } set { selected = value; Text = (value >= 0 && value < Items.Length ? Items[value] : "") + "  ▾"; } }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            var m = new ContextMenuStrip { ShowCheckMargin = true, ShowImageMargin = false };
            for (int i = 0; i < Items.Length; i++)
            {
                int at = i;
                m.Items.Add(new ToolStripMenuItem(Items[i], null, delegate
                {
                    Selected = at;
                    var h = Changed;
                    if (h != null) h(at);
                }) { Checked = i == selected });
            }
            MenuLook.Apply(m);
            m.Closed += delegate { BeginInvoke(new Action(m.Dispose)); };
            m.Show(this, new Point(0, Height));
        }
    }

    // Rounded group of rows with hairline separators
    class KitGroup : Panel
    {
        public KitGroup()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = KitInk.Group;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            var g = e.Graphics;
            KitInk.Smooth(g);
            g.Clear(Parent != null ? Parent.BackColor : KitInk.Window);
            var w = FindForm() as KitWindow;
            float s = w != null ? w.Ui : 1;
            using (var path = Ink.Round(new RectangleF(0, 0, Width - 1, Height - 1), 12 * s))
            using (var b = new SolidBrush(KitInk.Group)) g.FillPath(b, path);
            using (var pen = new Pen(KitInk.Line, 1f))
                for (int i = 1; i < Controls.Count; i++)
                {
                    int y = Controls[i].Top;
                    var row = Controls[i] as KitRow;
                    // Starts under the text, not the tile
                    float from = row != null && row.Glyph != '\0' ? (59 + row.Lead) * s : 16 * s;
                    g.DrawLine(pen, from, y, Width - 16 * s, y);
                }
        }
    }

    // Setting row: title, detail, control right
    class KitRow : Panel
    {
        public string Title = "", Detail = "";
        public string Suffix = "";
        public Control Field;
        // Icon tile before the title
        public char Glyph;
        public const char MarkGlyph = '\u0001';
        public float Lead = 0, Trail = 0;
        public bool Wraps = false;
        // Text height when the control sits below
        public float Band = 0;
        public int TitleLines = 1, DetailLines = 1;
        // Detail in a status colour
        public Color DetailColor = Color.Empty;

        public KitRow()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var w = FindForm() as KitWindow;
            float s = w != null ? w.Ui : 1;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            float room = Band > 0 ? Band : Height;
            float right = Field != null && Band <= 0 ? Field.Left - 12 * s : Width - (16 + Trail) * s;
            float x = (Glyph != '\0' ? 56 : 16) * s + Lead * s;
            if (Glyph != '\0') DrawGlyph(g, s, room);
            using (var f = new Font(Ink.MenuFamily, 13.5f * s, GraphicsUnit.Pixel))
            using (var d = new Font(Ink.MenuFamily, 12f * s, GraphicsUnit.Pixel))
            {
                bool two = Detail.Length > 0;
                float drop = Band > 0 ? 0 : 2.4f * s;
                var tr = new RectangleF(x, two ? 7 * s + drop : 0, right - x, two ? 22 * s : room);
                var sub = DetailColor.IsEmpty ? KitInk.Sub : DetailColor;
                if (Wraps)
                {
                    const TextFormatFlags wrap = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
                    var box = Rectangle.Round(tr);
                    int h = TextRenderer.MeasureText(g, Title, f, new Size(box.Width, int.MaxValue), wrap).Height;
                    box.Y += Math.Max(0, (box.Height - h) / 2);
                    box.Height = h;
                    TextRenderer.DrawText(g, Title, f, box, KitInk.Text, wrap);
                }
                else if (TitleLines > 1) Lines(g, Title, f, Enabled ? KitInk.Text : KitInk.Faint, x, two ? 8 * s + drop : (room - 2 * f.Height) / 2, right - x, 2);
                else KitInk.Draw(g, Title, f, Enabled ? KitInk.Text : KitInk.Faint, tr, ContentAlignment.MiddleLeft);
                if (Suffix.Length > 0) DrawSuffix(g, f, tr, s);
                if (two && DetailLines + TitleLines > 2) Lines(g, Detail, d, sub, x, 30 * s + drop + (TitleLines - 1) * f.Height, right - x, DetailLines);
                else if (two) KitInk.Draw(g, Detail, d, sub, new RectangleF(x, 28 * s + drop, right - x, 20 * s), ContentAlignment.MiddleLeft);
            }
        }

        static void Lines(Graphics g, string t, Font f, Color c, float x, float y, float w, int n)
        {
            TextRenderer.DrawText(g, t, f, Rectangle.Round(new RectangleF(x, y, w, n * f.Height + f.Height / 4f)), c, TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        void DrawGlyph(Graphics g, float s, float room)
        {
            KitInk.Smooth(g);
            var tile = new RectangleF((16 + Lead) * s, room > 80 * s ? 16 * s : (room - 30 * s) / 2, 30 * s, 30 * s);
            using (var path = Ink.Round(tile, 8 * s))
            using (var b = new SolidBrush(KitInk.Hover)) g.FillPath(b, path);
            // Mark glyph: the island pill
            if (Glyph == MarkGlyph)
            {
                var pill = new RectangleF(tile.X + 5 * s, tile.Y + 10 * s, 20 * s, 10 * s);
                using (var p2 = Ink.Round(pill, 5 * s)) g.FillPath(Brushes.Black, p2);
                using (var dot = new SolidBrush(Color.FromArgb(255, 90, 210, 130))) g.FillEllipse(dot, pill.Right - 8 * s, pill.Y + 2.5f * s, 5 * s, 5 * s);
                return;
            }
            using (var icons = new Font(Ink.IconFamily, 15f * s, GraphicsUnit.Pixel))
                KitInk.Draw(g, Glyph.ToString(), icons, Enabled ? KitInk.Text : KitInk.Faint, tile, ContentAlignment.MiddleCenter);
        }

        void DrawSuffix(Graphics g, Font f, RectangleF tr, float s)
        {
            const TextFormatFlags tight = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
            using (var small = new Font(Ink.MenuFamily, 9.5f * s, GraphicsUnit.Pixel))
            {
                int padded = TextRenderer.MeasureText(g, Title, f, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width;
                int bare = TextRenderer.MeasureText(g, Title, f, Size.Empty, tight).Width;
                float x = tr.X + (padded - bare) / 2f + bare + 1 * s;
                float baseline = tr.Y + (tr.Height - f.Height) / 2f + Ascent(f);
                TextRenderer.DrawText(g, Suffix, small, new Point((int)Math.Round(x), (int)Math.Round(baseline - Ascent(small))), KitInk.Sub, tight);
            }
        }

        static float Ascent(Font f) { return f.Size * f.FontFamily.GetCellAscent(f.Style) / f.FontFamily.GetEmHeight(f.Style); }
    }

    // Text box in a well; Enter submits
    class KitField : Panel
    {
        public readonly KitText Box = new KitText();
        public Action Submit;
        readonly float ui;

        public KitField(float ui, bool secret, string cue, int max)
        {
            this.ui = ui;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Size = new Size((int)(196 * ui), (int)(30 * ui));
            Box.BorderStyle = BorderStyle.None;
            Box.UseSystemPasswordChar = secret;
            Box.MaxLength = max;
            Box.Font = new Font(Ink.MenuFamily, 12.5f * ui, GraphicsUnit.Pixel);
            Box.BackColor = KitInk.Line;
            Box.ForeColor = KitInk.Text;
            Box.AccessibleName = cue;
            Box.Cue = cue;
            Box.GotFocus += delegate { Invalidate(); };
            Box.LostFocus += delegate { Invalidate(); };
            Box.KeyDown += (s, e) =>
            {
                if (e.KeyCode != Keys.Enter) return;
                e.SuppressKeyPress = true;
                if (Submit != null) Submit();
            };
            Controls.Add(Box);
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            int h = Box.PreferredHeight;
            Box.SetBounds((int)(10 * ui), (Height - h) / 2, Width - (int)(20 * ui), h);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            var g = e.Graphics;
            KitInk.Smooth(g);
            g.Clear(KitInk.Under(this));
            var r = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
            using (var path = Ink.Round(r, 8 * ui))
            using (var b = new SolidBrush(KitInk.Line)) g.FillPath(b, path);
            if (Box.Focused)
                using (var path = Ink.Round(r, 8 * ui))
                using (var pen = new Pen(KitInk.Text, 1.6f)) g.DrawPath(pen, path);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Box.Font != null) Box.Font.Dispose();
            base.Dispose(disposing);
        }
    }

    // Pairing QR: white rounded square, whole pixels per module, centred; the window stays out of screenshots meanwhile
    class KitQr : Control
    {
        [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

        readonly bool[,] modules;
        IntPtr hidden;
        readonly Timer watch = new Timer { Interval = 1000 };
        // True while the code is still the one drawn
        public Func<bool> StillValid;
        public event Action Expired;

        public KitQr(string text)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            try { modules = Qr.Encode(text); }
            catch (Exception ex) { Log.Write("qr: " + ex.Message); }
            AccessibleRole = AccessibleRole.Graphic;
            watch.Tick += delegate
            {
                if (StillValid == null || StillValid()) return;
                watch.Stop();
                var h = Expired;
                if (h != null) h();
            };
        }

        public bool Ready { get { return modules != null; } }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            var f = FindForm();
            try { if (f != null && f.IsHandleCreated && SetWindowDisplayAffinity(f.Handle, 0x11)) hidden = f.Handle; } catch (Exception) { }
            watch.Start();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(KitInk.Under(this));
            KitInk.Smooth(g);
            using (var path = Ink.Round(new RectangleF(0, 0, Width - 1, Height - 1), 12 * Math.Max(1, Height / 168f)))
                g.FillPath(Brushes.White, path);
            if (modules == null) return;
            int n = modules.GetLength(0), quiet = 2;
            int px = Math.Max(1, Math.Min(Width, Height) / (n + 2 * quiet));
            int side = n * px, x0 = (Width - side) / 2, y0 = (Height - side) / 2;
            g.SmoothingMode = SmoothingMode.None;
            g.PixelOffsetMode = PixelOffsetMode.None;
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                    if (modules[i, j]) g.FillRectangle(Brushes.Black, x0 + j * px, y0 + i * px, px, px);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                watch.Dispose();
                if (hidden != IntPtr.Zero) try { SetWindowDisplayAffinity(hidden, 0); } catch (Exception) { }
            }
            base.Dispose(disposing);
        }
    }

    // Window: theme colours, dark caption, manual DPI
    class KitWindow : Form
    {
        public float Ui = 1f;

        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);

        public KitWindow()
        {
            AutoScaleMode = AutoScaleMode.None;
            BackColor = KitInk.Window;
            ForeColor = KitInk.Text;
            KeyPreview = true;
            ShowInTaskbar = true;
            try { Icon = Brand.Tray(null); } catch (Exception) { }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { Ui = GetDpiForWindow(Handle) / 96f; } catch (EntryPointNotFoundException) { }
            if (Ui <= 0) Ui = 1;
            Native.DarkFrame(Handle, !Ink.Light);
            Native.RoundCorners(Handle);
        }

        // Soft arrival unless motion is reduced
        protected override void OnLoad(EventArgs e)
        {
            if (!Anim.Reduced) Opacity = 0;
            base.OnLoad(e);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (Opacity >= 1) return;
            var start = DateTime.UtcNow;
            var fade = new Timer { Interval = 15 };
            fade.Tick += delegate
            {
                if (IsDisposed) { fade.Stop(); fade.Dispose(); return; }
                double k = Math.Min(1, (DateTime.UtcNow - start).TotalMilliseconds / 160);
                Opacity = 1 - (1 - k) * (1 - k);
                if (k >= 1) { fade.Stop(); fade.Dispose(); }
            };
            fade.Start();
        }

        // Soft exit for modeless windows
        bool leaving;
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            base.OnFormClosing(e);
            if (e.Cancel || leaving || Modal || Anim.Reduced || !Visible || e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            leaving = true;
            double from = Opacity;
            var start = DateTime.UtcNow;
            var fade = new Timer { Interval = 15 };
            fade.Tick += delegate
            {
                if (IsDisposed) { fade.Stop(); fade.Dispose(); return; }
                double k = Math.Min(1, (DateTime.UtcNow - start).TotalMilliseconds / 120);
                Opacity = from * (1 - k * k);
                if (k < 1) return;
                fade.Stop();
                fade.Dispose();
                Close();
            };
            fade.Start();
        }

        protected override bool ProcessDialogKey(Keys key)
        {
            if (key == Keys.Escape) { Close(); return true; }
            return base.ProcessDialogKey(key);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_DPICHANGED)
            {
                Ui = ((int)m.WParam & 0xFFFF) / 96f;
                var r = (Native.RECT)Marshal.PtrToStructure(m.LParam, typeof(Native.RECT));
                Bounds = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                Relayout();
                return;
            }
            base.WndProc(ref m);
        }

        // Rebuild on scale, language, theme change
        public virtual void Relayout() { }

        public Font UiFont(float px) { return new Font(Ink.MenuFamily, px * Ui, GraphicsUnit.Pixel); }
    }

    // One line of text near the pointer; Enter keeps, Esc drops (island "Other…" answers)
    class KitPrompt : KitWindow
    {
        readonly KitField field;
        readonly KitButton ok;
        readonly string cue;

        public KitPrompt(string cue, string value, string button, Action<string> done)
        {
            this.cue = cue;
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            ShowInTaskbar = false;
            TopMost = true;
            Text = cue;
            StartPosition = FormStartPosition.Manual;
            field = new KitField(1, false, cue, 2000);
            field.Box.Text = value ?? "";
            ok = new KitButton { Text = button, Primary = true };
            Action take = delegate { string t = field.Box.Text; Close(); done(t); };
            field.Submit = take;
            ok.Click += delegate { take(); };
            Controls.Add(field);
            Controls.Add(ok);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            float s = Ui;
            ClientSize = new Size((int)(420 * s), (int)(54 * s));
            ok.Font = UiFont(12.5f);
            int bw = TextRenderer.MeasureText(ok.Text, ok.Font).Width + (int)(32 * s);
            ok.SetBounds(ClientSize.Width - bw - (int)(12 * s), (int)(12 * s), bw, (int)(30 * s));
            field.SetBounds((int)(12 * s), (int)(12 * s), ok.Left - (int)(20 * s), (int)(30 * s));
            field.Box.Font = UiFont(12.5f);
        }

        protected override void OnShown(EventArgs e) { base.OnShown(e); field.Box.Focus(); }
    }

    // Snapshot layer: the old page fades out, the new one settles in
    sealed class KitVeil : Control
    {
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

        readonly Control source;
        readonly Func<float, bool> step;
        Bitmap from, to;
        float t, dur = 0.2f, rise;
        bool playing;

        KitVeil(Control source)
        {
            this.source = source;
            step = Step;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);
            TabStop = false;
        }

        // Clicks pass through to the page below
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x84) { m.Result = (IntPtr)(-1); return; }
            base.WndProc(ref m);
        }

        static void Reach(Control c)
        {
            if (!c.IsHandleCreated) { var h = c.Handle; }
            foreach (Control k in c.Controls) Reach(k);
        }

        static Bitmap Snap(Control c)
        {
            int w = Math.Max(1, c.ClientSize.Width), h = Math.Max(1, c.ClientSize.Height);
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                var dc = g.GetHdc();
                try { SendMessage(c.Handle, 0x317, dc, (IntPtr)(4 | 8 | 0x10)); }
                finally { g.ReleaseHdc(dc); }
            }
            return bmp;
        }

        // Covers the page as it is now; null when motion is off
        public static KitVeil Begin(Control source, KitVeil running)
        {
            if (Anim.Reduced || !source.IsHandleCreated || !source.Visible || source.Parent == null || source.ClientSize.Width < 8 || source.ClientSize.Height < 8) { if (running != null) running.Finish(); return null; }
            Bitmap old;
            if (running != null && !running.IsDisposed) { old = running.Flatten(); running.Finish(); }
            else
            {
                try { old = Snap(source); }
                catch (Exception) { return null; }
            }
            var v = new KitVeil(source) { from = old };
            v.Bounds = new Rectangle(source.Location, source.ClientSize);
            source.Parent.Controls.Add(v);
            v.BringToFront();
            return v;
        }

        public void Play(float seconds, float riseBy)
        {
            if (IsDisposed) return;
            try
            {
                Reach(source);
                source.Update();
                to = Snap(source);
            }
            catch (Exception) { Finish(); return; }
            dur = Math.Max(0.05f, seconds * Anim.Pace);
            rise = riseBy;
            t = 0;
            playing = true;
            KitMotion.Run(step);
        }

        bool Step(float dt)
        {
            if (IsDisposed) return false;
            t += dt / dur;
            if (t >= 1) { Finish(); return false; }
            Invalidate();
            return true;
        }

        public void Finish()
        {
            if (IsDisposed) return;
            playing = false;
            var p = Parent;
            if (p != null) p.Controls.Remove(this);
            Dispose();
        }

        Bitmap Flatten()
        {
            var bmp = new Bitmap(Math.Max(1, Width), Math.Max(1, Height), PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp)) Draw(g);
            return bmp;
        }

        void Draw(Graphics g)
        {
            g.Clear(source.BackColor);
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            float tt = Ease.Clamp01(t);
            if (to != null && playing && rise == 0)
            {
                Blit(g, to, 1, 0);
                if (from != null) Blit(g, from, 1 - Ease.OutCubic(tt), 0);
                return;
            }
            if (from != null) Blit(g, from, playing ? 1 - Ease.Clamp01(tt / 0.3f) : 1, 0);
            if (to != null && playing)
            {
                float e = Ease.OutCubic((tt - 0.22f) / 0.78f);
                Blit(g, to, e, rise * (1 - e));
            }
        }

        static void Blit(Graphics g, Bitmap b, float alpha, float dy)
        {
            if (alpha <= 0.004f) return;
            var dest = new Rectangle(0, (int)Math.Round(dy), b.Width, b.Height);
            if (alpha >= 0.996f) { g.DrawImage(b, dest, 0, 0, b.Width, b.Height, GraphicsUnit.Pixel); return; }
            var m = new ColorMatrix { Matrix33 = alpha };
            using (var at = new ImageAttributes())
            {
                at.SetColorMatrix(m, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                g.DrawImage(b, dest, 0, 0, b.Width, b.Height, GraphicsUnit.Pixel, at);
            }
        }

        protected override void OnPaint(PaintEventArgs e) { Draw(e.Graphics); }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (from != null) { from.Dispose(); from = null; }
                if (to != null) { to.Dispose(); to = null; }
            }
            base.Dispose(disposing);
        }
    }

    // Panel whose wheel glides instead of jumping
    class SmoothPanel : Panel
    {
        readonly Func<float, bool> step;
        float goal, shown;
        bool gliding;

        public float Notch = 96;

        [DllImport("user32.dll")] static extern bool ShowScrollBar(IntPtr hw, int bar, bool show);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr hw, int index);

        public SmoothPanel() { step = Step; }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (IsHandleCreated && !HorizontalScroll.Visible && (GetWindowLong(Handle, -16) & 0x100000) != 0) ShowScrollBar(Handle, 0, false);
        }

        int Top0 { get { return -AutoScrollPosition.Y; } }

        int Range { get { return Math.Max(0, DisplayRectangle.Height - ClientSize.Height); } }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            var h = e as HandledMouseEventArgs;
            if (Anim.Reduced || !AutoScroll || Range <= 0) { base.OnMouseWheel(e); return; }
            if (h != null) h.Handled = true;
            if (!gliding) goal = shown = Top0;
            goal = Math.Max(0, Math.Min(Range, goal - e.Delta / 120f * Notch));
            gliding = true;
            KitMotion.Run(step);
        }

        bool Step(float dt)
        {
            if (IsDisposed || !IsHandleCreated) { gliding = false; return false; }
            if (Math.Abs(Top0 - shown) > 2) { goal = shown = Top0; gliding = false; return false; }
            shown += (goal - shown) * (1 - (float)Math.Exp(-dt / (0.07f * Anim.Pace)));
            bool more = Math.Abs(goal - shown) > 0.6f;
            if (!more) shown = goal;
            AutoScrollPosition = new Point(0, (int)Math.Round(shown));
            if (!more) gliding = false;
            return more;
        }

        protected override void Dispose(bool disposing) { gliding = false; base.Dispose(disposing); }
    }

    // Menus in island colours, rounded hover rows (Tepi's MenuLook without glass)
    class MenuLook : ToolStripProfessionalRenderer
    {
        static Color Bg { get { return Opaque(Ink.Mix(Ink.Base.Bg, Ink.Base.Text, 0.06f)); } }
        static Color Text { get { return Opaque(Ink.Base.Text); } }
        static Color Sub { get { return Opaque(Ink.Mix(Ink.Base.Bg, Ink.Base.Text, 0.5f)); } }
        static Color Hover { get { return Opaque(Ink.Mix(Ink.Base.Bg, Ink.Base.Text, 0.16f)); } }
        static Color Line { get { return Opaque(Ink.Mix(Ink.Base.Bg, Ink.Base.Text, 0.14f)); } }

        static Color Opaque(Color c) { return Color.FromArgb(255, c.R, c.G, c.B); }

        public MenuLook() : base(new Colors()) { RoundedEdges = false; }

        static Font menuFont;
        public static Font MenuFont { get { return menuFont ?? (menuFont = new Font(Ink.MenuFamily ?? "Segoe UI", 9.5f)); } }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) { e.Graphics.Clear(Bg); }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using (var pen = new Pen(Line)) e.Graphics.DrawRectangle(pen, 0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            var menu = e.Item.Owner;
            float gap = 4;
            var r = new RectangleF(gap - e.Item.Bounds.X, 1, menu.Width - gap * 2, e.Item.Height - 2);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Ink.Round(r, 6))
            using (var b = new SolidBrush(Hover)) e.Graphics.FillPath(b, path);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Text : Sub;
            e.TextFont = MenuFont;
            float px = MenuFont.SizeInPoints * e.Graphics.DpiY / 72;
            int lift = (int)Math.Round(Ink.CapShift(MenuFont) / MenuFont.Size * px);
            e.TextRectangle = new Rectangle(e.TextRectangle.X, lift, e.TextRectangle.Width, e.Item.Height);
            e.TextFormat = e.TextFormat & ~TextFormatFlags.Bottom | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (var pen = new Pen(Line)) e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var r = e.ImageRectangle;
            float cx = r.X + r.Width / 2f, cy = e.Item.Height / 2f, s = Math.Min(r.Width, r.Height) * 0.7f;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(Text, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                e.Graphics.DrawLines(pen, new[] { new PointF(cx - s * 0.42f, cy), new PointF(cx - s * 0.12f, cy + s * 0.3f), new PointF(cx + s * 0.45f, cy - s * 0.32f) });
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Sub;
            base.OnRenderArrow(e);
        }

        class Colors : ProfessionalColorTable
        {
            public override Color MenuBorder { get { return Line; } }
            public override Color ToolStripDropDownBackground { get { return Bg; } }
            public override Color ImageMarginGradientBegin { get { return Bg; } }
            public override Color ImageMarginGradientMiddle { get { return Bg; } }
            public override Color ImageMarginGradientEnd { get { return Bg; } }
            public override Color MenuItemSelected { get { return Hover; } }
            public override Color MenuItemBorder { get { return Hover; } }
            public override Color SeparatorDark { get { return Line; } }
            public override Color SeparatorLight { get { return Bg; } }
        }

        // Same look down every submenu
        public static void Apply(ToolStripDropDownMenu menu)
        {
            menu.Renderer = new MenuLook();
            menu.Font = MenuFont;
            Space(menu);
            foreach (ToolStripItem item in menu.Items)
            {
                var sub = item as ToolStripMenuItem;
                if (sub != null && sub.HasDropDownItems) Apply((ToolStripDropDownMenu)sub.DropDown);
            }
        }

        // End rows carry the dropdown padding
        static void Space(ToolStripDropDown menu)
        {
            ToolStripItem first = null, last = null;
            foreach (ToolStripItem item in menu.Items)
            {
                if (item is ToolStripMenuItem) { item.Padding = new Padding(4, 3, 4, 3); item.Margin = Padding.Empty; }
                if (!item.Available) continue;
                if (first == null) first = item;
                last = item;
            }
            if (first is ToolStripMenuItem) first.Margin = new Padding(0, 4, 0, first == last ? 4 : 0);
            if (last is ToolStripMenuItem && last != first) last.Margin = new Padding(0, 0, 0, 4);
        }
    }
}
