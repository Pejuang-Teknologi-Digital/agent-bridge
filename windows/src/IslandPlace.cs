// Where the island hangs. Default: the notch attached to the top edge of a screen, dragged sideways
// along it, onto another monitor's top too. Dropped away from the top edge it floats there as Tepi's
// small capsule; cards, the panel and toasts then grow from that point, downward in the upper half
// of the screen and upward in the lower half, always kept inside the work area.
// Config: "islandScreen" (monitor device name, "" = main screen), "islandX" (centre offset in
// thousandths of that screen's width, 0 = centred), "islandMode" ("top" | "float") and "islandY"
// (floating centre in thousandths of the work-area height; absent or negative = attached to the top).
using System;
using System.Drawing;
using System.Windows.Forms;

namespace AgentBridge
{
    partial class Island
    {
        const int DragSlopPx = 5, SnapCenterPx = 14, AttachPx = 24, SnapEdgePx = 12;
        // Floating capsule height (Tepi's idle pill) and its distance from a snapped screen edge, 1x px
        const float RestH = 34, EdgeInset = 8;
        Screen screen;
        bool dragArm, dragging;
        Point dragFrom;
        int dragGrab, dragGrabY;
        // Floating away from the top edge; centre of the resting capsule (screen px)
        bool floating;
        int centerY;
        // Tests stand in a work area here; null: the screen's own
        Rectangle? pilotWork = null;

        // Chosen screen, else the main one (unplugged monitor: back to the main screen)
        Screen ChosenScreen()
        {
            string name = br.C.Str("islandScreen", "");
            if (name.Length > 0)
                foreach (var s in Screen.AllScreens)
                    if (s.DeviceName == name) return s;
            return Screen.PrimaryScreen;
        }

        IntPtr Monitor()
        {
            var b = (screen ?? Screen.PrimaryScreen).Bounds;
            return Native.MonitorFromPoint(new Native.POINT(b.Left + b.Width / 2, b.Top + 1), 2);
        }

        Rectangle Work()
        {
            if (pilotWork.HasValue) return pilotWork.Value;
            return (screen ?? Screen.PrimaryScreen).WorkingArea;
        }

        // Saved place on the chosen screen; a floating point off the (resized) work area comes back into view
        void UsePlace()
        {
            screen = ChosenScreen();
            var b = screen.Bounds;
            var wa = Work();
            int off = Math.Max(-500, Math.Min(500, br.C.Int("islandX", 0)));
            centerX = b.Left + b.Width / 2 + (int)Math.Round(off / 1000.0 * b.Width);
            topY = wa.Top;
            int y = br.C.Int("islandY", -1);
            floating = br.C.Str("islandMode", "top") == "float" && y >= 0;
            if (!floating) return;
            centerX = Math.Max(wa.Left, Math.Min(wa.Right, centerX));
            centerY = wa.Top + (int)Math.Round(Math.Min(1000, y) / 1000.0 * wa.Height);
            centerY = Math.Max(wa.Top, Math.Min(wa.Bottom, centerY));
        }

        // Floating in the lower half: everything opens upward
        bool GrowUp { get { if (!floating) return false; var wa = Work(); return centerY > wa.Top + wa.Height / 2; } }

        // Shape: attached (notch merged into the edge) below 2, the capsule above
        float ShapeGap { get { return floating ? Gap : topGap.Value; } }

        // Canvas y of the body: the gap under the edge, or room for the shadow when floating
        float ShellTop() { return floating ? Pad : Math.Max(0, topGap.Value); }

        // Window top edge for this frame (body h in canvas units)
        int FrameTop(float h)
        {
            if (!floating) return topY;
            var wa = Work();
            float hpx = h * scale, rest = RestH * scale / 2;
            float top = GrowUp ? centerY + rest - hpx : centerY - rest;
            top = Math.Max(wa.Top, Math.Min(wa.Bottom - hpx, top));
            return (int)Math.Round(top - Pad * scale);
        }

        // Window left edge for this frame: the whole canvas stays on the screen (floating: the body on the work area)
        int FrameLeft(int pxW)
        {
            int left = centerX - pxW / 2;
            if (floating)
            {
                var wa = Work();
                int pad = (int)Math.Floor(Pad * scale);
                if (pxW - 2 * pad >= wa.Width) return wa.Left + (wa.Width - pxW) / 2;
                return Math.Max(wa.Left - pad, Math.Min(wa.Right - pxW + pad, left));
            }
            var b = (screen ?? Screen.PrimaryScreen).Bounds;
            if (pxW >= b.Width) return b.Left + (b.Width - pxW) / 2;
            return Math.Max(b.Left, Math.Min(b.Right - pxW, left));
        }

        // Only the pills move; cards and the panel stay where they are
        bool CanDrag { get { return current == View.Idle || current == View.Agent || current == View.Info || current == View.Done; } }

