// Adapted from Tepi (MIT): Eyes.cs. Idle eyes: blink, look around, follow the pointer, short moods.
// Tepi redraws them alone in live slots; here the island runs whole frames while they move and a
// timer wakes it for the next blink, glance or pointer move.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AgentBridge
{
    enum EyeMood { None, Happy, Surprised, Sleepy, Glance, Sad, Worried }

    partial class Island
    {
        // Eye size, spacing, gaze reach at 1x
        const float EyeW = 6f, EyeH = 9f, EyeGap = 9.5f, EyeReachX = 3f, EyeReachY = 1.5f, IdleEyeK = 1.2f;
        const float EyeNear = 700, MoodSeconds = 1.5f, MoodOut = 0.3f, EyeFps = 30;
        readonly Spring lookX = new Spring(0, 120, 20, 0.04f), lookY = new Spring(0, 120, 20, 0.04f), eyeLid = new Spring(0, 60, 15, 0.01f);
        readonly Random eyeRandom = new Random();
        readonly GraphicsPath eyeShape = new GraphicsPath();
        readonly PointF[] eyeAt = new PointF[1];
        DateTime blinkUtc = DateTime.MinValue, eyeStepUtc, saccadeUtc = DateTime.MinValue, saccadeBackUtc, moodUtc, moodQueuedUtc, drowsyAtUtc;
        bool blinkTwice, saccading, drowsy, eyesNear;
        float saccadeX, saccadeY, eyeCx, eyeCy, eyeK = 1, slant;
        int moodSide, gazeMode, eyeSig = int.MinValue;
        EyeMood mood, moodQueued;
        bool moodFailed;
        PointF eyeScreen;
        // Seconds until the eyes want a frame again (set by every paint); <= 1/EyeFps keeps frames coming
        double eyeWait = 1;
        DateTime eyeDueUtc = DateTime.MaxValue;
        readonly Timer eyeTimer = new Timer { Interval = 100 };

        // Settings > Island: eyes on the idle island (else the clock), follow the pointer
        bool EyesOn { get { return br.C.Bool("idleEyes", true); } }
        bool EyesFollow { get { return !Anim.Reduced && br.C.Bool("eyesFollow", true); } }

        void EyesInit()
        {
            eyeTimer.Tick += delegate { EyesTick(); };
            PasswordWatch.Changed += () => Post(() => { eyeDueUtc = DateTime.UtcNow; if (FaceView) Kick(); });
        }

        // Idle and at rest: wake for the next blink or glance, or when the pointer moves the gaze
        void EyesSchedule()
        {
            bool want = FaceView && EyesOn && !anim.Enabled && opacity.Target > 0 && IsHandleCreated;
            if (!want) { eyeTimer.Stop(); return; }
            double wait = Math.Max(0.03, (eyeDueUtc - DateTime.UtcNow).TotalSeconds);
            // Pointer, typing and shake are sampled at 10 Hz
            wait = Math.Min(wait, 0.1);
            eyeTimer.Interval = (int)Math.Max(30, Math.Min(10000, wait * 1000));
            eyeTimer.Start();
        }

        void EyesTick()
        {
            if (!FaceView || !EyesOn || anim.Enabled) { eyeTimer.Stop(); return; }
            bool due = DateTime.UtcNow >= eyeDueUtc;
            if (!due && EyesFollow)
            {
                int s = SenseAt(Cursor.Position);
                due = s != eyeSig;
            }
            if (!due) due = MoodSense();
            if (!due) { EyesSchedule(); return; }
            eyeTimer.Stop();
            lastTick = clock.ElapsedTicks;
            anim.Start();
            Frame();
        }

        bool EyesLive() { return FaceView && EyesOn && eyeWait <= 1.5 / EyeFps; }

        // Centred at k size
        void DrawEyes(float cx, float cy, float k)
        {
            eyeCx = cx;
            eyeCy = cy;
            eyeK = k;
            eyeAt[0] = new PointF(cx, cy);
            g.TransformPoints(CoordinateSpace.Device, CoordinateSpace.World, eyeAt);
            eyeScreen = new PointF(frameLeft + eyeAt[0].X, frameTop + eyeAt[0].Y);
            var now = DateTime.UtcNow;
            double wait = PaintEyes(now);
            // Only the view on screen steers the frames (not the one morphing out)
            if (record)
            {
                eyeWait = wait;
                eyeDueUtc = now.AddSeconds(wait);
            }
        }

        // Quantized gaze; a change wakes the eyes
        int SenseAt(Point c)
        {
            float tx, ty;
            if (!AimAt(c, out tx, out ty)) return int.MinValue;
            return (int)Math.Round(tx * 3) * 1000 + (int)Math.Round(ty * 3);
        }

        bool AimAt(Point c, out float tx, out float ty)
        {
            tx = ty = 0;
            float dx = (c.X - eyeScreen.X) / scale, dy = (c.Y - eyeScreen.Y) / scale;
            if (dx * dx + dy * dy > EyeNear * EyeNear) return false;
            tx = EyeReachX * dx / (Math.Abs(dx) + 80);
            ty = EyeReachY * dy / (Math.Abs(dy) + 50);
            return true;
        }

        double Between(double a, double b) { return a + (b - a) * eyeRandom.NextDouble(); }

        // Gaze springs: snappy saccade, slow drift, tracking
        void Gaze(int mode)
        {
            if (mode == gazeMode) return;
            gazeMode = mode;
            float response = mode == 1 ? 0.12f : mode == 2 ? 0.45f : 0.24f, damping = mode == 2 ? 1f : 0.88f;
            Springs.Tune(lookX, response, damping);
            Springs.Tune(lookY, response, damping);
        }

        // Draws the pair; seconds to the next redraw
        double PaintEyes(DateTime now)
        {
            float dt = (float)Math.Min(0.25, Math.Max(0, (now - eyeStepUtc).TotalSeconds));
            eyeStepUtc = now;
            bool reduced = Anim.Reduced;
            MoodSense();
            double faceWait;
            if (PaintMoodFace(now, p.T.Text, out faceWait)) return faceWait;
            float k = MoodMix(now);
            bool sleepy = !reduced && (Drowsy(now) || (mood == EyeMood.Sleepy && k > 0));
            float tx = 0, ty = 0;
            eyesNear = false;
            if (!reduced && EyesFollow && !dragging)
            {
                var c = Cursor.Position;
                eyesNear = AimAt(c, out tx, out ty);
                eyeSig = eyesNear ? SenseAt(c) : int.MinValue;
            }
            if (eyesNear) { saccading = false; Gaze(0); }
            else if (!reduced && !sleepy) Saccade(now, out tx, out ty);
            else { tx = ty = 0; Gaze(2); }
            // Moods steer gaze
            if (k > 0 && moodSide != 0) { tx = moodSide * EyeReachX; ty = 0.3f; Gaze(0); }
            if (k > 0 && (mood == EyeMood.Sad || mood == EyeMood.Worried)) { tx = 0; ty = mood == EyeMood.Sad ? 0.9f : -0.5f; Gaze(0); }
            // Typing: a look down at the keyboard
            if (Typing() && !sleepy && k <= 0) { tx = 0; ty = EyeReachY * 1.3f; Gaze(0); }
            lookX.Target = tx;
            lookY.Target = ty;
            lookX.Step(dt);
            lookY.Step(dt);
            eyeLid.Target = sleepy ? 1 : Typing() ? 0.35f : 0;
            eyeLid.Step(dt);
            float close = BlinkClose(now, sleepy);
            bool still = lookX.Settled && lookY.Settled && eyeLid.Settled && close <= 0 && !MoodMoving(now) && !PetMoving(now);
            // Outer corners sag; worried wider and lighter
            slant = mood == EyeMood.Sad ? k : mood == EyeMood.Worried ? 0.6f * k : 0;
            float wide = mood == EyeMood.Surprised ? k : mood == EyeMood.Worried ? 0.5f * k : 0;
            PaintEyePair(eyeCx + lookX.Value * eyeK, eyeCy + lookY.Value * eyeK, close, Math.Max(mood == EyeMood.Happy ? k : 0, PetMix(now)), wide,
                         Ease.Clamp01(eyeLid.Value), Math.Abs(lookX.Value) / EyeReachX, still, p.T.Text);
            if (!still) return 1 / EyeFps;
            // At rest: wake for the next event
            double wait = (blinkUtc - now).TotalSeconds;
            if (!eyesNear && !reduced && !sleepy) wait = Math.Min(wait, ((saccading ? saccadeBackUtc : saccadeUtc) - now).TotalSeconds);
            if (Petted(now)) wait = Math.Min(wait, (petUntil - now).TotalSeconds);
            if (mood != EyeMood.None) wait = Math.Min(wait, (moodUtc - now).TotalSeconds + (wait < 0 ? 0 : MoodSeconds));
            return Math.Max(1 / EyeFps, wait);
        }

        // Idle glances that drift back
        void Saccade(DateTime now, out float tx, out float ty)
        {
            if (saccadeUtc == DateTime.MinValue) saccadeUtc = now.AddSeconds(Between(5, 10));
            if (!saccading && now >= saccadeUtc)
            {
                saccading = true;
                saccadeBackUtc = now.AddSeconds(Between(0.6, 1.4));
                saccadeX = (float)Between(-2.4, 2.4);
                saccadeY = (float)Between(-0.9, 0.9);
                Gaze(1);
            }
            else if (saccading && now >= saccadeBackUtc)
            {
                saccading = false;
                saccadeUtc = now.AddSeconds(Between(6, 12));
                Gaze(2);
            }
            tx = saccading ? saccadeX : 0;
            ty = saccading ? saccadeY : 0;
        }

        // 0 open, 1 shut; eased both ways
        float BlinkClose(DateTime now, bool slow)
        {
            if (blinkUtc == DateTime.MinValue) NextBlink(now, slow);
            bool reduced = Anim.Reduced;
            float shut = slow ? 0.16f : reduced ? 0.11f : 0.07f, hold = slow ? 0.12f : reduced ? 0.06f : 0.04f, open = slow ? 0.26f : reduced ? 0.18f : 0.12f;
            float one = shut + hold + open, gap = 0.09f;
            double t = (now - blinkUtc).TotalSeconds;
            if (t < 0) return 0;
            if (t >= (blinkTwice ? one * 2 + gap : one)) { NextBlink(now, slow); return 0; }
            if (blinkTwice && t >= one)
            {
                t -= one + gap;
                if (t < 0) return 0;
            }
            if (t < shut) { float u = (float)(t / shut); return u * u * u; }
            if (t < shut + hold) return 1;
            float v = 1 - (float)((t - shut - hold) / open);
            return v * v * v;
        }

        void NextBlink(DateTime now, bool slow)
        {
            bool reduced = Anim.Reduced;
            blinkUtc = now.AddSeconds(slow ? Between(3, 6) : reduced ? Between(4, 8) : Between(2.5, 6));
            blinkTwice = !slow && !reduced && eyeRandom.NextDouble() < 0.18;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct LASTINPUTINFO { public uint cbSize, dwTime; }

        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

        static double IdleSeconds()
        {
            var li = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO)) };
            try { if (GetLastInputInfo(ref li)) return unchecked((uint)Environment.TickCount - li.dwTime) / 1000.0; }
            catch (Exception) { }
            return 0;
        }

        // Long without input, or late at night
        bool Drowsy(DateTime now)
        {
            if ((now - drowsyAtUtc).TotalSeconds < 1) return drowsy;
            drowsyAtUtc = now;
            int hour = DateTime.Now.Hour;
            drowsy = hour >= 23 || hour < 5 || IdleSeconds() > 300;
            return drowsy;
        }

        // Mood strength: springs in, holds, fades out
        float MoodMix(DateTime now)
        {
            if (mood == EyeMood.None) return 0;
            float t = (float)(now - moodUtc).TotalSeconds;
            if (t < 0) return 0;
            if (t >= MoodSeconds + MoodOut) { mood = EyeMood.None; moodSide = 0; return 0; }
            float k = Anim.Reduced ? Ease.Clamp01(t / 0.15f) : Springs.Progress(t, 0.32f, mood == EyeMood.Surprised ? 0.55f : 0.9f);
            if (t > MoodSeconds) k *= 1 - Ease.OutCubic((t - MoodSeconds) / MoodOut);
            return k;
        }

        bool MoodMoving(DateTime now)
        {
            if (mood == EyeMood.None) return false;
            float t = (float)(now - moodUtc).TotalSeconds;
            return t >= 0 && (t < 0.6f || t > MoodSeconds);
        }

        // Queue a mood: the face shows it when the idle island comes back
        void EyesReact(EyeMood m, int side, bool failed = false)
        {
            if (!EyesOn || Anim.Reduced) return;
            moodQueued = m;
            moodSide = side;
            moodFailed = failed;
            moodQueuedUtc = DateTime.UtcNow;
            if (FaceView) { EyesShown(); Kick(); }
        }

        // Idle view just appeared
        void EyesShown()
        {
            if (moodQueued == EyeMood.None) return;
            var m = moodQueued;
            moodQueued = EyeMood.None;
            if ((DateTime.UtcNow - moodQueuedUtc).TotalSeconds > 20) return;
            // A failed run gets a sad face
            if (m == EyeMood.Happy && moodFailed) m = EyeMood.Sad;
            mood = m;
            moodUtc = DateTime.UtcNow.AddSeconds(0.25);
            eyeDueUtc = DateTime.UtcNow;
        }

        // Pair with parallax, one shape language
        void PaintEyePair(float cx, float cy, float close, float happy, float wow, float lid, float side, bool snap, Color c)
        {
            float half = (EyeGap + EyeW) / 2 * eyeK * (1 - 0.06f * Ease.Clamp01(side));
            PaintEye(cx - half, cy, close, happy, wow, lid, snap, c, -1);
            PaintEye(cx + half, cy, close, happy, wow, lid, snap, c, 1);
        }

        void PaintEye(float x, float cy, float close, float happy, float wow, float lid, bool snap, Color c, int outer)
        {
            if (slant > 0.01f)
            {
                PaintSlanted(x, cy, close, happy, wow, lid, snap, c, outer);
                return;
            }
            PaintEyeShape(x, cy, close, happy, wow, lid, snap, c);
        }

        // Clip the eye under a tilted lid line
        void PaintSlanted(float x, float cy, float close, float happy, float wow, float lid, bool snap, Color c, int outer)
        {
            float w = EyeW * eyeK, h = EyeH * eyeK, drop = h * 0.9f * slant;
            float lowX = x + outer * w, highX = x - outer * w, top = cy - h;
            var st = g.Save();
            eyeShape.Reset();
            eyeShape.AddPolygon(new[] { new PointF(highX, top + h * 0.5f - drop * 0.15f), new PointF(lowX, top + h * 0.5f + drop), new PointF(lowX, cy + h), new PointF(highX, cy + h) });
            g.SetClip(eyeShape, CombineMode.Intersect);
            PaintEyeShape(x, cy, close, happy, wow, lid, snap, c);
            g.Restore(st);
        }

        void PaintEyeShape(float x, float cy, float close, float happy, float wow, float lid, bool snap, Color c)
        {
            float w = EyeW * eyeK * (1 + 0.27f * wow), h = EyeH * eyeK * (1 + 0.16f * wow);
            // Blink folds toward a point below centre
            float hv = Math.Max(0.7f * eyeK, h * (1 - 0.92f * close) * (1 - 0.72f * happy));
            float top = cy - h / 2 + (h - hv) * 0.62f, left = x - w / 2;
            if (snap)
            {
                // Resting: edges on device pixels
                left = (float)Math.Round(left * scale) / scale;
                w = (float)Math.Round(w * scale) / scale;
                top = (float)Math.Round(top * scale) / scale;
            }
            float alpha = p.Alpha;
            if (happy < 0.99f)
            {
                p.Alpha = alpha * (1 - happy);
                float lidY = cy - h / 2 + lid * h * 0.5f;
                if (lid > 0.02f && lidY > top) Lidded(new RectangleF(left, lidY, w, top + hv - lidY), lid, c);
                else p.FillRound(new RectangleF(left, top, w, hv), Math.Min(w, hv) / 2, c);
            }
            if (happy > 0.01f)
            {
                // Smiling eye: an arch, round caps
                p.Alpha = alpha * happy;
                float rw = w * 0.62f;
                g.DrawArc(p.P(c, Math.Max(1.3f, 2f * eyeK)), x - rw, cy - rw * 0.55f + 1.4f * eyeK * (1 - happy), rw * 2, rw * 1.7f, 200, 140);
            }
            p.Alpha = alpha;
        }

        // Flat top under a lowered lid
        void Lidded(RectangleF r, float lid, Color c)
        {
            if (r.Height < 0.5f) return;
            float bottom = Math.Min(r.Width, r.Height * 2) / 2, top = Math.Min(r.Height / 2, r.Width / 2 * (1 - lid));
            eyeShape.Reset();
            float lower = bottom * 2, upper = top * 2;
            // Round underside, then the lid edge
            eyeShape.AddArc(r.Right - lower, r.Bottom - lower, lower, lower, 0, 90);
            eyeShape.AddArc(r.X, r.Bottom - lower, lower, lower, 90, 90);
            if (top <= 0.25f) eyeShape.AddLine(r.X, r.Y, r.Right, r.Y);
            else
            {
                eyeShape.AddArc(r.X, r.Y, upper, upper, 180, 90);
                eyeShape.AddArc(r.Right - upper, r.Y, upper, upper, 270, 90);
            }
            eyeShape.CloseFigure();
            g.FillPath(p.B(c), eyeShape);
        }
    }
}
