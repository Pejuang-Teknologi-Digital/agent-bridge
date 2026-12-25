// Playful eyes on top of IslandEyes: shy while a password is typed (eyes squeezed shut, a blush),
// looking down at the keyboard while typing, dizzy after the pointer is shaken, a happy squint
// when the pointer comes to rest on the island.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows.Automation;

namespace AgentBridge
{
    partial class Island
    {
        // Shake: reversals of at least this many px per sample, this many within the window
        const int ShakeMinPx = 28, ShakeTurns = 5;
        const double ShakeWindow = 1.1, DizzySeconds = 1.8, TypingIdle = 0.7, TypingStill = 0.9, PetSeconds = 1.2;

        // Settings > Island: shy eyes on password fields
        bool EyesShy { get { return br.C.Bool("eyesShy", true); } }

        Point moodLast;
        int moodDir;
        readonly double[] shakeAt = new double[8];
        int shakeN;
        DateTime dizzyUntil = DateTime.MinValue, pointerMovedUtc = DateTime.UtcNow, petUntil = DateTime.MinValue, petNextUtc = DateTime.MinValue;
        bool typing, shyShown;

        // Sampled by the eye timer and every eye frame: true when the face should change
        bool MoodSense()
        {
            var now = DateTime.UtcNow;
            // Tests steer a pilot pointer: no real input then
            if (pilotAt.HasValue) { typing = false; return false; }
            var c = System.Windows.Forms.Cursor.Position;
            bool changed = false;
            int dx = c.X - moodLast.X;
            if (c != moodLast) pointerMovedUtc = now;
            if (Math.Abs(dx) >= ShakeMinPx)
            {
                int dir = Math.Sign(dx);
                if (moodDir != 0 && dir != moodDir)
                {
                    double t = (now - DateTime.MinValue).TotalSeconds;
                    shakeAt[shakeN % shakeAt.Length] = t;
                    shakeN++;
                    int recent = 0;
                    for (int i = 0; i < Math.Min(shakeN, shakeAt.Length); i++) if (t - shakeAt[i] <= ShakeWindow) recent++;
                    if (recent >= ShakeTurns && now > dizzyUntil)
                    {
                        dizzyUntil = now.AddSeconds(DizzySeconds);
                        shakeN = 0;
                        changed = true;
                    }
                }
                moodDir = dir;
            }
            moodLast = c;
            // Keys pressed while the pointer rests: typing
            bool nowTyping = IdleSeconds() < TypingIdle && (now - pointerMovedUtc).TotalSeconds > TypingStill;
            if (nowTyping != typing) { typing = nowTyping; changed = true; }
            bool shy = Shy();
            if (shy != shyShown) { shyShown = shy; changed = true; }
            // Pointer comes to rest right on the face: a happy squint (not again for a while)
            if (now > petNextUtc && (now - pointerMovedUtc).TotalSeconds > 0.25 && OnFace(c))
            {
                petUntil = now.AddSeconds(PetSeconds);
                petNextUtc = now.AddSeconds(10);
                changed = true;
            }
            return changed;
        }

        bool OnFace(Point c)
        {
            var r = ShellOnScreen();
            r.Inflate(4 * scale, 6 * scale);
            return r.Width > 0 && r.Contains(c);
        }

        bool Shy() { return EyesShy && PasswordWatch.Focused && !pilotAt.HasValue; }
        bool Dizzy(DateTime now) { return now < dizzyUntil && !Anim.Reduced; }
        bool Petted(DateTime now) { return now < petUntil && !Anim.Reduced; }
        bool Typing() { return typing && !Anim.Reduced; }

        // Happy squint strength: in over 0.15 s, out over the last 0.3 s
        float PetMix(DateTime now)
        {
            if (!Petted(now)) return 0;
            double left = (petUntil - now).TotalSeconds, gone = PetSeconds - left;
            return Ease.Clamp01((float)Math.Min(gone / 0.15, left / 0.3));
        }

        bool PetMoving(DateTime now)
        {
            if (!Petted(now)) return false;
            double left = (petUntil - now).TotalSeconds;
            return PetSeconds - left < 0.15 || left < 0.3;
        }

        // Faces that replace the pair; false: draw the normal eyes
        bool PaintMoodFace(DateTime now, Color c, out double wait)
        {
            wait = 1;
            if (Shy())
            {
                PaintShy(c);
                wait = 0.5;
                return true;
            }
            if (Dizzy(now))
            {
                PaintDizzy(now, c);
                wait = 1 / EyeFps;
                return true;
            }
            return false;
        }

