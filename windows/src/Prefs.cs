using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows.Forms;

namespace AgentBridge
{
    // Settings in Tepi's window (sidebar, page header, grouped rows), three pages only:
    // HP dan akun, Agen coding, Notifikasi. Layout constants are Tepi's PrefsWindow ones.
    class Prefs : KitWindow
    {
        public static readonly string[] Pages = { "akun", "agents", "messages" };
        static readonly string[] Titles = { "HP dan akun", "Agen coding", "Notifikasi" };
        static readonly string[] Notes =
        {
            "Pasangkan HP untuk menyetujui izin dan membalas agen dari mana saja.",
            "Hubungkan agen di PC ini supaya izin dan hasilnya muncul di island dan HP.",
            "Atur kabar dari agen di PC dan di HP.",
        };
        static readonly char[] Glyphs = { '\uE8EA', Ink.IcoTerminal, Ink.IcoBell };

        // Tepi: sidebar 220, content column inset 28, groups 22 apart; column capped and centred
        const float SideW = 220, Inset = 28, ColumnMax = 720, GroupGap = 22;
        public const float MinW = 860;

        readonly Bridge br;
        readonly Action repaint, relabel;
        readonly SideList side;
        readonly SmoothPanel content = new SmoothPanel { AutoScroll = true };
        readonly List<Control> column = new List<Control>();
        readonly List<float> gaps = new List<float>();
        readonly Dictionary<Control, int> natural = new Dictionary<Control, int>();
        readonly System.Windows.Forms.Timer pulse = new System.Windows.Forms.Timer { Interval = 1000 };
        readonly Dictionary<string, string> agentNote = new Dictionary<string, string>();
        KitVeil veil;
        string page;
        Action tick;
        float y;
        bool placed, pairing;
        string wslNote;

        public string Page { get { return page; } }
        // For the harness layout checks
        public Control Content { get { return content; } }
        public IList<Control> Column { get { return column; } }
        public Control Side { get { return side; } }
        public RectangleF SiteLink { get { return side.SiteRect(); } }

        public Prefs(Bridge bridge, string first, Action repaint, Action relabel)
        {
            br = bridge;
            this.repaint = repaint ?? delegate { };
            this.relabel = relabel ?? delegate { };
            page = Array.IndexOf(Pages, first) >= 0 ? first : Pages[0];
            Text = App.Name + " · " + Lang.T("Pengaturan");
            FormBorderStyle = FormBorderStyle.Sizable;
            StartPosition = FormStartPosition.Manual;
            side = new SideList(this);
            side.Picked += id => Open(id, true);
            content.BackColor = KitInk.Window;
            content.Resize += delegate { Arrange(); };
            Controls.Add(content);
            Controls.Add(side);
            pulse.Tick += delegate { if (tick != null) tick(); };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (!placed)
            {
                // First open: centred on the screen under the pointer, never past its work area
                placed = true;
                var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
                int w = Math.Min((int)(980 * Ui), wa.Width - 40), h = Math.Min((int)(700 * Ui), wa.Height - 40);
                // Narrower than this clips row text (harness checks 860 and 980 at 100-200 %)
                MinimumSize = new Size(Math.Min((int)(MinW * Ui), w), Math.Min((int)(420 * Ui), h));
                Bounds = new Rectangle(wa.X + (wa.Width - w) / 2, wa.Y + (wa.Height - h) / 2, w, h);
            }
            Relayout();
            pulse.Start();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Place();
        }

        void Place()
        {
            int sw = (int)(SideW * Ui);
            side.SetBounds(0, 0, sw, ClientSize.Height);
            content.SetBounds(sw, 0, Math.Max(1, ClientSize.Width - sw), ClientSize.Height);
        }

        // Scale, language or theme changed: colours and page again
        public override void Relayout()
        {
            BackColor = KitInk.Window;
            content.BackColor = KitInk.Window;
            Text = App.Name + " · " + Lang.T("Pengaturan");
            if (IsHandleCreated) Native.DarkFrame(Handle, !Ink.Light);
            Place();
            side.Invalidate();
            Fill(page);
        }

        public void Open(string id, bool animate)
        {
            if (Array.IndexOf(Pages, id) < 0) return;
            if (id != page) pairing = false;
            // Moving through the pages hides a shown invite code again
            showInvite = false;
            joinNote = null;
            page = id;
            side.Select(id);
            var v = animate ? KitVeil.Begin(content, veil) : null;
            Fill(id);
            if (v != null) { veil = v; v.Play(0.2f, 6 * Ui); }
        }

        void Fill(string id)
        {
            content.SuspendLayout();
            tick = null;
            var old = new List<Control>();
            foreach (Control c in content.Controls) if (!(c is KitVeil)) old.Add(c);
            foreach (var c in old) c.Dispose();
            column.Clear();
            gaps.Clear();
            natural.Clear();
            content.AutoScrollPosition = Point.Empty;
            y = 22 * Ui;
            int at = Array.IndexOf(Pages, id);
            Head(Lang.T(Titles[at]), Lang.T(Notes[at]), Glyphs[at]);
            if (id == "akun") PhonePage();
            else if (id == "agents") AgentsPage();
            else NotifyPage();
            // Bottom breathing room for the scroll range
            Add(new Panel { Height = (int)(8 * Ui), BackColor = Color.Transparent }, 0);
            content.ResumeLayout();
            Arrange();
        }

