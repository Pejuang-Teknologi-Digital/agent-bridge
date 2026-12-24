using System;
using System.Drawing;
using System.Windows.Forms;

namespace AgentBridge
{
    // Small settings window: agents, phone, and "Lanjutan" (relay, team code, Wi-Fi, reply, queue, autostart, language, theme)
    class Prefs : Form
    {
        readonly Bridge br;
        readonly Action pair;
        readonly FlowLayoutPanel body = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(14) };
        Label status;

        public Prefs(Bridge bridge, Action startPair)
        {
            br = bridge;
            pair = startPair;
            Text = App.Name + " · " + Lang.T("Pengaturan");
            Font = new Font("Segoe UI", 9.5f);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(470, 640);
            MinimumSize = new Size(420, 400);
            StartPosition = FormStartPosition.CenterScreen;
            Icon = Brand.Tray(null);
            Controls.Add(body);
            Build();
        }

        Label Head(string text)
        {
            var l = new Label { Text = text, AutoSize = true, Font = new Font("Segoe UI Semibold", 11f), Margin = new Padding(0, 14, 0, 6) };
            body.Controls.Add(l);
            return l;
        }

        Label Note(string text, Color? c = null)
        {
            var l = new Label { Text = text, AutoSize = true, MaximumSize = new Size(420, 0), ForeColor = c ?? SystemColors.GrayText, Margin = new Padding(0, 2, 0, 4) };
            body.Controls.Add(l);
            return l;
        }

