// Settings window smoke test: builds every page offscreen (never shown) at 100-200 % scale,
// both themes, and checks the layout: column centred, nothing overlapping, no clipped text.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace AgentBridge
{
    static class PrefsSmoke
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
            if (err != null) ok(false, "settings: exception " + err);
        }

        // Fonts CI lacks: the app falls back down Ink.Init's chain (Segoe UI, then the system font)
        static readonly string[] NoVariable = { "Segoe UI Variable Display Semib", "Segoe UI Variable Text", "Segoe UI Variable Text Semibold", "Segoe UI Variable Small", "Segoe UI Variable Small Semibol", "Segoe UI Variable Display" };

        static void Body(Action<bool, string> ok)
        {
            var br = new Bridge();
            // Dark at every scale, default and minimum width; light; English; then without Segoe UI Variable
            foreach (string pass in new[] { "dark", "light", "en", "fallback", "fallback-en" })
            {
                bool fallback = pass.StartsWith("fallback");
                if (fallback) Ink.Init(NoVariable); else Ink.Init();
                Ink.Apply(pass == "light");
                Lang.Use(pass.EndsWith("en") ? "en" : "id");
                using (var w = new Prefs(br, "akun", null, null))
                {
                    var handle = w.Handle;
                    ok(handle != IntPtr.Zero && !w.Visible, "settings window built offscreen (" + pass + ", " + Ink.MenuFamily + ")");
                    foreach (float ui in pass == "dark" || fallback ? new[] { 1f, 1.25f, 1.5f, 2f } : new[] { 1f, 2f })
                        foreach (float width in new[] { 980f, Prefs.MinW })
                        {
                            w.Ui = ui;
                            w.MinimumSize = Size.Empty;
                            w.ClientSize = new Size((int)(width * ui) - 16, (int)(700 * ui) - 39);
                            // A small screen (CI runners are 1024x768) clamps the window: that scale can't exist there
                            if (w.Content.Right < (int)(width * ui) - 40) { Console.WriteLine("  info skip @" + (int)(ui * 100) + "% " + width + " wide: screen too small (" + w.Content.Right + " px)"); continue; }
                            var problems = new List<string>();
                            foreach (var page in Prefs.Pages)
                            {
                                w.Open(page, false);
                                foreach (var b in Check(w, ui)) problems.Add(page + ": " + b);
                            }
                            // Site link under the version line: inside the sidebar foot, text not cut
                            var site = w.SiteLink;
                            int need = TextRenderer.MeasureText("pejuangteknologi.id", Ink.Text(11 * ui), Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width;
                            if (site.Top < w.Side.Height - 58 * ui + 26 * ui || site.Bottom > w.Side.Height - 4 * ui || site.Width < need || site.Right > w.Side.Width - 16 * ui)
                                problems.Add("sidebar: site link " + site + " in " + w.Side.Size);
                            ok(problems.Count == 0, "settings " + pass + " @" + (int)(ui * 100) + "% " + width + " wide, 3 pages" +
                                (problems.Count == 0 ? "" : " [form " + w.ClientSize + ", content " + w.Content.Bounds + " client " + w.Content.ClientSize + ", vscroll " + (w.Content is ScrollableControl && ((ScrollableControl)w.Content).VerticalScroll.Visible) + ", screen " + Screen.PrimaryScreen.Bounds.Size + "]:\n         " + string.Join("\n         ", problems.ToArray())));
                        }
                }
            }
            Ink.Init();
            Ink.Apply(false);
            Lang.Use("id");
            InvitePage(ok);
        }

        // HP dan akun with a joined relay and the invite code shown (its own temp home, then back)
        static void InvitePage(Action<bool, string> ok)
        {
            string home = Environment.GetEnvironmentVariable("AGENT_BRIDGE_HOME");
            Environment.SetEnvironmentVariable("AGENT_BRIDGE_HOME", System.IO.Path.Combine(home, "..", "prefs-invite-home"));
            try
            {
                var br = new Bridge();
                ok(br.JoinInvite(Invite.Encode("https://relay.example.com", "tim-pejuang-01", "Tim Inti")) == null, "settings: invite joined for the layout check");
                foreach (string lang in new[] { "id", "en" })
                {
                    Lang.Use(lang);
                    using (var w = new Prefs(br, "akun", null, null))
                    {
                        var handle = w.Handle;
                        foreach (float ui in new[] { 1f, 1.5f, 2f })
                            foreach (float width in new[] { 980f, Prefs.MinW })
                            {
                                w.Ui = ui;
                                w.MinimumSize = Size.Empty;
                                w.ClientSize = new Size((int)(width * ui) - 16, (int)(700 * ui) - 39);
                                if (w.Content.Right < (int)(width * ui) - 40) { Console.WriteLine("  info skip invite @" + (int)(ui * 100) + "% " + width + " wide: screen too small"); continue; }
                                var problems = new List<string>();
                                w.Open("akun", false);
                                bool button = Has(w, Lang.T("Undang anggota tim"));
                                foreach (var b in Check(w, ui)) problems.Add("button: " + b);
                                w.ShowInvite();
                                bool shown = Has(w, Lang.T("Kode undangan")) && Has(w, Lang.T("Salin lalu kirim ke anggota tim"));
                                foreach (var b in Check(w, ui)) problems.Add("code: " + b);
                                ok(button && shown && problems.Count == 0, "settings invite rows " + lang + " @" + (int)(ui * 100) + "% " + width + " wide" +
                                    (button && shown ? "" : " (rows missing)") + (problems.Count == 0 ? "" : ":\n         " + string.Join("\n         ", problems.ToArray())));
                            }
                    }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("AGENT_BRIDGE_HOME", home);
                Lang.Use("id");
            }
        }

        static bool Has(Prefs w, string title)
        {
            foreach (var c in w.Column)
                if (c is KitGroup)
                    foreach (Control r in c.Controls)
                    {
                        var row = r as KitRow;
                        if (row != null && row.Title == title) return true;
                    }
            return false;
        }

        static List<string> Check(Prefs w, float s)
        {
            var bad = new List<string>();
            var content = w.Content;
            int cw = content.ClientSize.Width;
            if (w.Column.Count < 4) bad.Add("only " + w.Column.Count + " items");
            Control last = null;
            foreach (var c in w.Column)
            {
                if (last != null && c.Top < last.Bottom) bad.Add("overlap: " + Name(c) + " under " + Name(last));
                last = c;
                int indent = c.Tag is int ? (int)c.Tag : 0;
                int left = c.Left - indent, right = cw - c.Right;
                if (Math.Abs(left - right) > 2 + indent) bad.Add("off centre: " + Name(c) + " " + left + "/" + right);
                if (c.Left < 0 || c.Right > cw) bad.Add("outside column: " + Name(c));
                var g = c as KitGroup;
                if (g == null) continue;
                int sum = 0;
                foreach (Control r in g.Controls) sum += r.Height;
                if (sum != g.Height) bad.Add("group height " + g.Height + " != rows " + sum);
                foreach (Control r in g.Controls)
                {
                    var row = r as KitRow;
                    if (row == null) continue;
                    if (row.Width != g.Width) bad.Add("row width: " + row.Title);
                    float x = (row.Glyph != '\0' ? 56 : 16) * s;
                    float textRight = row.Width - 16 * s;
                    var f = row.Field;
                    if (f != null)
                    {
                        if (f.Right > row.Width - 15 * s) bad.Add("field past edge: " + row.Title);
                        if (f.Top < 0 || f.Bottom > row.Height) bad.Add("field outside row: " + row.Title);
                        textRight = f.Left - 12 * s;
                    }
                    using (var tf = new Font(Ink.MenuFamily, 13.5f * s, GraphicsUnit.Pixel))
                    using (var df = new Font(Ink.MenuFamily, 12f * s, GraphicsUnit.Pixel))
                    {
                        const TextFormatFlags one = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
                        const TextFormatFlags wrap = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
                        int tw = TextRenderer.MeasureText(row.Title, tf, Size.Empty, one).Width;
                        if (row.TitleLines <= 1 && x + tw > textRight + 1) bad.Add("title clipped: " + row.Title + " (" + (int)(x + tw - textRight) + " px)");
                        if (row.TitleLines > 1 && TextRenderer.MeasureText(row.Title, tf, new Size((int)(textRight - x), int.MaxValue), wrap).Height > row.TitleLines * tf.Height + tf.Height / 4)
                            bad.Add("title over " + row.TitleLines + " lines: " + row.Title);
                        // The row is tall enough for every line it draws
                        float bottom = row.Detail.Length > 0 ? 32.4f * s + (row.TitleLines - 1) * tf.Height + row.DetailLines * df.Height : row.TitleLines * tf.Height;
                        if (bottom > row.Height + 1) bad.Add("row too short: " + row.Title);
                        if (row.Detail.Length > 0)
                        {
                            if (row.DetailLines <= 1)
                            {
                                int dw = TextRenderer.MeasureText(row.Detail, df, Size.Empty, one).Width;
                                if (x + dw > textRight + 1) bad.Add("detail clipped: " + row.Title + " (" + (int)(x + dw - textRight) + " px)");
                            }
                            else
                            {
                                int dh = TextRenderer.MeasureText(row.Detail, df, new Size((int)(textRight - x), int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
                                if (dh > row.DetailLines * df.Height + df.Height / 4) bad.Add("detail over " + row.DetailLines + " lines: " + row.Title + " (h " + dh + ", w " + (int)(textRight - x) + ", line " + df.Height + ")");
                            }
                        }
                    }
                    var b = f as Button;
                    if (b != null && b.Text.Length > 0 && !(b is KitPopup))
                    {
                        int need = TextRenderer.MeasureText(b.Text, b.Font).Width;
                        if (need > b.Width - 8 * s) bad.Add("button text clipped: " + b.Text);
                    }
                }
            }
            return bad;
        }

        static string Name(Control c)
        {
            var row = c as KitRow;
            if (row != null) return row.Title;
            return c.GetType().Name + (c.Text.Length > 0 ? " " + c.Text : "");
        }
    }
}