        // Centred column; captions sit under the row text. Rows fit their text first, then stack.
        void Arrange()
        {
            float s = Ui;
            int cw = content.ClientSize.Width;
            int colW = (int)Math.Max(240 * s, Math.Min(cw - 2 * Inset * s, ColumnMax * s));
            int x0 = Math.Max((int)(Inset * s), (cw - colW) / 2);
            float top = 22 * s;
            for (int i = 0; i < column.Count; i++)
            {
                var c = column[i];
                int indent = c.Tag is int ? (int)c.Tag : 0;
                c.SetBounds(x0 + indent, c.Top, colW - indent, c.Height);
                var g = c as KitGroup;
                if (g != null) Stack(g);
                c.Top = (int)top + content.AutoScrollPosition.Y;
                top += c.Height + gaps[i];
            }
            // The scroll bar came or went: fit again to the new width
            if (content.ClientSize.Width != cw && !arranging)
            {
                arranging = true;
                try { content.PerformLayout(); Arrange(); }
                finally { arranging = false; }
            }
        }
        bool arranging;

        void Stack(KitGroup g)
        {
            float s = Ui;
            int top = 0;
            using (var tf = new Font(Ink.MenuFamily, 13.5f * s, GraphicsUnit.Pixel))
            using (var df = new Font(Ink.MenuFamily, 12f * s, GraphicsUnit.Pixel))
                foreach (Control r in g.Controls)
                {
                    var row = r as KitRow;
                    if (row != null) Fit(row, g.Width, tf, df);
                    r.SetBounds(0, top, g.Width, r.Height);
                    top += r.Height;
                    if (row != null && row.Field != null)
                        row.Field.Location = new Point(row.Width - row.Field.Width - (int)(16 * s), (row.Height - row.Field.Height) / 2);
                }
            if (g.Height != top) g.Height = top;
            g.Invalidate();
        }

        // Any font, any scale: wide controls give way first, then title and detail wrap and the row grows
        void Fit(KitRow row, int width, Font tf, Font df)
        {
            float s = Ui;
            float x = (row.Glyph != '\0' ? 56 : 16) * s, right = width - 16 * s;
            var f = row.Field;
            if (f != null)
            {
                int nat;
                if (!natural.TryGetValue(f, out nat)) nat = f.Width;
                int fw = nat;
                if (f is KitSlider || f is KitField)
                    fw = (int)Math.Max(140 * s, Math.Min(nat, right - x - 12 * s - 170 * s));
                if (f.Width != fw) f.Width = fw;
                right -= fw + 12 * s;
            }
            int room = Math.Max(20, (int)(right - x));
            const TextFormatFlags wrap = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
            int titleLines = Lines(row.Title, tf, room, 2, wrap);
            int detailLines = row.Detail.Length > 0 ? Lines(row.Detail, df, room, 3, wrap) : 0;
            row.TitleLines = titleLines;
            row.DetailLines = Math.Max(1, detailLines);
            float h = detailLines > 0 ? 62 * s + (titleLines - 1) * tf.Height + (detailLines - 1) * df.Height
                                      : titleLines > 1 ? 52 * s + tf.Height : 52 * s;
            if (f != null) h = Math.Max(h, f.Height + 16 * s);
            row.Height = (int)Math.Ceiling(h);
            row.Invalidate();
        }

