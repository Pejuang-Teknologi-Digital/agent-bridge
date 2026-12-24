using System;
using System.Drawing;
using System.Windows.Forms;

namespace AgentBridge
{
    // First-run wizard, step before the QR: paste the team invite code (relay + team code),
    // or skip and pair over the same Wi-Fi. Only offered while no relay is set and no phone is paired.
    partial class Island
    {
        const int WizInvite = 4;
        string inviteText = "", inviteNote = "";
        KitPrompt inviteLine;

        // StartWizard: true when the invite step was opened
        bool StartInvite()
        {
            if (!br.NeedsInvite) return false;
            wizard = WizInvite;
            inviteNote = "";
            Kick();
            return true;
        }

        float Wiz0Height() { return 66 + 40 + 14 + (inviteNote.Length > 0 ? 40 : 0) + 32 + 12 + 18 + 14; }

        void DrawWiz0(float w, float h)
        {
            p.TextCenter(Lang.T("Gabung tim"), Ink.Semi(14.5f), p.T.Text, w / 2, 28);
            p.TextCenter(Lang.T("Tempel kode undangan dari admin tim"), Ink.Small(11.5f), p.T.Sub, w / 2, 48);
            // The paste box: opens a one-line prompt (the island itself takes no typing)
            var box = new RectangleF(16, 66, w - 32, 40);
            float sq = Squish("invBox", box, 0.98f);
            p.FillRound(box, 12, Pressed("invBox") ? p.T.FillHover : Ink.Mix(p.T.Fill, p.T.FillHover, HoverK("invBox")));
            bool has = inviteText.Trim().Length > 0;
            p.Text(has ? Preview(inviteText) : Lang.T("Tempel kode undangan tim"), has ? Ink.Mono(12.5f) : Ink.Text(12.5f), has ? p.T.Text : p.T.Sub, box.X + 16, box.Y + 20, box.Width - 32, StringAlignment.Near);
            Unsquish(box, sq);
            AddHit(box, "invBox", (Action)TypeInvite);
            float y = box.Bottom + 14;
            if (inviteNote.Length > 0) { p.TextBox(inviteNote, Ink.Small(11.5f), p.T.Negative, new RectangleF(28, y, w - 56, 36), StringAlignment.Center); y += 40; }
            CenterButtons(w, y, Lang.T("Gabung"), "invJoin", true, true, (Action)JoinOrAsk);
            y += 32 + 12;
            // Small text link: pair over Wi-Fi only
            string skip = Lang.T("Lewati (Wi-Fi saja)");
            float sw = p.Measure(skip, Ink.Small(11.5f));
            var link = new RectangleF((w - sw) / 2 - 6, y, sw + 12, 18);
            p.TextCenter(skip, Ink.Small(11.5f), SoftInk("invSkip"), w / 2, y + 9);
            AddHit(link, "invSkip", (Action)SkipInvite);
        }

        // Enough to recognise, not enough to read the team code off a shared screen
        static string Preview(string text)
        {
            string code = Invite.Find(text) ?? text.Trim();
            return code.Length <= 14 ? code : code.Substring(0, 14) + "…";
        }

        void TypeInvite()
        {
            if (inviteLine != null && !inviteLine.IsDisposed) inviteLine.Close();
            inviteLine = new KitPrompt(Lang.T("Tempel kode undangan tim"), inviteText, Lang.T("Gabung"), text =>
            {
                inviteText = text ?? "";
                if (wizard == WizInvite) JoinInvite();
            });
            inviteLine.Show();
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            int x = Math.Max(area.X, Math.Min(area.Right - inviteLine.Width, Cursor.Position.X - inviteLine.Width / 2));
            int y = Math.Max(area.Y, Math.Min(area.Bottom - inviteLine.Height, Cursor.Position.Y + 24));
            inviteLine.Location = new Point(x, y);
            inviteLine.Activate();
        }

        // Gabung: the typed text, else an invite on the clipboard, else ask for it
        void JoinOrAsk()
        {
            if (inviteText.Trim().Length == 0)
            {
                string clip = null;
                try { if (Clipboard.ContainsText()) clip = Clipboard.GetText(); }
                catch (Exception ex) { Log.Write("clipboard: " + ex.Message); }
                if (Invite.Find(clip) == null) { TypeInvite(); return; }
                inviteText = clip;
            }
            JoinInvite();
        }

        void JoinInvite()
        {
            string err = br.JoinInvite(inviteText);
            if (err != null) { inviteNote = err; Kick(); return; }
            inviteText = "";
            inviteNote = "";
            ToPair();
        }

        void SkipInvite()
        {
            inviteNote = "";
            ToPair();
        }

        // On to the QR (now with the relay address when one was joined)
        void ToPair()
        {
            if (inviteLine != null && !inviteLine.IsDisposed) inviteLine.Close();
            wizard = 1;
            wizardNote = "";
            NewCode();
            Kick();
        }
    }
}
