using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AgentBridge
{
    static class Program
    {
        static Bridge bridge;
        static Island island;
        static NotifyIcon tray;
        static Prefs prefs;
        static string trayState = "";

        [STAThread]
        static int Main(string[] args)
        {
            // Hook command for Codex, Gemini, WSL: no window, no mutex taken
            if (args.Length > 0 && args[0] == AgentSetup.RelayFlag)
                return Relay.Run(args, Console.OpenStandardInput(), Console.OpenStandardOutput());
            // Claude Code statusLine: model, context and plan usage to the app, then the old status line
            if (args.Length > 0 && StatusLine.IsFlag(args[0]))
                return StatusLine.Run(Console.IsInputRedirected ? Console.OpenStandardInput() : null, Console.OpenStandardOutput());

            // Team invite code for scripted installs: AgentBridge.exe --join ab1-…
            if (args.Length > 0 && args[0] == InviteCli.Flag)
                return InviteCli.Run(args);

            bool login = Array.IndexOf(args, "--login") >= 0;
            bool created;
            var mutex = new Mutex(true, App.MutexName, out created);
            if (!created)
            {
                // This app, or the Go build of agent-bridge, already runs
                if (!login) MessageBox.Show(App.Name + " sudah berjalan (lihat ikon di tray).", App.Name, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
            if (!login && SelfInstall(mutex)) return 0;

            try { Native.SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch (Exception) { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.ThreadException += (s, e) => Log.Write("ui: " + e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Write("fatal: " + e.ExceptionObject);
            try
            {
                Anim.Read();
                Ink.Init();
                bridge = new Bridge();
                Lang.Use(bridge.C.Lang);
                Ink.Apply(bridge.C.Light);
                // Settings > Notifikasi: "agent finished" to the phone
                bridge.M.DonePhone = () => bridge.C.DonePhone;
                bridge.Start();
                Log.Write(App.Name + " " + App.Version + " hook :" + bridge.C.HookPort + (bridge.Link.Listening ? " phone :" + bridge.Link.Port : " phone: relay only"));
                // Starts with Windows by default (first run); later runs keep the user's choice
                try { if (bridge.First) AutoStart.Enabled = true; else AutoStart.Refresh(); }
                catch (Exception ex) { Log.Write("autostart: " + ex.Message); }

                Island.OpenPrefs = ShowPrefs;
                island = new Island(bridge);
                Island.Recenter = () => { island.ResetPlace(); RebuildTray(); };
                Island.Repaint = () => Post(island.Kick);
                island.Moved += RebuildTray;
                tray = MakeTray();
                bridge.M.Changed += () => Post(UpdateTray);
                bridge.Changed += () => Post(UpdateTray);
                SystemEvents.DisplaySettingsChanged += delegate { Post(island.ScreenChanged); };
                // Unlock, reconnect and wake: place and paint the island again
                SystemEvents.SessionSwitch += (s, e) =>
                {
                    if (e.Reason == SessionSwitchReason.SessionUnlock || e.Reason == SessionSwitchReason.ConsoleConnect ||
                        e.Reason == SessionSwitchReason.RemoteConnect || e.Reason == SessionSwitchReason.SessionLogon)
                        Post(island.ScreenChanged);
                };
                SystemEvents.PowerModeChanged += (s, e) => { if (e.Mode == PowerModes.Resume) Post(island.ScreenChanged); };
                // Started with Windows: screens, DPI and the shell settle over the first minute
                if (login)
                {
                    int[] after = { 3000, 10000, 30000, 60000 };
                    int step = 0;
                    var settle = new System.Windows.Forms.Timer { Interval = after[0] };
                    settle.Tick += delegate
                    {
                        island.ScreenChanged();
                        if (++step >= after.Length) { settle.Stop(); settle.Dispose(); }
                        else settle.Interval = after[step] - after[step - 1];
                    };
                    island.HandleCreated += delegate { settle.Start(); };
                }
                island.HandleCreated += delegate
                {
                    UpdateTray();
                    // First run: pair the phone and connect agents. Login start stays quiet.
                    if (!bridge.C.WizardDone && !login) island.BeginInvoke((Action)island.StartWizard);
                };
                Application.Run(island);
            }
            finally
            {
                if (bridge != null) bridge.Stop();
                if (tray != null) { tray.Visible = false; tray.Dispose(); }
                mutex.ReleaseMutex();
            }
            return 0;
        }

        static void Post(Action a)
        {
            try { if (island != null && island.IsHandleCreated && !island.IsDisposed) island.BeginInvoke(a); }
            catch (Exception) { }
        }

        // Tepi's tray menu, trimmed: title, pair, agents, show/hide, settings, quit
        static ContextMenuStrip TrayMenu()
        {
            var menu = new ContextMenuStrip { ShowCheckMargin = true, ShowImageMargin = false };
            menu.Items.Add(new ToolStripMenuItem(App.Name) { Enabled = false });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem(Lang.T("Pasangkan HP"), null, delegate { island.StartWizard(); }));
            menu.Items.Add(new ToolStripMenuItem(Lang.T("Hubungkan agen") + "…", null, delegate { ShowPrefs("agents"); }));
            var hide = new ToolStripMenuItem(bridge.C.IslandHidden ? Lang.T("Tampilkan island") : Lang.T("Sembunyikan island"), null, delegate
            {
                island.SetHidden(!bridge.C.IslandHidden);
                RebuildTray();
            });
            menu.Items.Add(hide);
            // Dragged away from the middle (or to another screen): one click back
            if (!island.Centered) menu.Items.Add(new ToolStripMenuItem(Lang.T("Kembalikan ke tengah"), null, delegate { island.ResetPlace(); RebuildTray(); }));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem(Lang.T("Pengaturan") + "…", null, delegate { ShowPrefs(null); }));
            menu.Items.Add(new ToolStripMenuItem(Lang.T("Keluar"), null, delegate { Application.Exit(); }));
            MenuLook.Apply(menu);
            return menu;
        }

        static NotifyIcon MakeTray()
        {
            var t = new NotifyIcon { Text = App.Name, Icon = Brand.Tray(null), ContextMenuStrip = TrayMenu(), Visible = true };
            t.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) island.TogglePanel(); };
            return t;
        }

        // Language or theme changed, or the island hidden: fresh labels and colours
        public static void RebuildTray()
        {
            if (tray == null) return;
            var old = tray.ContextMenuStrip;
            tray.ContextMenuStrip = TrayMenu();
            if (old != null) old.Dispose();
        }

        static void UpdateTray()
        {
            if (tray == null) return;
            int asks = bridge.M.Approvals.Count;
            string state = asks > 0 ? "ask" : bridge.Link.IsPaired && bridge.Link.Online ? "on" : "off";
            string tip = App.Name + " · " + (asks > 0 ? asks + " izin menunggu" : bridge.Link.IsPaired ? (bridge.Link.Online ? Lang.T("HP tersambung") : Lang.T("HP terputus")) : Lang.T("HP belum dipasangkan"));
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            if (state == trayState) return;
            trayState = state;
            var old = tray.Icon;
            tray.Icon = Brand.Tray(state == "ask" ? Color.FromArgb(255, 245, 180, 60) : state == "on" ? Color.FromArgb(255, 90, 210, 130) : (Color?)null);
            if (old != null) old.Dispose();
        }

        // One settings window; page: "akun", "agents", "messages" or null for the last one
        public static void ShowPrefs(string page)
        {
            if (prefs != null && !prefs.IsDisposed)
            {
                if (page != null) prefs.Open(page, true);
                if (prefs.WindowState == FormWindowState.Minimized) prefs.WindowState = FormWindowState.Normal;
                prefs.Activate();
                return;
            }
            prefs = new Prefs(bridge, page, Repaint, RebuildTray);
            prefs.FormClosed += delegate { prefs = null; };
            prefs.Show();
            prefs.Activate();
        }

        public static void ShowPrefs() { ShowPrefs(null); }

        public static void Repaint() { if (island != null) island.Kick(); }

        // One exe, no installer: the first start copies itself to %LOCALAPPDATA%\Programs\AgentBridge,
        // adds a Start menu shortcut and runs from there (a stable path for hooks and autostart).
        // A newer download started later replaces the installed copy. Skipped with portable.txt next
        // to the exe, in test mode, or when already installed.
        static bool SelfInstall(Mutex mutex)
        {
            if (Config.TestMode) return false;
            try
            {
                string me = Application.ExecutablePath;
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "AgentBridge");
                string target = Path.Combine(dir, "AgentBridge.exe");
                if (string.Equals(Path.GetFullPath(me), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) return false;
                if (File.Exists(Path.Combine(Path.GetDirectoryName(me), "portable.txt"))) return false;
                Directory.CreateDirectory(dir);
                File.Copy(me, target, true);
                Shortcut(target);
                mutex.ReleaseMutex();
                System.Diagnostics.Process.Start(target);
                return true;
            }
            catch (Exception ex)
            {
                // Could not copy (in use, policy): run from here
                Log.Write("self install: " + ex.Message);
                return false;
            }
        }

        static void Shortcut(string target)
        {
            try
            {
                string lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), App.Name + ".lnk");
                var type = Type.GetTypeFromProgID("WScript.Shell");
                if (type == null) return;
                object shell = Activator.CreateInstance(type);
                object sc = type.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                var st = sc.GetType();
                st.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { target });
                st.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { Path.GetDirectoryName(target) });
                st.InvokeMember("Description", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { App.Name });
                st.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, sc, null);
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(sc);
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
            }
            catch (Exception ex) { Log.Write("shortcut: " + ex.Message); }
        }
    }
}