        static int Lines(string text, Font f, int width, int max, TextFormatFlags flags)
        {
            if (TextRenderer.MeasureText(text, f, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width <= width) return 1;
            int h = TextRenderer.MeasureText(text, f, new Size(width, int.MaxValue), flags).Height;
            return Math.Max(1, Math.Min(max, (h + f.Height / 2) / f.Height));
        }

        T Add<T>(T c, int indent) where T : Control
        {
            c.Tag = indent;
            c.Top = (int)y + content.AutoScrollPosition.Y;
            content.Controls.Add(c);
            column.Add(c);
            gaps.Add(0);
            y += c.Height;
            return c;
        }

        void Gap(float px) { gaps[gaps.Count - 1] += px; y += px; }

        void Head(string title, string note, char glyph)
        {
            Add(new PageHeader { Title = title, Note = note, Glyph = glyph, Height = (int)(52 * Ui) }, 0);
            Gap(24 * Ui);
        }

        void Caption(string text)
        {
            Add(new CaptionLine { Text = text, Height = (int)(20 * Ui) }, (int)(16 * Ui));
            Gap(6 * Ui);
        }

        KitGroup Group(params Control[] rows)
        {
            var g = new KitGroup();
            int h = 0;
            foreach (var r in rows) { if (r == null) continue; g.Controls.Add(r); h += r.Height; }
            g.Height = h;
            Add(g, 0);
            Gap(GroupGap * Ui);
            return g;
        }

        KitRow Row(string title, string detail, Control field, char glyph)
        {
            var row = new KitRow { Title = title, Detail = detail ?? "", Field = field, Glyph = glyph };
            row.Height = (int)((row.Detail.Length > 0 ? 62 : 52) * Ui);
            if (field != null)
            {
                if (string.IsNullOrEmpty(field.AccessibleName)) field.AccessibleName = title;
                natural[field] = field.Width;
                row.Controls.Add(field);
            }
            return row;
        }

        // Long detail: room for two lines from the start (Fit measures the real need)
        KitRow Tall(KitRow row)
        {
            row.DetailLines = 2;
            row.Height = (int)(80 * Ui);
            return row;
        }

        KitSwitch Switch(bool on, Action<bool> set)
        {
            var sw = new KitSwitch { Size = new Size((int)(46 * Ui), (int)(26 * Ui)), Checked = on };
            if (set != null) sw.CheckedChanged += delegate { set(sw.Checked); };
            return sw;
        }

        KitButton Button(string text, bool primary, Action act)
        {
            var f = Ink.Text(12.5f * Ui);
            var b = new KitButton { Text = text, Primary = primary, Font = f };
            b.Size = new Size(TextRenderer.MeasureText(text, f).Width + (int)(32 * Ui), (int)(30 * Ui));
            if (act != null) b.Click += delegate { act(); };
            return b;
        }

        KitField Field(bool secret, string cue, string value)
        {
            var f = new KitField(Ui, secret, cue, 256) { Size = new Size((int)(260 * Ui), (int)(30 * Ui)) };
            f.Box.Text = value ?? "";
            return f;
        }

        // Pages

        void PhonePage()
        {
            float s = Ui;
            var link = br.Link;
            bool paired = link != null && link.IsPaired;
            Caption(Lang.T("HP"));
            if (paired)
            {
                var state = Row(Lang.T("HP dipasangkan"), PhoneLine(link), Button(Lang.T("Lupakan HP"), false, () =>
                {
                    link.Forget();
                    br.M.Refresh();
                    pairing = false;
                    Fill(page);
                }), '\uE8EA');
                state.DetailColor = link.Online ? KitInk.Positive : Color.Empty;
                KitRow again = null;
                if (!pairing)
                    again = Row(Lang.T("Pasangkan HP lain"), Lang.T("HP lama berhenti menerima izin dan kabar"), Button(Lang.T("Pasangkan"), false, () => { pairing = true; Fill(page); }), '\uE8B8');
                Group(state, again);
                tick += () =>
                {
                    if (!link.IsPaired) { Fill(page); return; }
                    string d = PhoneLine(link);
                    var c = link.Online ? KitInk.Positive : Color.Empty;
                    if (d == state.Detail && c == state.DetailColor) return;
                    state.Detail = d;
                    state.DetailColor = c;
                    state.Invalidate();
                };
            }
            if (!paired || pairing)
            {
                if (paired) Caption(Lang.T("Pasangkan HP lain"));
                var card = new PairCard(this, br) { Height = (int)(372 * s) };
                card.Done += () => { pairing = false; Fill(page); };
                Group(card);
                tick += card.Tick;
            }
            RelayRows();
        }

        string PhoneLine(PhoneLink link)
        {
            string who = link.Device.Length > 0 ? link.Device : Lang.T("HP");
            return who + " · " + (link.Online ? Lang.T("HP tersambung") : Lang.T("HP terputus"));
        }

        // Invite code rows: the join result, and the code made here (both last until the page closes)
        string joinNote;
        bool joinFailed, showInvite;

        // For the harness: the "Buat kode undangan" result as if clicked
        public void ShowInvite() { showInvite = true; Fill(page); }

        void InviteRows()
        {
            // Join: one paste fills the relay address and team code below
            var paste = Field(false, "ab1-…", "");
            paste.Box.MaxLength = 8192;
            Action join = () =>
            {
                string err = br.JoinInvite(paste.Box.Text);
                joinFailed = err != null;
                joinNote = err ?? (br.C.TeamName.Length > 0 ? Lang.F("Tergabung ke tim {0} · ", br.C.TeamName) : Lang.T("Tergabung · ")) + br.RelayStatus;
                showInvite = false;
                BeginInvoke((Action)(() => Fill(page)));
            };
            paste.Submit = join;
            var joinRow = Row(Lang.T("Gabung tim"), joinNote ?? Lang.T("Relay dan kode tim terisi sendiri"), Button(Lang.T("Gabung"), true, join), '\0');
            if (joinNote != null) joinRow.DetailColor = joinFailed ? KitInk.Negative : KitInk.Positive;
            Group(Row(Lang.T("Kode undangan tim"), Lang.T("Dari admin tim, diawali ab1-"), paste, '\uE716'), joinRow);
        }

        void InviteMade()
        {
            string code = br.InviteCode();
            if (code == null) return;
            if (!showInvite)
            {
                Group(Row(Lang.T("Undang anggota tim"), Lang.T("Satu kode berisi alamat relay dan kode tim"), Button(Lang.T("Buat kode undangan"), false, () => { showInvite = true; Fill(page); }), Ink.IcoLock));
                return;
            }
            var shown = Field(false, "", code);
            shown.Box.ReadOnly = true;
            shown.Box.MaxLength = 8192;
            KitRow copyRow = null;
            copyRow = Row(Lang.T("Salin lalu kirim ke anggota tim"), Lang.T("Siapa pun yang punya kode ini bisa memakai relay tim. Bagikan hanya ke anggota tim."), Button(Lang.T("Salin"), true, () =>
            {
                try { Clipboard.SetText(code); copyRow.Title = Lang.T("Tersalin"); }
                catch (Exception ex) { Log.Write("clipboard: " + ex.Message); }
                copyRow.Invalidate();
            }), '\0');
            copyRow.DetailColor = KitInk.Negative;
            Group(Row(Lang.T("Kode undangan"), "", shown, Ink.IcoLock), copyRow);
        }

        void RelayRows()
        {
            Caption(Lang.T("Koneksi"));
            InviteRows();
            bool guard = false;
            var relay = Switch(br.C.RelayOn, null);
            var url = Field(false, PhoneRelay.Example, br.C.RelayUrl);
            var team = Field(true, Lang.T("8-128 karakter"), Bridge.TeamCode);
            KitRow state = null;
            DateTime holdUntil = DateTime.MinValue;
            Action save = () =>
            {
                string err = br.SaveRelay(relay.Checked, url.Box.Text, team.Box.Text);
                state.Detail = err ?? Lang.T("Tersimpan") + " · " + br.RelayStatus;
                state.DetailColor = err != null ? KitInk.Negative : KitInk.Positive;
                state.Invalidate();
                holdUntil = DateTime.UtcNow.AddSeconds(4);
                if (err != null && relay.Checked != br.C.RelayOn) { guard = true; relay.Checked = br.C.RelayOn; guard = false; }
            };
            relay.CheckedChanged += delegate { if (!guard) save(); };
            url.Submit = save;
            team.Submit = save;
            state = Row(Lang.T("Status relay"), br.RelayStatus, Button(Lang.T("Simpan"), true, save), '\0');
            Group(
                Row(Lang.T("Sambung dari mana saja (relay)"), Lang.T("HP tersambung lewat internet, tidak cuma Wi-Fi"), relay, Ink.IcoGlobe),
                Row(Lang.T("Alamat relay"), "", url, '\0'),
                Row(Lang.T("Kode tim"), "", team, '\0'),
                state,
                Row(Lang.T("Juga lewat Wi-Fi yang sama"), Lang.T("Lebih cepat saat HP dan PC satu jaringan"), Switch(br.C.LanOn, br.SetLan), Ink.IcoWifi));
            InviteMade();
            tick += () =>
            {
                if (DateTime.UtcNow < holdUntil) return;
                string d = br.RelayStatus;
                Color was = state.DetailColor;
                if (d == state.Detail && was.IsEmpty) return;
                state.Detail = d;
                state.DetailColor = Color.Empty;
                state.Invalidate();
            };
        }

        void AgentsPage()
        {
            Caption(Lang.T("Agen di PC ini"));
            var rows = new List<Control>();
            foreach (var a in br.Agents())
            {
                string id = a.Id, note;
                agentNote.TryGetValue(id, out note);
                var b = Button(a.Linked ? Lang.T("Lepas") : Lang.T("Hubungkan"), !a.Linked && a.Present, null);
                b.Enabled = a.Present || a.Linked;
                b.Click += delegate
                {
                    agentNote.Remove(id);
                    if (a.Linked) br.Disconnect(id);
                    else
                    {
                        string err = br.Connect(id);
                        if (err != null) agentNote[id] = err;
                    }
                    BeginInvoke((Action)(() => Fill(page)));
                };
                string state = a.Linked ? Lang.T("terhubung") : a.Present ? Lang.T("belum terhubung") : Lang.T("tidak terpasang di PC ini");
                if (note == null && a.Warn != null) state += " · " + a.Warn;
                var row = Row(a.Label, note ?? state, b, Ink.IcoTerminal);
                row.DetailColor = note != null || a.Warn != null ? KitInk.Negative : a.Linked ? KitInk.Positive : Color.Empty;
                rows.Add(a.Warn != null && note == null ? Tall(row) : row);
            }
            KitRow wsl = null;
            KitButton find = null;
            find = Button(Lang.T("Cari distro"), false, () =>
            {
                find.Enabled = false;
                wsl.Detail = Lang.T("Mencari…");
                wsl.DetailColor = Color.Empty;
                wsl.Invalidate();
                new Thread(() =>
                {
                    string text;
                    try
                    {
                        var list = AgentWsl.Distros();
                        if (list.Count == 0) text = Lang.T("Tidak ada distro WSL");
                        else
                        {
                            var msgs = new List<string>();
                            foreach (var d in list)
                            {
                                string done;
                                string err = AgentWsl.Install(d, out done);
                                if (err == null) br.WslLinked(d, true);
                                msgs.Add(d + ": " + (err ?? done ?? Lang.T("terhubung")));
                            }
                            text = string.Join(" · ", msgs.ToArray());
                        }
                    }
                    catch (Exception ex) { text = Fmt.OneLine(ex.Message, 120); }
                    try
                    {
                        BeginInvoke((Action)(() =>
                        {
                            wslNote = text;
                            if (wsl.IsDisposed) return;
                            wsl.Detail = text;
                            wsl.Invalidate();
                            find.Enabled = true;
                        }));
                    }
                    catch (InvalidOperationException) { }
                }) { IsBackground = true }.Start();
            });
            wsl = Tall(Row(Lang.T("Agen di WSL"), wslNote ?? Lang.T("Pasang hook di setiap distro WSL yang punya agen"), find, Ink.IcoTerminal));
            rows.Add(wsl);
            KitRow ssh = null;
            ssh = Row(Lang.T("Agen lewat SSH"), Lang.T("Skrip untuk agen di mesin lain lewat ssh -R"), Button(Lang.T("Buat skrip"), false, () =>
            {
                try
                {
                    string dir = AgentSsh.Make(br.C.HookPort, br.C.HookToken);
                    System.Diagnostics.Process.Start("explorer.exe", "\"" + dir + "\"");
                }
                catch (Exception ex) { ssh.Detail = Fmt.OneLine(ex.Message, 120); ssh.DetailColor = KitInk.Negative; ssh.Invalidate(); }
            }), Ink.IcoOpen);
            rows.Add(ssh);
            rows.Add(Row(Lang.T("Temukan sesi Claude yang sudah berjalan"), Lang.T("Sesi yang dibuka sebelum Agent Bridge jalan ikut muncul"), Switch(br.C.Discover, br.SetDiscover), Ink.IcoRefresh));
            Group(rows.ToArray());

            // Protocol 6: status line data for live sessions and the plan (when Claude Code sent it)
            var live = new List<Control>();
            var quota = br.M.Quota;
            string qt = Island.QuotaText(quota, true);
            if (qt.Length > 0) live.Add(Row(Lang.T("Kuota paket Claude"), qt, null, Ink.IcoTimer));
            foreach (var s in br.M.Sessions)
            {
                var u = br.M.UsageOf(s.Id);
                if (u == null || live.Count >= 7) continue;
                live.Add(Row(s.Project.Length > 0 ? s.Project : "—", Island.UsageText(s, u), null, Ink.IcoTerminal));
            }
            if (live.Count > 0)
            {
                Caption(Lang.T("Sesi berjalan"));
                Group(live.ToArray());
            }

            Caption(Lang.T("Dari HP"));
            var wait = new KitSlider
            {
                Minimum = AgentReply.WaitMin,
                Maximum = AgentReply.WaitMax,
                Step = 60,
                Value = AgentReply.Wait(br.C.ReplyWait),
                ShowValue = true,
                Format = v => (v / 60) + " " + Lang.T("mnt"),
                Size = new Size((int)(270 * Ui), (int)(30 * Ui)),
                Enabled = br.C.ReplyOn,
            };
            wait.Changed += v => br.SetReplyWait(v);
            Group(
                Row(Lang.T("Tunggu balasan dari HP saat agen selesai"), Lang.T("Agen menahan Stop dan menunggu perintah berikutnya dari HP"), Switch(br.C.ReplyOn, on => { br.SetReply(on); wait.Enabled = on; }), '\uE8BD'),
                Row(Lang.T("Batas tunggu balasan"), "", wait, '\0'),
                Tall(Row(Lang.T("Antrean perintah dari HP"), Lang.T("Perintah dari HP masuk antrean saat agen sibuk dan dikirim begitu agen siap lagi"), Switch(br.C.QueueOn, br.SetQueue), '\uE8FD')),
                Tall(Row(Lang.T("Tampilkan percakapan di HP"), Lang.T("Halaman sesi di HP memuat isi percakapan agen dari transkrip (hanya dibaca)"), Switch(br.C.ChatOn, br.SetChat), '\uE8F2')),
                Tall(Row(Lang.T("Izinkan sejenis"), Lang.T("Tombol \"Sejenis\" di kartu izin meloloskan perintah yang mirip selama 10 menit, di PC maupun HP"), null, Ink.IcoTimer)));

            Caption(Lang.T("Umum"));
            bool auto = false;
            try { auto = AutoStart.Enabled; } catch (Exception) { }
            KitRow start = null;
            start = Row(Lang.T("Jalan saat Windows mulai"), "", Switch(auto, on =>
            {
                try { AutoStart.Enabled = on; }
                catch (Exception ex) { start.Detail = Fmt.OneLine(ex.Message, 120); start.DetailColor = KitInk.Negative; start.Height = (int)(62 * Ui); Arrange(); }
            }), Ink.IcoBolt);
            var lang = new KitPopup { Items = new[] { "Indonesia", "English" }, Font = Ink.Text(12.5f * Ui) };
            lang.Selected = br.C.Lang == "en" ? 1 : 0;
            lang.Size = new Size((int)(150 * Ui), (int)(30 * Ui));
            lang.Changed += i =>
            {
                br.C.Lang = i == 1 ? "en" : "id";
                br.C.Save();
                Lang.Use(br.C.Lang);
                relabel();
                repaint();
                BeginInvoke((Action)Relayout);
            };
            var theme = new KitSegmented { Items = new[] { Lang.T("Gelap"), Lang.T("Terang") }, Size = new Size((int)(180 * Ui), (int)(30 * Ui)) };
            theme.Selected = br.C.Light ? 1 : 0;
            theme.Changed += i =>
            {
                br.C.Light = i == 1;
                br.C.Save();
                Ink.Apply(br.C.Light);
                repaint();
                relabel();
                BeginInvoke((Action)Relayout);
            };
            Group(start, Row(Lang.T("Bahasa"), "", lang, Ink.IcoGlobe), Row(Lang.T("Tema"), "", theme, Ink.IcoSun));
        }

        void NotifyPage()
        {
            var c = br.C;
            Caption(Lang.T("Agen selesai"));
            Group(
                Row(Lang.T("Kabari di PC"), Lang.T("Kartu di island saat agen selesai atau berhenti"), Switch(c.DoneToast, on => { c.DoneToast = on; c.Save(); }), '\uE7F4'),
                Row(Lang.T("Kabari di HP"), Lang.T("Notifikasi ke HP yang dipasangkan"), Switch(c.DonePhone, on => { c.DonePhone = on; c.Save(); }), '\uE8EA'));
            Caption(Lang.T("Island"));
            Group(
                Tall(Row(Lang.T("Kabar di island"), Lang.T("File, clipboard, balasan dan antrean yang masuk dari HP muncul sebentar di island"), Switch(c.ToastOn, on => { c.ToastOn = on; c.Save(); repaint(); }), KitRow.MarkGlyph)),
                Row(Lang.T("Suara agen"), Lang.T("Saat agen minta izin atau selesai"), Switch(c.SoundOn, on => { c.SoundOn = on; c.Save(); }), Ink.IcoVol2),
                Tall(Row(Lang.T("Senyap saat layar penuh"), Lang.T("Island sembunyi saat game atau video layar penuh; kartu izin tetap muncul"), Switch(c.QuietFull, on => { c.QuietFull = on; c.Save(); repaint(); }), Ink.IcoQuiet)),
                Row(Lang.T("Mata saat diam"), Lang.T("Berkedip dan melirik; jam kalau dimatikan"), Switch(c.Bool("idleEyes", true), on => { c.Set("idleEyes", on); c.Save(); repaint(); }), '\uE7B3'),
                Row(Lang.T("Mata mengikuti kursor"), "", Switch(c.Bool("eyesFollow", true), on => { c.Set("eyesFollow", on); c.Save(); repaint(); }), '\uE7C9'),
                Row(Lang.T("Mata malu saat isi password"), Lang.T("Memejam saat kolom password aktif; isinya tidak dibaca"), Switch(c.Bool("eyesShy", true), on => { c.Set("eyesShy", on); c.Save(); repaint(); }), '\uE72E'),
                Row(Lang.T("Transparansi kaca"), Lang.T("Seberapa tembus badan island"), GlassPicker(), '\uE790'),
                Tall(Row(Lang.T("Posisi island"), Lang.T("Seret island ke kiri atau kanan, juga ke layar lain"), Button(Lang.T("Kembalikan ke tengah"), false, () => Island.Recenter()), '\uE8A0')));
        }

        // Glass see-through: solid to half
        static readonly int[] GlassLevels = { 0, 10, 20, 30, 40, 50 };
        KitPopup GlassPicker()
        {
            var c = br.C;
            var pick = new KitPopup { Items = new[] { Lang.T("Pekat"), "10%", "20%", "30%", "40%", "50%" }, Font = Ink.Text(12.5f * Ui) };
            int now = c.Int("glassPct", 20), at = 0;
            for (int i = 0; i < GlassLevels.Length; i++) if (Math.Abs(GlassLevels[i] - now) < Math.Abs(GlassLevels[at] - now)) at = i;
            pick.Selected = at;
            pick.Size = new Size((int)(110 * Ui), (int)(30 * Ui));
            pick.Changed += i => { c.Set("glassPct", GlassLevels[i]); c.Save(); if (Island.Repaint != null) Island.Repaint(); };
            return pick;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) pulse.Dispose();
            base.Dispose(disposing);
        }

