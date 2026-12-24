// Where the island hangs: dragged sideways along the top edge, onto another monitor's top too.
// Config: "islandScreen" (monitor device name, "" = main screen) and "islandX" (centre offset in
// thousandths of that screen's width, 0 = centred). Every view is kept fully on its screen.
using System;
using System.Drawing;
using System.Windows.Forms;

namespace AgentBridge
{
    partial class Island
    {
        const int DragSlopPx = 5, SnapCenterPx = 14;
        Screen screen;
        bool dragArm, dragging;
        Point dragFrom;
        int dragGrab;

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

        // Saved offset on the chosen screen
        void UsePlace()
        {
            screen = ChosenScreen();
            int off = Math.Max(-500, Math.Min(500, br.C.Int("islandX", 0)));
            centerX = screen.Bounds.Left + screen.Bounds.Width / 2 + (int)Math.Round(off / 1000.0 * screen.Bounds.Width);
            topY = screen.WorkingArea.Top;
        }

        // Window left edge for this frame: the whole canvas stays on the screen
        int FrameLeft(int pxW)
        {
            var b = (screen ?? Screen.PrimaryScreen).Bounds;
            int left = centerX - pxW / 2;
            if (pxW >= b.Width) return b.Left + (b.Width - pxW) / 2;
            return Math.Max(b.Left, Math.Min(b.Right - pxW, left));
        }

        // Only the pills move; cards and the panel stay where they are
        bool CanDrag { get { return current == View.Idle || current == View.Agent || current == View.Info || current == View.Done; } }

        void DragDown()
        {
            dragArm = CanDrag;
            dragging = false;
            dragFrom = Cursor.Position;
            dragGrab = dragFrom.X - centerX;
            if (dragArm) Capture = true;
        }

        // true while the island follows the pointer
        bool DragMove()
        {
            if (!dragArm) return false;
            var at = Cursor.Position;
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
                // Another monitor: its top edge and DPI
                screen = to;
                topY = to.WorkingArea.Top;
                Place(false);
            }
            var b = screen.Bounds;
            int cx = at.X - dragGrab, mid = b.Left + b.Width / 2;
            if (Math.Abs(cx - mid) <= SnapCenterPx * scale) cx = mid;
            centerX = Math.Max(b.Left, Math.Min(b.Right, cx));
            Kick();
            return true;
        }

        // true when it was a drag (no click)
        bool DragUp()
        {
            bool was = dragging, armed = dragArm;
            dragArm = dragging = false;
            if (armed && Capture) Capture = false;
            if (!was || screen == null) return false;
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
            br.C.Save();
        }

        public bool Centered { get { return br.C.Int("islandX", 0) == 0 && br.C.Str("islandScreen", "").Length == 0; } }

        // A drag ended (tray rebuilds its "back to the middle" item)
        public event Action Moved;

        // Settings button; Program points it at the island
        public static Action Recenter = delegate { };

        // Tray and Settings: "Kembalikan ke tengah"
        public void ResetPlace()
        {
            br.C.Set("islandScreen", "");
            br.C.Set("islandX", 0);
            br.C.Save();
            if (IsHandleCreated) { Place(); Kick(); }
        }
    }
}
