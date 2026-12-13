using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace LingServe
{
    public sealed class Engine
    {
        public readonly Dictionary<string, SiteRuntime> Sites = new Dictionary<string, SiteRuntime>(StringComparer.OrdinalIgnoreCase);
        readonly object gate = new object();
        readonly Dictionary<string, Listener> fronts = new Dictionary<string, Listener>();
        Listener vhost;
        Dictionary<int, int> portTable = new Dictionary<int, int>();
        DateTime portTableAt = DateTime.MinValue;
        readonly BlockingCollection<string[]> queue = new BlockingCollection<string[]>();
        readonly long started = U.Now();
        public volatile bool Quit;
        string vhostBind = "127.0.0.1";
        int vhostPort = 8088;
        DateTime lastSlow = DateTime.MinValue, lastVerify = DateTime.MinValue, lastPrune = DateTime.UtcNow;
        readonly Dictionary<string, long> mailOffsets = new Dictionary<string, long>();
        readonly Dictionary<string, int> mailSent = new Dictionary<string, int>();
        readonly Dictionary<string, string> mailLast = new Dictionary<string, string>();
        int mailDay = DateTime.Now.DayOfYear;

        public void Start()
        {
            var ei = Ini.Read(Path.Combine(Home.Root, "engine.ini"));
            if (ei.ContainsKey("vhost_bind")) vhostBind = ei["vhost_bind"];
            if (ei.ContainsKey("vhost_port")) vhostPort = U.ToInt(ei["vhost_port"], 8088);

            foreach (string f in Directory.GetFiles(Home.Sites, "*.ini"))
            {
                try
                {
                    var cfg = SiteConfig.Load(f);
                    if (cfg.Id.Length == 0 || !Directory.Exists(cfg.Root)) { if (cfg.Id.Length > 0) Events.Warn(cfg.Id, "config", "root folder missing: " + cfg.Root); if (cfg.Id.Length == 0) continue; }
                    Register(cfg);
                }
                catch (Exception e) { Events.Error("-", "config", "bad site file " + Path.GetFileName(f) + ": " + e.Message); }
            }
            vhost = new Listener(this, vhostBind, vhostPort, null);
            vhost.Label = "vhost " + vhostBind + ":" + vhostPort;
            vhost.Start();
            WriteHostsMap();
            Events.Info("-", "engine", "started, " + Sites.Count + " site(s), vhost on " + vhostBind + ":" + vhostPort);

            var worker = new Thread(CommandWorker) { IsBackground = true, Name = "commands" };
            worker.Start();

            int delay = 0;
            foreach (var s in Sites.Values.OrderBy(x => x.Id))
            {
                string a = s.Config.Autostart;
                if (a == "login" || a == "boot")
                {
                    var site = s;
                    int d = delay;
                    ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(d); site.Start(this); });
                    delay += 1500;
                }
                else if (s.IsStatic && s.Config.Autostart != "none") s.Start(this);
            }
        }

        SiteRuntime Register(SiteConfig cfg)
        {
            lock (gate)
            {
                if (cfg.Get("loopback_ip").Length == 0)
                {
                    var used = new HashSet<string>(Sites.Values.Select(x => x.Config.Loopback));
                    for (int n = 1; n < 250; n++) { string ip = "127.77.0." + n; if (!used.Contains(ip)) { cfg.Set("loopback_ip", ip); break; } }
                }
                if (cfg.FrontPort == 0)
                {
                    var used = new HashSet<int>(Sites.Values.Select(x => x.Config.FrontPort));
                    int p = 18400;
                    while (used.Contains(p) || IsPortBusy(p)) p++;
                    cfg.Set("front_port", p.ToString());
                }
                cfg.Save();
                var rt = new SiteRuntime(cfg);
                Sites[cfg.Id] = rt;
                var l = new Listener(this, cfg.Loopback, cfg.FrontPort, cfg.Id);
                l.Label = "front " + cfg.Id + " " + cfg.Loopback + ":" + cfg.FrontPort;
                l.Start();
                fronts[cfg.Id] = l;
                ThreadPool.QueueUserWorkItem(_ => rt.Freeze.Init());
                return rt;
            }
        }

        bool IsPortBusy(int p) { return PortOwner(p, out _); }

        public bool PortOwner(int port, out int pid)
        {
            if ((DateTime.UtcNow - portTableAt).TotalSeconds > 1.5)
            {
                portTable = Net.ListeningPorts();
                portTableAt = DateTime.UtcNow;
            }
            if (portTable.TryGetValue(port, out pid))
            {
                foreach (var s in Sites.Values) if (s.Pid == pid && s.Pid != 0 && s.Status != "external") return false;
                return true;
            }
            pid = 0;
            return false;
        }

        public SiteRuntime FindById(string id)
        {
            SiteRuntime s;
            lock (gate) return Sites.TryGetValue(id, out s) ? s : null;
        }

        public SiteRuntime FindByHost(string host)
        {
            host = host.ToLowerInvariant();
            lock (gate)
            {
                foreach (var s in Sites.Values)
                    foreach (string d in s.Config.Domains)
                    {
                        string dd = d.ToLowerInvariant();
                        if (dd == host) return s;
                        if (dd.StartsWith("*.") && host.EndsWith(dd.Substring(1))) return s;
                    }
                foreach (var s in Sites.Values) if (s.Id == host) return s;
            }
            return null;
        }

        public string SiteListHtml()
        {
            var sb = new StringBuilder("<ul style=\"padding-left:1.2em\">");
            lock (gate)
                foreach (var s in Sites.Values.OrderBy(x => x.Id))
                    sb.Append("<li>").Append(System.Net.WebUtility.HtmlEncode(s.Config.Name)).Append(" <span style=\"color:#8c9098\">").Append(System.Net.WebUtility.HtmlEncode(s.Config.Get("domain", "-"))).Append(" &middot; ").Append(s.Status).Append("</span></li>");
            sb.Append("</ul>");
            return sb.ToString();
        }

        void WriteHostsMap()
        {
            var sb = new StringBuilder("# written by lingserved; domain<TAB>target\n");
            lock (gate)
                foreach (var s in Sites.Values.OrderBy(x => x.Id))
                    foreach (string d in s.Config.Domains)
                        sb.Append(d).Append('\t').Append("http://").Append(s.Config.Loopback).Append(':').Append(s.Config.FrontPort).Append('\n');
            U.WriteAtomic(Path.Combine(Home.Root, "hosts.map"), sb.ToString());
        }

        public void Enqueue(string[] cmd) { queue.Add(cmd); }

        void CommandWorker()
        {
            foreach (string[] c in queue.GetConsumingEnumerable())
            {
                try { Exec(c); }
                catch (Exception e) { Events.Error(c.Length > 1 ? c[1] : "-", "config", "command " + c[0] + " failed: " + e.Message); }
            }
        }

        public void PollCommands()
        {
            string[] files;
            try { files = Directory.GetFiles(Home.Cmd, "*.cmd"); } catch (Exception) { return; }
            Array.Sort(files, StringComparer.Ordinal);
            foreach (string f in files)
            {
                try
                {
                    string line = File.ReadAllText(f).Split('\n')[0].TrimEnd('\r');
                    File.Delete(f);
                    if (line.Length > 0) Enqueue(line.Split('\t'));
                }
                catch (IOException) { }
            }
        }

        void Exec(string[] c)
        {
            string verb = c[0].ToLowerInvariant();
            string arg = c.Length > 1 ? c[1] : "";
            SiteRuntime s = arg.Length > 0 ? FindById(arg) : null;
            switch (verb)
            {
                case "add": AddFolder(arg); return;
                case "start_all": foreach (var x in Sites.Values.ToList()) x.Start(this); return;
                case "stop_all": foreach (var x in Sites.Values.ToList()) x.Stop(); return;
                case "reload": WriteHostsMap(); return;
                case "autostart_install": AutostartInstall(arg != "none"); return;
                case "shutdown": Quit = true; return;
            }
            if (s == null) { Events.Warn("-", "config", "unknown site '" + arg + "' for " + verb); return; }
            switch (verb)
            {
                case "remove":
                    {
                        string why;
                        if (!Auth.Confirm(c.Length > 2 ? c[2] : "", out why))
                        {
                            Events.Warn(s.Id, "config", "remove refused: " + why);
                            break;
                        }
                    }
                    s.Stop(); s.Freeze.StopWatching();
                    lock (gate) { Sites.Remove(s.Id); if (fronts.ContainsKey(s.Id)) { fronts[s.Id].Stop(); fronts.Remove(s.Id); } }
                    try { File.Delete(s.Config.FilePath); } catch (Exception) { }
                    WriteHostsMap();
                    Events.Info(s.Id, "config", "removed from LingServe after authentication (files untouched; vault kept at " + Path.Combine(Home.Vault, s.Id) + ")");
                    break;
                case "start": s.Start(this); break;
                case "stop": s.Stop(); break;
                case "restart": s.Restart(this); break;
                case "set": SetKey(s, c.Length > 2 ? c[2] : "", c.Length > 3 ? c[3] : ""); break;
                case "stamp": s.Freeze.Stamp(); break;
                case "verify": s.Freeze.Verify(); break;
                case "heal": s.Freeze.Heal(); break;
                case "lock":
                    if (s.Freeze.StampEpoch == 0) s.Freeze.Stamp();
                    s.Config.Set("locked", "1"); s.Config.Save();
                    Events.Info(s.Id, "freeze", "locked: app files are verified against the stamp on every start and every minute");
                    break;
                case "unlock": s.Config.Set("locked", "0"); s.Config.Save(); Events.Info(s.Id, "freeze", "unlocked"); break;
                case "commit": if (!s.Freeze.CommitData("manual", true)) Events.Info(s.Id, "freeze", "nothing changed since last commit"); break;
                case "restore":
                    {
                        string id = c.Length > 2 ? c[2] : "";
                        bool was = s.Alive || s.Status == "running" || s.Status == "starting" || s.Status == "unhealthy";
                        if (was) s.Stop();
                        bool ok = s.Freeze.RestoreData(id, true);
                        if (was) s.Start(this);
                        if (!ok) Events.Error(s.Id, "freeze", "restore did not complete");
                        break;
                    }
                case "restore_stamp":
                    {
                        bool was = s.Alive || s.Status == "running" || s.Status == "starting" || s.Status == "unhealthy";
                        if (was) s.Stop();
                        s.Freeze.Heal();
                        if (was) s.Start(this);
                        break;
                    }
                case "export":
                    s.Freeze.Export(c.Length > 2 ? c[2] : Path.Combine(Home.Root, "exports"), c.Length > 3 && c[3] == "1");
                    break;
                default: Events.Warn(s.Id, "config", "unknown command " + verb); break;
            }
        }

        void AddFolder(string folder)
        {
            if (folder.Length == 0 || !Directory.Exists(folder)) { Events.Error("-", "config", "folder not found: " + folder); return; }
            var cfg = Detect.FromFolder(folder, p => IsPortBusy(p) || Sites.Values.Any(x => x.Config.Port == p));
            if (Sites.ContainsKey(cfg.Id)) { Events.Warn(cfg.Id, "config", "already registered"); return; }
            if (Sites.Values.Any(x => x.Config.Root.Equals(cfg.Root, StringComparison.OrdinalIgnoreCase))) { Events.Warn(cfg.Id, "config", "folder already registered"); return; }
            var rt = Register(cfg);
            WriteHostsMap();
            Events.Info(cfg.Id, "config", "added " + cfg.Root + " as " + cfg.Kind + " site on port " + cfg.Port + (cfg.Command.Length > 0 ? ", command: " + cfg.Command : "") + ", data: " + cfg.Get("data_paths", "none"));
        }

        void SetKey(SiteRuntime s, string key, string val)
        {
            if (key.Length == 0) return;
            string[] allowed = { "name", "port", "domain", "autostart", "command", "cwd", "bind", "health", "data_paths", "mem_limit_mb", "sensitive", "restart_policy", "frozen", "locked", "ignore", "companions", "mail_outbox", "max_vault_gb", "max_file_mb", "commit_min_s", "offline_message", "timeline", "sandbox_env", "load_dotenv", "kind", "max_procs" };
            if (!allowed.Contains(key, StringComparer.OrdinalIgnoreCase) && !key.StartsWith("env.", StringComparison.OrdinalIgnoreCase))
            { Events.Warn(s.Id, "config", "cannot set '" + key + "'"); return; }
            s.Config.Set(key, val);
            s.Config.Save();
            if (key == "domain") WriteHostsMap();
            if (key == "data_paths") s.Freeze.Reconfigure();
            if (key == "frozen" && val == "1") s.Freeze.SetPin();
            Events.Info(s.Id, "config", key + " = " + (key.StartsWith("env.") ? "(set)" : val));
        }

        void AutostartInstall(bool on)
        {
            string startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            string lnk = Path.Combine(startup, "LingServe Engine.lnk");
            if (!on) { try { File.Delete(lnk); } catch (Exception) { } Events.Info("-", "engine", "autostart at login removed"); return; }
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                dynamic sh = Activator.CreateInstance(t);
                dynamic sc = sh.CreateShortcut(lnk);
                sc.TargetPath = Environment.ProcessPath;
                sc.WorkingDirectory = Path.GetDirectoryName(Environment.ProcessPath);
                sc.Description = "LingServe engine";
                sc.WindowStyle = 7;
                sc.Save();
                Events.Info("-", "engine", "autostart at login installed (" + lnk + ")");
            }
            catch (Exception e) { Events.Error("-", "engine", "autostart failed: " + e.Message); }
        }

        public void Tick(int n)
        {
            PollCommands();
            foreach (var s in Sites.Values.ToList())
            {
                try { s.Tick(this); s.Freeze.Tick(); } catch (Exception e) { Events.Error(s.Id, "supervisor", "tick: " + e.Message); }
                if (s.Config.Locked && (DateTime.UtcNow - lastVerify).TotalSeconds > 60 && (s.Status == "running" || s.IsStatic))
                    ThreadPool.QueueUserWorkItem(_ => { try { int d = s.Freeze.VerifyAndHeal(true); } catch (Exception) { } });
            }
            if ((DateTime.UtcNow - lastVerify).TotalSeconds > 60) lastVerify = DateTime.UtcNow;
            if ((DateTime.UtcNow - lastPrune).TotalHours > 6)
            {
                lastPrune = DateTime.UtcNow;
                foreach (var s in Sites.Values.ToList()) { var site = s; ThreadPool.QueueUserWorkItem(_ => { try { site.Freeze.Prune(); } catch (Exception) { } }); }
            }
            WriteState(n % 2 == 0);
        }

        void WriteState(bool full)
        {
            var d = new StringBuilder();
            d.Append("pid\t").Append(Environment.ProcessId).Append('\n');
            d.Append("version\t2030.1.0\n");
            d.Append("started\t").Append(started).Append('\n');
            d.Append("now\t").Append(U.Now()).Append('\n');
            d.Append("vhost_port\t").Append(vhostPort).Append('\n');
            d.Append("vhost_bind\t").Append(vhostBind).Append('\n');
            d.Append("sites\t").Append(Sites.Count).Append('\n');
            d.Append("tz_offset\t").Append((int)TimeZoneInfo.Local.GetUtcOffset(DateTime.Now).TotalSeconds).Append('\n');
            d.Append("home\t").Append(Home.Root).Append('\n');
            U.WriteAtomic(Path.Combine(Home.State, "daemon.tsv"), d.ToString());

            var sb = new StringBuilder();
            foreach (var s in Sites.Values.OrderBy(x => x.Id))
            {
                var c = s.Config;
                string status = s.Status;
                if (s.Freeze.DriftFiles > 0 && !c.Locked && status == "running") { }
                sb.Append(string.Join("\t", new[] {
                    c.Id, c.Name, status, s.Pid.ToString(), c.Port.ToString(), c.FrontPort.ToString(),
                    c.Get("domain", ""), c.Autostart, s.UptimeS.ToString(), s.Restarts.ToString(), s.MemMb.ToString(),
                    s.CpuPct.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    s.Stats.ReqTotal.ToString(), s.Stats.InTotal.ToString(), s.Stats.OutTotal.ToString(), s.Stats.ReqLastMinute().ToString(),
                    s.Stats.Err5xx.ToString(), c.Frozen ? "1" : "0", c.Locked ? "1" : "0", c.Sensitive ? "1" : "0",
                    c.Root, c.Kind, s.LastEvent, c.Loopback })).Append('\n');
            }
            U.WriteAtomic(Path.Combine(Home.State, "sites.tsv"), sb.ToString());

            if (!full) return;
            if (DateTime.Now.DayOfYear != mailDay) { mailDay = DateTime.Now.DayOfYear; mailSent.Clear(); }
            foreach (var s in Sites.Values.ToList())
            {
                try
                {
                    s.Stats.Flush();
                    WriteInfo(s);
                    WriteMail(s);
                }
                catch (Exception) { }
            }
        }

        void WriteInfo(SiteRuntime s)
        {
            var c = s.Config;
            var sb = new StringBuilder();
            Action<string, string> kv = (k, v) => sb.Append(k).Append('\t').Append(U.Clean(v)).Append('\n');
            kv("command", c.Command);
            kv("cwd", c.Cwd);
            kv("port", c.Port.ToString());
            kv("bind", c.BindHost);
            kv("health", c.Health.Length == 0 ? "tcp" : c.Health);
            kv("data_paths", c.Get("data_paths"));
            kv("stamp_epoch", s.Freeze.StampEpoch.ToString());
            kv("stamp_files", s.Freeze.StampFiles.ToString());
            kv("drift_files", s.Freeze.DriftFiles.ToString());
            kv("vault_bytes", s.Freeze.VaultBytes.ToString());
            kv("mem_limit_mb", c.MemLimitMb.ToString());
            kv("restart_policy", c.RestartPolicy);
            kv("protocols", "http");
            kv("loopback", c.Loopback + ":" + c.FrontPort);
            kv("busy", s.Freeze.Busy);
            kv("external", s.ExternalNote);
            kv("sandbox", "job object: kill-on-close, UI limits" + (c.MemLimitMb > 0 ? ", " + c.MemLimitMb + " MB cap" : "") + (c.Get("sandbox_env", "1") == "1" ? ", clean environment, private TEMP" : ""));
            U.WriteAtomic(Path.Combine(Home.State, "info_" + s.Id + ".tsv"), sb.ToString());
        }

        void WriteMail(SiteRuntime s)
        {
            var c = s.Config;
            string outbox = c.Get("mail_outbox");
            if (outbox.Length == 0) { try { File.Delete(Path.Combine(Home.State, "mail_" + s.Id + ".tsv")); } catch (Exception) { } return; }
            string ob = Path.IsPathRooted(outbox) ? outbox : Path.Combine(c.Root, outbox);
            int count = 0;
            try { if (Directory.Exists(ob)) count = Directory.GetFiles(ob).Length; } catch (Exception) { }
            string log = new[] { Path.Combine(c.Root, "mail_watcher.log"), Path.Combine(c.Root, "logs", "mail_watcher.log"), Path.Combine(Path.GetDirectoryName(ob) ?? "", "mail_watcher.log") }.FirstOrDefault(File.Exists);
            string watcher = "none";
            string last = "";
            if (log != null)
            {
                var fi = new FileInfo(log);
                watcher = (DateTime.UtcNow - fi.LastWriteTimeUtc).TotalMinutes < 10 ? "active" : "idle";
                long off;
                if (!mailOffsets.TryGetValue(s.Id, out off)) { off = Math.Max(0, fi.Length - 8192); }
                if (fi.Length < off) off = 0;
                using (var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    fs.Seek(off, SeekOrigin.Begin);
                    string txt = new StreamReader(fs, Encoding.UTF8).ReadToEnd();
                    int add = 0; string l2 = null;
                    foreach (string line in txt.Split('\n'))
                        if (line.Contains("[sent]")) { add++; l2 = line.Trim(); }
                    bool first = !mailOffsets.ContainsKey(s.Id);
                    if (!first) { int cur; mailSent.TryGetValue(s.Id, out cur); mailSent[s.Id] = cur + add; }
                    if (l2 != null) mailLast[s.Id] = l2;
                    mailOffsets[s.Id] = fi.Length;
                }
            }
            if (mailLast.ContainsKey(s.Id)) last = mailLast[s.Id];
            int sent; mailSent.TryGetValue(s.Id, out sent);
            var sb = new StringBuilder();
            sb.Append("outbox\t").Append(count).Append('\n');
            sb.Append("sent_today\t").Append(sent).Append('\n');
            sb.Append("last\t").Append(U.Clean(last)).Append('\n');
            sb.Append("watcher\t").Append(watcher).Append('\n');
            U.WriteAtomic(Path.Combine(Home.State, "mail_" + s.Id + ".tsv"), sb.ToString());
        }

        public void Shutdown()
        {
            foreach (var s in Sites.Values.ToList()) { try { s.Stats.Flush(); s.Shutdown(); } catch (Exception) { } }
            foreach (var l in fronts.Values) l.Stop();
            if (vhost != null) vhost.Stop();
            Events.Info("-", "engine", "stopped");
        }
    }
}