        // Pieces

        // Tile, title, one line of note (Tepi PageHeader)
        class PageHeader : Control
        {
            public string Title = "", Note = "";
            public char Glyph;

            public PageHeader()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                var w = FindForm() as KitWindow;
                float s = w != null ? w.Ui : 1;
                g.Clear(KitInk.Window);
                KitInk.Smooth(g);
                var tile = new RectangleF(0, 0, 52 * s, 52 * s);
                using (var path = Ink.Round(tile, 15 * s))
                using (var b = new SolidBrush(KitInk.Group)) g.FillPath(b, path);
                KitInk.Draw(g, Glyph.ToString(), Ink.Icons(22 * s), KitInk.Text, tile, ContentAlignment.MiddleCenter);
                KitInk.Draw(g, Title, Ink.Display(24 * s), KitInk.Text, new RectangleF(68 * s, -1 * s, Width - 68 * s, 32 * s), ContentAlignment.MiddleLeft);
                KitInk.Draw(g, Note, Ink.Text(13 * s), KitInk.Sub, new RectangleF(68 * s, 31 * s, Width - 68 * s, 20 * s), ContentAlignment.MiddleLeft);
            }
        }

        class CaptionLine : Control
        {
            public CaptionLine()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var w = FindForm() as KitWindow;
                float s = w != null ? w.Ui : 1;
                e.Graphics.Clear(KitInk.Window);
                KitInk.Draw(e.Graphics, Text, Ink.SmallSemi(12 * s), KitInk.Sub, new RectangleF(0, 0, Width, Height), ContentAlignment.MiddleLeft);
            }
        }

        // Pairing card: QR, code, countdown and steps, all centred
        class PairCard : Panel
        {
            readonly Prefs w;
            readonly Bridge br;
            KitQr qr;
            readonly KitButton fresh;
            string code, error;
            public event Action Done;

            public PairCard(Prefs w, Bridge br)
            {
                this.w = w;
                this.br = br;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                BackColor = KitInk.Group;
                fresh = w.Button(Lang.T("Kode baru"), false, New);
                Controls.Add(fresh);
                New();
            }

            void New()
            {
                if (qr != null) { Controls.Remove(qr); qr.Dispose(); qr = null; }
                error = null;
                string link = null;
                try
                {
                    if (br.Link == null) error = Lang.T("Bridge belum jalan");
                    else link = br.NewPairLink(out code);
                }
                catch (Exception ex) { error = Fmt.OneLine(ex.Message, 120); }
                if (link != null)
                {
                    int side = (int)(184 * w.Ui);
                    qr = new KitQr(link) { Size = new Size(side, side) };
                    string mine = code;
                    qr.StillValid = () => br.Link.Code == mine;
                    Controls.Add(qr);
                }
                PerformLayout();
                Invalidate();
            }

            public void Tick()
            {
                var link = br.Link;
                if (IsDisposed || link == null) return;
                // Code taken by a phone before it ran out: paired
                if (code != null && link.IsPaired && link.Code == null && DateTime.UtcNow < link.CodeUntilUtc)
                {
                    code = null;
                    var h = Done;
                    if (h != null) h();
                    return;
                }
                if (code != null && link.Code != code) { New(); return; }
                Invalidate();
            }

            protected override void OnLayout(LayoutEventArgs e)
            {
                base.OnLayout(e);
                float s = w.Ui;
                if (qr != null) qr.Location = new Point((Width - qr.Width) / 2, (int)(22 * s));
                fresh.Location = new Point((Width - fresh.Width) / 2, Height - fresh.Height - (int)(20 * s));
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                float s = w.Ui;
                g.Clear(KitInk.Group);
                KitInk.Smooth(g);
                float top = (22 + 184 + 16) * s;
                if (error != null)
                {
                    KitInk.Draw(g, error, Ink.Text(13 * s), KitInk.Negative, new RectangleF(16 * s, 90 * s, Width - 32 * s, 24 * s), ContentAlignment.MiddleCenter);
                    return;
                }
                var link = br.Link;
                KitInk.Draw(g, code ?? "", Ink.Mono(20 * s), KitInk.Text, new RectangleF(0, top, Width, 30 * s), ContentAlignment.MiddleCenter);
                int left = link == null ? 0 : Math.Max(0, (int)(link.CodeUntilUtc - DateTime.UtcNow).TotalSeconds);
                string where = br.RelayUsable ? Lang.T("lewat relay, dari mana saja") : Lang.T("HP harus di Wi-Fi yang sama");
                KitInk.Draw(g, Lang.F("Berlaku {0}:{1:00} · {2}", left / 60, left % 60, where), Ink.Text(12 * s), KitInk.Sub, new RectangleF(16 * s, top + 32 * s, Width - 32 * s, 20 * s), ContentAlignment.MiddleCenter);
                TextRenderer.DrawText(g, Lang.T("Buka app Agent Bridge di HP, ketuk Pasangkan, lalu pindai kode ini."), Ink.Text(12.5f * s),
                    Rectangle.Round(new RectangleF(24 * s, top + 56 * s, Width - 48 * s, 40 * s)), KitInk.Text,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            }
        }

        // Tepi sidebar: brand, page rows with a sliding pill, about lines at the foot
        class SideList : Control
        {
            readonly Prefs w;
            int sel, hot = -1;
            readonly Spring pill = new Spring(0, 300, 30, 0.002f);
            readonly Glide hoverFade = new Glide(0.07f);
            readonly Func<float, bool> step;
            public event Action<string> Picked;

            public SideList(Prefs w)
            {
                this.w = w;
                step = Step;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
                TabStop = true;
                AccessibleRole = AccessibleRole.List;
                sel = Math.Max(0, Array.IndexOf(Pages, w.page));
                pill.Snap(sel);
            }

            float S { get { return w.Ui; } }
            float RowTop(int i) { return (72 + i * 34) * S; }
            RectangleF RowRect(float i) { return new RectangleF(12 * S, (72 + i * 34) * S, Width - 24 * S, 32 * S); }

            public void Select(string id)
            {
                int i = Array.IndexOf(Pages, id);
                if (i < 0 || i == sel) return;
                sel = i;
                pill.Tune(300 / (Anim.Pace * Anim.Pace), 0.9f);
                pill.Target = i;
                if (!IsHandleCreated || Anim.Reduced) { pill.Snap(i); Invalidate(); }
                else KitMotion.Run(step);
            }

            bool Step(float dt)
            {
                if (IsDisposed) return false;
                pill.Step(dt);
                bool more = hoverFade.Step(dt);
                Invalidate();
                return more || !pill.Settled;
            }

            int At(Point p)
            {
                for (int i = 0; i < Pages.Length; i++) if (RowRect(i).Contains(p)) return i;
                return -1;
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                bool site = SiteRect().Contains(e.Location);
                if (site != siteHot) { siteHot = site; Invalidate(); }
                int i = At(e.Location);
                Cursor = i >= 0 || site ? Cursors.Hand : Cursors.Default;
                if (i == hot) return;
                if (i >= 0) hoverFade.Value = 0;
                hot = i;
                hoverFade.Target = i >= 0 ? 1 : 0;
                KitMotion.Run(step);
            }

            protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = -1; siteHot = false; hoverFade.Target = 0; KitMotion.Run(step); }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                KitInk.ByMouse = true;
                base.OnMouseDown(e);
                if (e.Button == MouseButtons.Left && SiteRect().Contains(e.Location)) { OpenSite(); return; }
                int i = At(e.Location);
                if (i >= 0) Pick(i);
            }

            // Maintainer's site, under the version line
            public const string SiteUrl = "https://pejuangteknologi.id/", SiteText = "pejuangteknologi.id";
            bool siteHot;

            public RectangleF SiteRect()
            {
                float s = S, foot = Height - 58 * s;
                int tw = TextRenderer.MeasureText(SiteText, Ink.Text(11 * s), Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width;
                return new RectangleF(20 * s, foot + 28 * s, Math.Min(tw + 4 * s, Width - 40 * s), 16 * s);
            }

            static void OpenSite()
            {
                try { System.Diagnostics.Process.Start(SiteUrl); }
                catch (Exception ex) { Log.Write("site: " + ex.Message); }
            }

            void Pick(int i)
            {
                if (i < 0 || i >= Pages.Length) return;
                var h = Picked;
                if (h != null) h(Pages[i]);
            }

            protected override bool IsInputKey(Keys key) { return key == Keys.Up || key == Keys.Down || base.IsInputKey(key); }

            protected override void OnKeyDown(KeyEventArgs e)
            {
                base.OnKeyDown(e);
                KitInk.ByMouse = false;
                if (e.KeyCode == Keys.Up) Pick(sel - 1);
                else if (e.KeyCode == Keys.Down) Pick(sel + 1);
            }

            protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
            protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                float s = S;
                g.Clear(KitInk.Side);
                KitInk.Smooth(g);
                // Brand: the island pill and the name
                var mark = new RectangleF(22 * s, 26 * s, 26 * s, 12 * s);
                using (var path = Ink.Round(mark, 6 * s))
                using (var b = new SolidBrush(Ink.Light ? Color.Black : Color.FromArgb(255, 10, 10, 12))) g.FillPath(b, path);
                if (!Ink.Light)
                    using (var path = Ink.Round(mark, 6 * s))
                    using (var pen = new Pen(Color.FromArgb(60, 255, 255, 255), 1f)) g.DrawPath(pen, path);
                using (var dot = new SolidBrush(Color.FromArgb(255, 90, 210, 130))) g.FillEllipse(dot, mark.Right - 9 * s, mark.Y + 3.5f * s, 5 * s, 5 * s);
                KitInk.Draw(g, App.Name, Ink.Semi(14.5f * s), KitInk.Text, new RectangleF(58 * s, 18 * s, Width - 66 * s, 28 * s), ContentAlignment.MiddleLeft);

                if (hot >= 0 && hot != sel && hoverFade.Value > 0)
                    using (var path = Ink.Round(RowRect(hot), 10 * s))
                    using (var b = new SolidBrush(Ink.Mix(KitInk.Side, KitInk.Hover, 0.6f * hoverFade.Value))) g.FillPath(b, path);
                using (var path = Ink.Round(RowRect(pill.Value), 10 * s))
                using (var b = new SolidBrush(KitInk.Hover)) g.FillPath(b, path);
                if (Focused && ShowFocusCues && !KitInk.ByMouse)
                    using (var path = Ink.Round(RectangleF.Inflate(RowRect(sel), 1.5f, 1.5f), 11 * s))
                    using (var pen = new Pen(KitInk.Text, 1.6f)) g.DrawPath(pen, path);
                for (int i = 0; i < Pages.Length; i++)
                {
                    var r = RowRect(i);
                    float near = Ease.Clamp01(1 - Math.Abs(pill.Value - i));
                    var ink = Ink.Mix(KitInk.Sub, KitInk.Text, Math.Max(near, i == hot ? hoverFade.Value : 0));
                    KitInk.Draw(g, Glyphs[i].ToString(), Ink.Icons(14 * s), ink, new RectangleF(r.X + 6 * s, r.Y, 24 * s, r.Height), ContentAlignment.MiddleCenter);
                    KitInk.Draw(g, Lang.T(Titles[i]), Ink.Text(13 * s), ink, new RectangleF(r.X + 38 * s, r.Y, r.Width - 44 * s, r.Height), ContentAlignment.MiddleLeft);
                }

                // About, at the foot
                float foot = Height - 58 * s;
                using (var pen = new Pen(KitInk.Line, 1f)) g.DrawLine(pen, 20 * s, foot, Width - 20 * s, foot);
                KitInk.Draw(g, App.Name + " " + App.Version, Ink.Text(12 * s), KitInk.Sub, new RectangleF(20 * s, foot + 8 * s, Width - 40 * s, 18 * s), ContentAlignment.MiddleLeft);
                var site = SiteRect();
                KitInk.Draw(g, SiteText, Ink.Text(11 * s), siteHot ? KitInk.Text : KitInk.Sub, new RectangleF(site.X, site.Y, Width - 40 * s, site.Height), ContentAlignment.MiddleLeft);
                if (siteHot)
                    using (var pen = new Pen(KitInk.Sub, 1f)) g.DrawLine(pen, site.X, site.Bottom - 1.5f * s, site.Right - 4 * s, site.Bottom - 1.5f * s);
            }
        }
    }
}