        FlowLayoutPanel Row()
        {
            var p = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 2, 0, 2) };
            body.Controls.Add(p);
            return p;
        }

        static Button Btn(string text, Action act)
        {
            var b = new Button { Text = text, AutoSize = true, Margin = new Padding(6, 0, 0, 0) };
            b.Click += delegate { act(); };
            return b;
        }

        CheckBox Check(string text, bool on, Action<bool> set)
        {
            var c = new CheckBox { Text = text, AutoSize = true, Checked = on, Margin = new Padding(0, 3, 0, 3) };
            c.CheckedChanged += delegate { set(c.Checked); };
            body.Controls.Add(c);
            return c;
        }

        void Rebuild()
        {
            body.SuspendLayout();
            body.Controls.Clear();
            Build();
            body.ResumeLayout();
        }

        void Build()
        {
            Head(Lang.T("Agen"));
            foreach (var a in br.Agents())
            {
                var row = Row();
                row.Controls.Add(new Label { Text = a.Label, Width = 170, AutoSize = false, Height = 26, TextAlign = ContentAlignment.MiddleLeft });
                string st = a.Linked ? Lang.T("terhubung") : a.Present ? Lang.T("belum") : Lang.T("tidak ada");
                row.Controls.Add(new Label { Text = st, Width = 90, AutoSize = false, Height = 26, TextAlign = ContentAlignment.MiddleLeft, ForeColor = a.Linked ? Color.SeaGreen : SystemColors.GrayText });
                string id = a.Id;
                if (a.Linked) row.Controls.Add(Btn(Lang.T("Lepas"), () => { br.Disconnect(id); Rebuild(); }));
                else if (a.Present) row.Controls.Add(Btn(Lang.T("Hubungkan"), () => { Say(br.Connect(id)); Rebuild(); }));
            }
            var wsl = Row();
            wsl.Controls.Add(new Label { Text = Lang.T("Claude di WSL"), Width = 170, AutoSize = false, Height = 26, TextAlign = ContentAlignment.MiddleLeft });
            wsl.Controls.Add(Btn(Lang.T("Cari WSL"), FindWsl));
            wsl.Controls.Add(Btn(Lang.T("Skrip SSH"), () =>
            {
                try { string dir = AgentSsh.Make(br.C.HookPort, br.C.HookToken); System.Diagnostics.Process.Start("explorer.exe", "\"" + dir + "\""); }
                catch (Exception ex) { Say(ex.Message); }
            }));
            status = Note("");

            Head(Lang.T("HP"));
            Note(br.Link.IsPaired ? Lang.T("HP dipasangkan") + (br.Link.Device.Length > 0 ? ": " + br.Link.Device : "") + " · " + (br.Link.Online ? Lang.T("HP tersambung") : Lang.T("HP terputus")) : Lang.T("HP belum dipasangkan"), SystemColors.ControlText);
            var phone = Row();
            phone.Controls.Add(Btn(Lang.T("Pasangkan HP"), () => { pair(); }));
            if (br.Link.IsPaired) phone.Controls.Add(Btn(Lang.T("Lupakan HP"), () => { br.Link.Forget(); br.M.Refresh(); Rebuild(); }));

            Head(Lang.T("Lanjutan"));
            var relayOn = new CheckBox { Text = Lang.T("Pakai relay (HP dari mana saja)"), AutoSize = true, Checked = br.C.RelayOn };
            body.Controls.Add(relayOn);
            Note(Lang.T("Alamat relay"), SystemColors.ControlText);
            var url = new TextBox { Width = 400, Text = br.C.RelayUrl };
            SetCue(url, PhoneRelay.Example);
            body.Controls.Add(url);
            Note(Lang.T("Kode tim"), SystemColors.ControlText);
            var team = new TextBox { Width = 400, Text = Bridge.TeamCode, UseSystemPasswordChar = true };
            body.Controls.Add(team);
            var save = Row();
            var relayNote = new Label { AutoSize = true, Text = br.RelayStatus, ForeColor = SystemColors.GrayText, Padding = new Padding(8, 6, 0, 0) };
            save.Controls.Add(Btn(Lang.T("Simpan relay"), () =>
            {
                string err = br.SaveRelay(relayOn.Checked, url.Text, team.Text);
                relayNote.Text = err ?? Lang.T("Tersimpan");
                relayNote.ForeColor = err != null ? Color.Firebrick : Color.SeaGreen;
            }));
            save.Controls.Add(relayNote);
            if (Baked.Has) Note("Relay & kode tim bawaan build ini.");

            Check(Lang.T("Juga lewat Wi-Fi yang sama (lebih cepat)"), br.C.LanOn, br.SetLan);
            Check(Lang.T("Antrean perintah dari HP"), br.C.QueueOn, br.SetQueue);
            Check(Lang.T("Balas agen dari HP (tahan Stop)"), br.C.ReplyOn, br.SetReply);
            var wait = Row();
            wait.Controls.Add(new Label { Text = Lang.T("Tunggu balasan (detik)"), AutoSize = true, Padding = new Padding(0, 6, 0, 0) });
            var secs = new NumericUpDown { Minimum = AgentReply.WaitMin, Maximum = AgentReply.WaitMax, Value = Math.Max(AgentReply.WaitMin, Math.Min(AgentReply.WaitMax, br.C.ReplyWait)), Width = 80, Increment = 30 };
            secs.ValueChanged += delegate { br.SetReplyWait((int)secs.Value); };
            wait.Controls.Add(secs);
            bool auto = false;
            try { auto = AutoStart.Enabled; } catch (Exception) { }
            Check(Lang.T("Jalan saat Windows mulai"), auto, on => { try { AutoStart.Enabled = on; } catch (Exception ex) { Say(ex.Message); } });
            Check(Lang.T("Tema terang"), br.C.Light, on => { br.C.Light = on; br.C.Save(); Ink.Apply(on); Program.Repaint(); });
            var lang = Row();
            lang.Controls.Add(new Label { Text = Lang.T("Bahasa"), AutoSize = true, Padding = new Padding(0, 6, 8, 0) });
            var pick = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140 };
            pick.Items.AddRange(new object[] { "Indonesia", "English" });
            pick.SelectedIndex = br.C.Lang == "en" ? 1 : 0;
            pick.SelectedIndexChanged += delegate
            {
                br.C.Lang = pick.SelectedIndex == 1 ? "en" : "id";
                br.C.Save();
                Lang.Use(br.C.Lang);
                Text = App.Name + " · " + Lang.T("Pengaturan");
                BeginInvoke((Action)Rebuild);
                Program.Repaint();
            };
            lang.Controls.Add(pick);
            Note(App.Name + " " + App.Version + " · " + Config.Dir);
        }

        void Say(string msg)
        {
            if (status == null || string.IsNullOrEmpty(msg)) return;
            status.Text = msg;
            status.ForeColor = Color.Firebrick;
        }

        void FindWsl()
        {
            var list = AgentWsl.Distros();
            if (list.Count == 0) { Say("WSL: " + Lang.T("tidak ada")); return; }
            var msgs = new System.Collections.Generic.List<string>();
            foreach (var d in list)
            {
                string done;
                string err = AgentWsl.Install(d, out done);
                msgs.Add(d + ": " + (err ?? done ?? Lang.T("terhubung")));
            }
            Rebuild();
            status.Text = string.Join("\n", msgs.ToArray());
            status.ForeColor = SystemColors.ControlText;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr w, string l);

        static void SetCue(TextBox box, string cue)
        {
            box.HandleCreated += delegate { SendMessage(box.Handle, 0x1501, (IntPtr)1, cue); };
        }
    }
}