        // > <  with a blush under each eye
        void PaintShy(Color c)
        {
            float half = (EyeGap + EyeW) / 2 * eyeK, w = EyeW * 0.55f * eyeK, h = EyeH * 0.38f * eyeK;
            var pen = p.P(c, Math.Max(1.2f, 1.8f * eyeK));
            pen.StartCap = pen.EndCap = LineCap.Round;
            pen.LineJoin = LineJoin.Round;
            float lx = eyeCx - half, rx = eyeCx + half, y = eyeCy;
            g.DrawLines(pen, new[] { new PointF(lx - w, y - h), new PointF(lx + w, y), new PointF(lx - w, y + h) });
            g.DrawLines(pen, new[] { new PointF(rx + w, y - h), new PointF(rx - w, y), new PointF(rx + w, y + h) });
            pen.StartCap = pen.EndCap = LineCap.Flat;
            var blush = Color.FromArgb((int)(150 * p.Alpha), 255, 120, 150);
            float bw = EyeW * 0.9f * eyeK, bh = EyeH * 0.32f * eyeK, by = y + EyeH * 0.5f * eyeK;
            using (var b = new SolidBrush(blush))
            {
                g.FillEllipse(b, lx - bw - w * 0.6f, by - bh / 2, bw, bh);
                g.FillEllipse(b, rx + w * 0.6f, by - bh / 2, bw, bh);
            }
        }

        // Spinning spirals
        void PaintDizzy(DateTime now, Color c)
        {
            float half = (EyeGap + EyeW) / 2 * eyeK, r = EyeH * 0.5f * eyeK;
            float spin = (float)((now - DateTime.MinValue).TotalSeconds * 540 % 360);
            var pen = p.P(c, Math.Max(1f, 1.4f * eyeK));
            pen.StartCap = pen.EndCap = LineCap.Round;
            foreach (int side in new[] { -1, 1 })
            {
                float x = eyeCx + side * half;
                float a = side < 0 ? spin : -spin;
                g.DrawArc(pen, x - r, eyeCy - r, r * 2, r * 2, a, 270);
                float r2 = r * 0.45f;
                g.DrawArc(pen, x - r2, eyeCy - r2, r2 * 2, r2 * 2, a + 180, 240);
            }
            pen.StartCap = pen.EndCap = LineCap.Flat;
        }
    }

    // Whether the focused control anywhere on the desktop is a password box (UI Automation focus events).
    // Reads one property of the focused element; nothing typed is ever read.
    static class PasswordWatch
    {
        static volatile bool focused;
        static Thread worker;
        static AutomationFocusChangedEventHandler handler;
        static readonly object gate = new object();
        static readonly int self = System.Diagnostics.Process.GetCurrentProcess().Id;
        public static event Action Changed;

        public static bool Focused { get { return focused; } }

        public static void Want(bool on)
        {
            lock (gate)
            {
                if (on == (worker != null)) return;
                if (on)
                {
                    worker = new Thread(Start) { IsBackground = true, Name = "password-watch" };
                    worker.SetApartmentState(ApartmentState.MTA);
                    worker.Start();
                }
                else
                {
                    var h = handler;
                    worker = null;
                    handler = null;
                    Set(false);
                    if (h != null) new Thread(() => { try { Automation.RemoveAutomationFocusChangedEventHandler(h); } catch (Exception) { } }) { IsBackground = true }.Start();
                }
            }
        }

        static void Start()
        {
            try
            {
                var h = new AutomationFocusChangedEventHandler(OnFocus);
                Automation.AddAutomationFocusChangedEventHandler(h);
                lock (gate) { if (worker == Thread.CurrentThread) handler = h; else { Automation.RemoveAutomationFocusChangedEventHandler(h); } }
            }
            catch (Exception ex) { Log.Write("password watch: " + ex.Message); }
        }

        static void OnFocus(object sender, AutomationFocusChangedEventArgs e)
        {
            bool pw = false;
            try
            {
                var el = sender as AutomationElement;
                if (el != null && el.Current.ProcessId != self) pw = el.Current.IsPassword;
                else if (el != null) return;
            }
            catch (Exception) { }
            Set(pw);
        }

        static void Set(bool v)
        {
            if (focused == v) return;
            focused = v;
            var c = Changed;
            if (c != null) try { c(); } catch (Exception) { }
        }
    }
}
