// Adapted from Tepi (MIT): Mini.cs and Place.cs. At rest the island tucks into a small notch flush with
// the top edge of its screen (below a top taskbar): eyes only, and every click passes to the window
// behind, so browser tabs under it stay usable. Holding the pointer still against the edge beside it
// brings the full island out; away from it for a moment, it tucks back in. Whatever is shown, clicks
// outside the drawn shape (shadow, halo, empty canvas) pass through as well.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AgentBridge
{
    partial class Island
    {
        // Notch sizes at 1x: eyes, clock; a mark (working spinner or unread dot) adds room
        const float MiniEyesW = 40, MiniEyesH = 14, MiniEyeK = 0.6f, MiniClockW = 50, MiniClockH = 16, MiniMarkW = 16, MiniShoulder = 10;
        // Dwell, away and poll timings
        const int MiniEdgeMs = 150, MiniDwellMs = 350, MiniAwayMs = 600, PollSlowMs = 100, PollNearMs = 50, PollFastMs = 30;
        // Reach beside, band below, still radius
        const float MiniMargin = 32, MiniBand = 12, MiniStill = 10;
        // A working agent shows its pill this long after a change, then tucks back into the notch
        const double AgentShowSeconds = 5;
        const int ExStyle = -20, ExTransparent = 0x20;

        readonly Timer through = new Timer { Interval = PollSlowMs };
        // 0 attached to the top edge, Gap floating under it
        readonly Spring topGap = new Spring(0, 380, 24, 0.02f);
        bool miniPeek, miniBlocked, clickThrough = true;
        DateTime miniDwellUtc = DateTime.MinValue, miniNearUtc;
        Point miniAnchor;
        string agentSeen = "";
        DateTime agentSeenUtc = DateTime.MinValue;
        float shellR;
        // Tests steer the pointer here (screen px); null: the real one
        Point? pilotAt = null;
        bool pilotDown = false;

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] static extern int SetExStyle(IntPtr hwnd, int index, int value);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);

        void MiniInit() { through.Tick += delegate { PollPointer(); }; }

        // In use, or floating away from the top edge (no notch there): the island stays out
        bool MiniHeld() { return pointerOver || dragArm || dragging || floating; }

        // Idle face: the notch or the peeking pill
        bool FaceView { get { return current == View.Idle || current == View.Mini; } }

        // Working agent: a pill for a few seconds after it changes (session, state, how many), else tucked
        bool AgentFresh(AgentSession s)
        {
            string face = s.Id + "|" + s.State + "|" + BusyCount();
            if (face != agentSeen) { agentSeen = face; agentSeenUtc = DateTime.UtcNow; }
            return (DateTime.UtcNow - agentSeenUtc).TotalSeconds < AgentShowSeconds;
        }

        SizeF MiniSize()
        {
            float extra = Busy() != null || doneUnseen > 0 ? MiniMarkW : 0;
            return EyesOn ? new SizeF(MiniEyesW + extra, MiniEyesH) : new SizeF(MiniClockW + extra, MiniClockH);
        }

        // Eyes lead; a spinner while an agent works, or a dot for unseen results
        void DrawMini(float w, float h)
        {
            float cy = h / 2;
            var busy = Busy();
            bool mark = busy != null || doneUnseen > 0;
            float face = mark ? (w - MiniMarkW) / 2 + 3 : w / 2;
            if (EyesOn) DrawEyes(face, cy, MiniEyeK);
            else p.TextCenter(DateTime.Now.ToString("HH:mm"), Ink.Semi(10.5f), p.T.Text, face, cy);
            if (busy != null) CalmSpinner(w - 11, cy, 3.4f, p.T.Text);
            else if (doneUnseen > 0) p.Circle(w - 11, cy, 2.4f, p.T.Text);
        }

        // Attached: square top merged into the screen edge with flared shoulders; floating: the capsule
        static GraphicsPath ShellPath(RectangleF r, float radius, float gap)
        {
            if (gap < 2) return Ink.Notch(r, radius, MiniShoulder * (1 - gap / 2));
            return Ink.Round(r, radius);
        }

        // Inside the drawn body (rounded corners counted), canvas units
        bool InShell(PointF pt)
        {
            var r = shell;
            if (r.Width <= 0 || !r.Contains(pt)) return false;
            float rad = Math.Max(0, Math.Min(shellR, Math.Min(r.Width, r.Height) / 2));
            // Attached: the top corners are square
            float top = ShapeGap < 2 ? r.Top - rad : r.Top + rad;
            float cx = Clamp(pt.X, r.Left + rad, r.Right - rad), cy = Clamp(pt.Y, top, r.Bottom - rad);
            float dx = pt.X - cx, dy = pt.Y - cy;
            return dx * dx + dy * dy <= (rad + 0.5f) * (rad + 0.5f);
        }

        // Last drawn body in screen px
        RectangleF ShellOnScreen()
        {
            return new RectangleF(frameLeft + shell.X * scale, frameTop + shell.Y * scale, shell.Width * scale, shell.Height * scale);
        }

        // A click at this screen point lands on the island; anything else passes to the window behind
        bool TakesClickAt(Point c)
        {
            if (current == View.Mini || opacity.Value < 0.5f || opacity.Target == 0) return false;
            return InShell(new PointF((c.X - frameLeft) / scale, (c.Y - frameTop) / scale));
        }

        void SetThrough(bool want)
        {
            if (!IsHandleCreated || want == clickThrough) return;
            int ex = Native.GetWindowLong(Handle, ExStyle);
            SetExStyle(Handle, ExStyle, want ? ex | ExTransparent : ex & ~ExTransparent);
            clickThrough = want;
        }

        Point PointerAt(out bool down)
        {
            if (pilotAt.HasValue) { down = pilotDown; return pilotAt.Value; }
            down = (GetAsyncKeyState(1) & 0x8000) != 0 || (GetAsyncKeyState(2) & 0x8000) != 0 || (GetAsyncKeyState(4) & 0x8000) != 0;
            return Cursor.Position;
        }

        // Every poll: click-through follows the pointer; the notch watches its edge
        void PollPointer()
        {
            if (!IsHandleCreated || IsDisposed) return;
            bool down;
            var c = PointerAt(out down);
            var now = DateTime.UtcNow;
            // Held for a drag: mouse messages come through capture
            if (dragArm) { through.Interval = PollFastMs; return; }
            if (opacity.Target == 0 || current == View.Mini)
            {
                SetThrough(true);
                PointerGone();
                if (current == View.Mini && opacity.Target > 0) MiniDwell(c, down, now);
                else MiniRest();
                return;
            }
            bool takes = TakesClickAt(c);
            SetThrough(!takes);
            // A still pointer under a body that just grew: hover starts without a mouse message
            // (not for a pill or toast that popped up under a resting pointer: that waits for a real move)
            bool settled = miniPeek || current == View.Panel || current == View.Approve || wizard != 0;
            if (takes && settled && !pointerOver && !down) OnMouseMove(new MouseEventArgs(MouseButtons.None, 0, c.X - frameLeft, c.Y - frameTop, 0));
            else if (!takes) PointerGone();
            through.Interval = PollNearMs;
            if (miniPeek) PeekAway(c, now);
        }

        // Pointer left the body (no mouse message reaches a click-through window)
        void PointerGone()
        {
            if (!pointerOver && hoverKey == null && pressKey == null) return;
            mouse = new PointF(-1, -1);
            hoverKey = null;
            pressKey = null;
            if (pointerOver) { pointerOver = false; PointerLeft(); }
            Kick();
        }

        // Brought out by the edge: back in once the pointer stays away
        void PeekAway(Point c, DateTime now)
        {
            var s = ShellOnScreen();
            float m = 8 * scale;
            // The strip between the edge and the island counts as near
            var near = RectangleF.FromLTRB(s.Left - m, Math.Min(topY, s.Top) - 1, s.Right + m, s.Bottom + m);
            if (MiniHeld() || panel || near.Contains(c)) { miniNearUtc = now; return; }
            if ((now - miniNearUtc).TotalMilliseconds < MiniAwayMs) return;
            miniPeek = false;
            Kick();
        }

        // Still pointer at the edge beside the notch, no button: out it comes
        void MiniDwell(Point c, bool down, DateTime now)
        {
            var s = ShellOnScreen();
            int reach = (int)Math.Round(MiniMargin * scale);
            int depth = c.Y - topY;
            int band = Math.Max((int)Math.Ceiling(s.Bottom - topY), (int)Math.Round(MiniBand * scale));
            bool beside = c.X >= s.Left - reach && c.X < s.Right + reach;
            bool edge = depth >= 0 && depth <= 1;
            bool zone = depth >= 0 && depth <= band && beside;
            if (!zone || down)
            {
                // A click there means a tab: wait until the pointer leaves
                miniBlocked = zone;
                MiniRest();
                return;
            }
            if (miniBlocked) return;
            float still = MiniStill * scale;
            // Along the edge must hold still; into it may press
            if (miniDwellUtc == DateTime.MinValue || Math.Abs(c.X - miniAnchor.X) > still || (!edge && Math.Abs(c.Y - miniAnchor.Y) > still))
            {
                miniDwellUtc = now;
                miniAnchor = c;
                through.Interval = PollFastMs;
                return;
            }
            // Pushed to the edge: quick; the band: deliberate
            if ((now - miniDwellUtc).TotalMilliseconds >= (edge ? MiniEdgeMs : MiniDwellMs)) RevealMini(now);
        }

        void MiniRest()
        {
            miniDwellUtc = DateTime.MinValue;
            if (through.Interval != PollSlowMs) through.Interval = PollSlowMs;
        }

        void RevealMini(DateTime now)
        {
            miniPeek = true;
            miniNearUtc = now;
            miniDwellUtc = DateTime.MinValue;
            through.Interval = PollNearMs;
            Kick();
        }
    }
}
