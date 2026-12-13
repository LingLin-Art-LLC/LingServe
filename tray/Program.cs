using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace LingServeTray
{
    class Site
    {
        public string Id, Name, Status, Port, FrontPort, Domain, Root, Loopback;
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool created;
            using (var mx = new Mutex(true, "Local\\LingServeTray", out created))
            {
                if (!created) return;
                ApplicationConfiguration.Initialize();
                Application.Run(new TrayContext());
            }
        }
    }

    class TrayContext : ApplicationContext
    {
        readonly string home, appRoot, stateDir, cmdDir, logsDir;
        readonly NotifyIcon tray = new NotifyIcon();
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        List<Site> sites = new List<Site>();
        bool engineAlive;
        string lastSig = "";
        string iconKey = "";
        int cmdSeq;

        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        public TrayContext()
        {
            string env = Environment.GetEnvironmentVariable("LINGSERVE_HOME");
            home = !string.IsNullOrEmpty(env) ? env : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lingserve");
            string exeDir = AppContext.BaseDirectory.TrimEnd('\\');
            appRoot = Path.GetFileName(exeDir).Equals("bin", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(exeDir) : exeDir;
            stateDir = Path.Combine(home, "state");
            cmdDir = Path.Combine(home, "cmd");
            logsDir = Path.Combine(home, "logs");

            tray.ContextMenuStrip = menu;
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) OpenPanel(); };
            menu.Opening += (s, e) => { Refresh(); BuildMenu(); };
            tray.Visible = true;

            Refresh();
            if (!engineAlive) StartEngine();
            BuildMenu();

            timer.Interval = 2000;
            timer.Tick += (s, e) => Refresh();
            timer.Start();
        }

        // ---------- state ----------
        static long Now() { return DateTimeOffset.UtcNow.ToUnixTimeSeconds(); }

        string[] ReadLines(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs))
                    return sr.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToArray();
            }
            catch (Exception) { return new string[0]; }
        }

        void Refresh()
        {
            bool alive = false;
            foreach (var l in ReadLines(Path.Combine(stateDir, "daemon.tsv")))
            {
                var f = l.Split('\t');
                long n;
                if (f.Length > 1 && f[0] == "now" && long.TryParse(f[1], out n)) alive = Math.Abs(Now() - n) <= 5;
            }
            var list = new List<Site>();
            if (alive)
            {
                foreach (var l in ReadLines(Path.Combine(stateDir, "sites.tsv")))
                {
                    var f = l.Split('\t');
                    if (f.Length < 6) continue;
                    list.Add(new Site
                    {
                        Id = f[0], Name = f[1], Status = f[2], Port = f[4], FrontPort = f[5],
                        Domain = f.Length > 6 ? f[6] : "", Root = f.Length > 20 ? f[20] : "",
                        Loopback = f.Length > 23 ? f[23] : ""
                    });
                }
            }
            engineAlive = alive;
            sites = list.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();

            int running = sites.Count(s => IsUp(s));
            int bad = sites.Count(s => s.Status == "crashed" || s.Status == "unhealthy");
            string key = !alive ? "down" : (sites.Count > 0 && running == sites.Count) ? "ok" : (running == 0 && sites.Count > 0) ? "idle" : bad > 0 ? "warn" : "ok";
            if (key != iconKey) { SetIcon(key); iconKey = key; }

            string tip = !alive ? "LingServe: engine not running"
                : "LingServe: " + running + "/" + sites.Count + " sites up" + (bad > 0 ? ", " + bad + " with problems" : "");
            if (tip.Length > 63) tip = tip.Substring(0, 63);
            tray.Text = tip;

            string sig = alive + "|" + string.Join(";", sites.Select(s => s.Id + s.Status));
            if (menu.Visible && sig != lastSig) BuildMenu();
            lastSig = sig;
            CheckPendingRemove();
        }

        static bool IsUp(Site s) { return s.Status == "running" || s.Status == "external" || s.Status == "starting"; }

        // ---------- icon ----------
        void SetIcon(string key)
        {
            Color c = key == "ok" ? Color.FromArgb(52, 199, 89)
                    : key == "warn" ? Color.FromArgb(255, 176, 32)
                    : key == "idle" ? Color.FromArgb(150, 150, 160)
                    : Color.FromArgb(235, 70, 70);
            int sz = 32;
            using (var bmp = new Bitmap(sz, sz))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var path = RoundRect(1, 1, sz - 2, sz - 2, 8))
                using (var bg = new LinearGradientBrush(new Rectangle(0, 0, sz, sz), Color.FromArgb(44, 48, 66), Color.FromArgb(22, 24, 36), 90f))
                    g.FillPath(bg, path);
                // three server rack bars
                using (var br = new SolidBrush(Color.FromArgb(235, 238, 248)))
                    for (int i = 0; i < 3; i++)
                        g.FillRectangle(br, 7, 6 + i * 6, 14, 4);
                // status dot
                using (var br = new SolidBrush(c))
                    g.FillEllipse(br, 17, 17, 13, 13);
                using (var pen = new Pen(Color.FromArgb(22, 24, 36), 2f))
                    g.DrawEllipse(pen, 17, 17, 13, 13);
                IntPtr h = bmp.GetHicon();
                try { using (var tmp = Icon.FromHandle(h)) { var old = tray.Icon; tray.Icon = (Icon)tmp.Clone(); if (old != null) old.Dispose(); } }
                finally { DestroyIcon(h); }
            }
        }

        static GraphicsPath RoundRect(int x, int y, int w, int h, int r)
        {
            var p = new GraphicsPath();
            p.AddArc(x, y, r, r, 180, 90); p.AddArc(x + w - r, y, r, r, 270, 90);
            p.AddArc(x + w - r, y + h - r, r, r, 0, 90); p.AddArc(x, y + h - r, r, r, 90, 90);
            p.CloseFigure(); return p;
        }

        // ---------- menu ----------
        static string Glyph(string status)
        {
            switch (status)
            {
                case "running": return "● ";
                case "external": return "◑ ";
                case "starting": return "◌ ";
                case "crashed": case "unhealthy": return "⚠ ";
                default: return "○ ";
            }
        }

        void BuildMenu()
        {
            menu.SuspendLayout();
            menu.Items.Clear();

            var header = new ToolStripMenuItem(tray.Text) { Enabled = false };
            menu.Items.Add(header);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Open LingServe control panel", null, (s, e) => OpenPanel());

            if (!engineAlive)
            {
                menu.Items.Add("Start engine", null, (s, e) => StartEngine());
            }
            else
            {
                menu.Items.Add(new ToolStripSeparator());
                var sub = new ToolStripMenuItem("Sites (" + sites.Count + ")");
                foreach (var site in sites)
                {
                    var si = new ToolStripMenuItem(Glyph(site.Status) + site.Name + "  —  " + site.Status);
                    var s0 = site;
                    bool up = IsUp(s0);
                    si.DropDownItems.Add(new ToolStripMenuItem("Start", null, (a, b) => Send("start", s0.Id)) { Enabled = !up });
                    si.DropDownItems.Add(new ToolStripMenuItem("Stop", null, (a, b) => Send("stop", s0.Id)) { Enabled = up });
                    si.DropDownItems.Add(new ToolStripMenuItem("Restart", null, (a, b) => Send("restart", s0.Id)));
                    si.DropDownItems.Add(new ToolStripSeparator());
                    si.DropDownItems.Add("Open in browser", null, (a, b) => OpenSite(s0));
                    si.DropDownItems.Add("Open site folder", null, (a, b) => OpenPath(s0.Root));
                    si.DropDownItems.Add("View console log", null, (a, b) => OpenPath(Path.Combine(logsDir, s0.Id, "console.log")));
                    si.DropDownItems.Add(new ToolStripSeparator());
                    si.DropDownItems.Add("Remove from LingServe\u2026", null, (a, b) => RemoveSite(s0));
                    sub.DropDownItems.Add(si);
                }
                if (sites.Count == 0) sub.DropDownItems.Add(new ToolStripMenuItem("(no sites)") { Enabled = false });
                menu.Items.Add(sub);
                menu.Items.Add("Start all sites", null, (s, e) => Send("start_all"));
                menu.Items.Add("Stop all sites", null, (s, e) => Send("stop_all"));
            }

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Open logs folder", null, (s, e) => OpenPath(logsDir));
            menu.Items.Add("Open event log", null, (s, e) => OpenPath(Path.Combine(logsDir, "events.tsv")));
            menu.Items.Add("Open data folder", null, (s, e) => OpenPath(home));
            menu.Items.Add(new ToolStripSeparator());

            var auto = new ToolStripMenuItem("Start tray with Windows") { Checked = GetRunAtLogin(), CheckOnClick = true };
            auto.CheckedChanged += (s, e) => SetRunAtLogin(auto.Checked);
            menu.Items.Add(auto);

            if (engineAlive)
                menu.Items.Add("Stop engine (sites keep running)", null, (s, e) => Send("shutdown"));
            menu.Items.Add("Exit tray", null, (s, e) => { tray.Visible = false; ExitThread(); });
            menu.ResumeLayout();
        }

        // ---------- actions ----------
        void Send(params string[] fields)
        {
            try
            {
                Directory.CreateDirectory(cmdDir);
                string name = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "-" + (cmdSeq++) + "-tray";
                string tmp = Path.Combine(cmdDir, name + ".tmp");
                File.WriteAllText(tmp, string.Join("\t", fields) + "\n");
                File.Move(tmp, Path.Combine(cmdDir, name + ".cmd"));
            }
            catch (Exception e) { tray.ShowBalloonTip(3000, "LingServe", "Command failed: " + e.Message, ToolTipIcon.Error); }
        }

        // ---------- remove (password gated) ----------
        string pendingRemove; string pendingName; DateTime pendingSince;

        void RemoveSite(Site s)
        {
            var r = MessageBox.Show(
                "Stop managing \"" + s.Name + "\"?\n\nThe site's folder, data and snapshots stay where they are; only its LingServe registration is dropped.",
                "Remove site", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (r != DialogResult.OK) return;

            string pw = null;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                pw = AskPassword(s.Name, attempt > 1 ? "Wrong password, try again (" + attempt + "/3)." : null);
                if (pw == null) return;
                if (CheckPassword(pw)) { goto ok; }
                Thread.Sleep(1500); // slow down guessing
            }
            tray.ShowBalloonTip(4000, "LingServe", "Too many wrong passwords. \"" + s.Name + "\" was not removed.", ToolTipIcon.Error);
            return;
        ok:
            pendingRemove = s.Id; pendingName = s.Name; pendingSince = DateTime.UtcNow;
            Send("remove", s.Id, pw);
            pw = null;
            tray.ShowBalloonTip(5000, "LingServe", "Removing \"" + s.Name + "\". ", ToolTipIcon.Info);
        }

        void CheckPendingRemove()
        {
            if (pendingRemove == null) return;
            if (engineAlive && !sites.Any(x => x.Id == pendingRemove))
            {
                tray.ShowBalloonTip(4000, "LingServe", "\"" + pendingName + "\" removed. Its files were left untouched.", ToolTipIcon.Info);
                pendingRemove = null;
            }
            else if ((DateTime.UtcNow - pendingSince).TotalSeconds > 150)
            {
                tray.ShowBalloonTip(5000, "LingServe", "\"" + pendingName + "\" was not removed (wrong password or the engine refused). See the event log.", ToolTipIcon.Warning);
                pendingRemove = null;
            }
        }

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool LogonUser(string user, string domain, string password, int logonType, int provider, out IntPtr token);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

        static bool CheckPassword(string password)
        {
            if (string.IsNullOrEmpty(password)) return false;
            IntPtr tok;
            // LOGON32_LOGON_NETWORK (3) validates the account password without creating a session we keep.
            bool ok = LogonUser(Environment.UserName, Environment.UserDomainName, password, 3, 0, out tok);
            if (ok) CloseHandle(tok);
            return ok;
        }

        static string AskPassword(string siteName, string error)
        {
            using (var f = new Form())
            {
                f.Text = "Confirm removal";
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = FormStartPosition.CenterScreen;
                f.MaximizeBox = false; f.MinimizeBox = false; f.ShowInTaskbar = true; f.TopMost = true;
                f.ClientSize = new Size(380, error == null ? 130 : 152);
                int y = 14;
                f.Controls.Add(new Label { Left = 14, Top = y, Width = 352, Height = 36, Text = "Enter your Windows password to remove \"" + siteName + "\" from LingServe." });
                y += 40;
                if (error != null) { f.Controls.Add(new Label { Left = 14, Top = y, Width = 352, Height = 18, Text = error, ForeColor = Color.Firebrick }); y += 22; }
                var tb = new TextBox { Left = 14, Top = y, Width = 352, UseSystemPasswordChar = true };
                f.Controls.Add(tb); y += 34;
                var ok = new Button { Text = "Remove", Left = 206, Top = y, Width = 76, DialogResult = DialogResult.OK };
                var cancel = new Button { Text = "Cancel", Left = 290, Top = y, Width = 76, DialogResult = DialogResult.Cancel };
                f.Controls.Add(ok); f.Controls.Add(cancel);
                f.AcceptButton = ok; f.CancelButton = cancel;
                f.Shown += (a, b) => { f.Activate(); tb.Focus(); };
                return f.ShowDialog() == DialogResult.OK ? tb.Text : null;
            }
        }

        void StartEngine()
        {
            string exe = Path.Combine(appRoot, "bin", "lingserved.exe");
            if (!File.Exists(exe)) { tray.ShowBalloonTip(3000, "LingServe", "lingserved.exe not found in " + Path.Combine(appRoot, "bin"), ToolTipIcon.Error); return; }
            try
            {
                Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = false, CreateNoWindow = true });
            }
            catch (Exception e) { tray.ShowBalloonTip(3000, "LingServe", "Could not start engine: " + e.Message, ToolTipIcon.Error); }
        }

        void OpenPanel()
        {
            string bat = Path.Combine(appRoot, "run.bat");
            if (!File.Exists(bat)) { OpenPath(appRoot); return; }
            try
            {
                Process.Start(new ProcessStartInfo("cmd.exe", "/c \"" + bat + "\"") { WorkingDirectory = appRoot, UseShellExecute = false, CreateNoWindow = true });
            }
            catch (Exception e) { tray.ShowBalloonTip(3000, "LingServe", "Could not open panel: " + e.Message, ToolTipIcon.Error); }
        }

        void OpenSite(Site s)
        {
            string url = !string.IsNullOrEmpty(s.Loopback) && s.FrontPort != "0" ? "http://" + s.Loopback + ":" + s.FrontPort + "/"
                       : "http://127.0.0.1:" + s.Port + "/";
            OpenPath(url);
        }

        static void OpenPath(string p)
        {
            if (string.IsNullOrEmpty(p)) return;
            try { Process.Start(new ProcessStartInfo(p) { UseShellExecute = true }); } catch (Exception) { }
        }

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        static bool GetRunAtLogin()
        {
            try { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("LingServeTray") != null; }
            catch (Exception) { return false; }
        }
        static void SetRunAtLogin(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (on) k.SetValue("LingServeTray", "\"" + Environment.ProcessPath + "\"");
                    else k.DeleteValue("LingServeTray", false);
                }
            }
            catch (Exception) { }
        }

        protected override void ExitThreadCore()
        {
            timer.Stop(); tray.Visible = false; tray.Dispose();
            base.ExitThreadCore();
        }
    }
}