        Point Pointer() { bool down; return PointerAt(out down); }

        void DragDown()
        {
            dragArm = CanDrag;
            dragging = false;
            dragFrom = Pointer();
            dragGrab = dragFrom.X - centerX;
            var s = ShellOnScreen();
            dragGrabY = dragFrom.Y - (int)Math.Round(s.Top + s.Height / 2);
            if (dragArm) Capture = true;
        }

        // true while the island follows the pointer
        bool DragMove()
        {
            if (!dragArm) return false;
            var at = Pointer();
            if (!dragging)
            {
                if (Math.Abs(at.X - dragFrom.X) < DragSlopPx * scale && Math.Abs(at.Y - dragFrom.Y) < DragSlopPx * scale) return false;
                dragging = true;
                pressKey = null;
                hoverTimer.Stop();
            }
            var to = Screen.FromPoint(at);
            if (screen == null || to.DeviceName != screen.DeviceName)
            {
                // Another monitor: its edges and DPI
                screen = to;
                topY = Work().Top;
                Place(false);
            }
            DragTo(at.X - dragGrab, at.Y - dragGrabY);
            Kick();
            return true;
        }

        // Body centre wanted at (cx, cy): near the top edge it attaches there, elsewhere it floats (edges snap)
        void DragTo(int cx, int cy)
        {
            var b = screen.Bounds;
            var wa = Work();
            int mid = b.Left + b.Width / 2;
            if (Math.Abs(cx - mid) <= SnapCenterPx * scale) cx = mid;
            float hw = Math.Max(1, shell.Width) * scale / 2, hh = Math.Max(1, shell.Height) * scale / 2;
            floating = cy - hh - wa.Top > AttachPx * scale;
            if (!floating)
            {
                centerX = Math.Max(b.Left, Math.Min(b.Right, cx));
                return;
            }
            float inset = EdgeInset * scale, snap = SnapEdgePx * scale;
            if (Math.Abs(cx - hw - (wa.Left + inset)) <= snap) cx = (int)Math.Round(wa.Left + inset + hw);
            else if (Math.Abs(wa.Right - inset - (cx + hw)) <= snap) cx = (int)Math.Round(wa.Right - inset - hw);
            if (Math.Abs(wa.Bottom - inset - (cy + hh)) <= snap) cy = (int)Math.Round(wa.Bottom - inset - hh);
            centerX = (int)Math.Round(Clamp(cx, wa.Left + hw, wa.Right - hw));
            centerY = (int)Math.Round(Clamp(cy, wa.Top + hh, wa.Bottom - hh));
        }

        // true when it was a drag (no click)
        bool DragUp()
        {
            bool was = dragging, armed = dragArm;
            dragArm = dragging = false;
            if (armed && Capture) Capture = false;
            if (!was || screen == null) return false;
            // Dropped on the top edge: stays out until the pointer leaves, then tucks into the notch
            miniPeek = !floating;
            if (!floating) miniNearUtc = DateTime.UtcNow;
            SavePlace();
            var m = Moved;
            if (m != null) try { m(); } catch (Exception ex) { Log.Write("island moved: " + ex.Message); }
            Kick();
            return true;
        }

        void SavePlace()
        {
            var b = screen.Bounds;
            int off = (int)Math.Round((centerX - (b.Left + b.Width / 2)) * 1000.0 / Math.Max(1, b.Width));
            br.C.Set("islandScreen", screen.Primary ? "" : screen.DeviceName);
            br.C.Set("islandX", Math.Max(-500, Math.Min(500, off)));
            br.C.Set("islandMode", floating ? "float" : "top");
            if (floating)
            {
                var wa = Work();
                int y = (int)Math.Round((centerY - wa.Top) * 1000.0 / Math.Max(1, wa.Height));
                br.C.Set("islandY", Math.Max(0, Math.Min(1000, y)));
            }
            else br.C.Set("islandY", -1);
            br.C.Save();
        }

        public bool Centered { get { return br.C.Int("islandX", 0) == 0 && br.C.Str("islandScreen", "").Length == 0 && br.C.Str("islandMode", "top") != "float"; } }

        // A drag ended (tray rebuilds its "back to the middle" item)
        public event Action Moved;

        // Settings button; Program points it at the island
        public static Action Recenter = delegate { };

        // Tray and Settings: "Kembalikan ke tengah" (attached to the top, centred, main screen)
        public void ResetPlace()
        {
            br.C.Set("islandScreen", "");
            br.C.Set("islandX", 0);
            br.C.Set("islandMode", "top");
            br.C.Set("islandY", -1);
            br.C.Save();
            floating = false;
            if (IsHandleCreated) { Place(); Kick(); }
        }
    }
}
