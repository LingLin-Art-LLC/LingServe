using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace LingServe
{
    public sealed class SiteRuntime
    {
        public SiteConfig Config;
        public SiteStats Stats;
        public Freeze Freeze;
        public volatile string Status = "stopped";
        public int Restarts;
        public string LastEvent = "";
        public int Pid;
        public long MemMb;
        public double CpuPct;
        public string ExternalNote = "";

        readonly object gate = new object();
        Process proc;
        Job job;
        readonly List<Process> companions = new List<Process>();
        DateTime startedAt = DateTime.MinValue;
        bool stopRequested;
        DateTime nextRestart = DateTime.MinValue;
        int fastCrashes;
        DateTime lastCrash = DateTime.MinValue;
        int healthFails;
        DateTime lastHealth = DateTime.MinValue;
        long lastCpu;
        DateTime lastCpuAt = DateTime.UtcNow;
        RollingLog console;
        static readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };

        static readonly string[] EnvKeep =
        {
            "PATH","SystemRoot","SystemDrive","windir","COMSPEC","PATHEXT","USERNAME","USERDOMAIN","USERPROFILE","APPDATA","LOCALAPPDATA",
            "ProgramData","ProgramFiles","ProgramFiles(x86)","ProgramW6432","HOMEDRIVE","HOMEPATH","NUMBER_OF_PROCESSORS","OS",
            "PROCESSOR_ARCHITECTURE","PROCESSOR_IDENTIFIER","COMPUTERNAME","CommonProgramFiles","ALLUSERSPROFILE","PUBLIC","SSL_CERT_FILE"
        };

        public SiteRuntime(SiteConfig cfg)
        {
            Config = cfg;
            Stats = new SiteStats(cfg.Id);
            Freeze = new Freeze(this);
            console = new RollingLog(Path.Combine(Home.SiteLogs(cfg.Id), "console.log"), 2 * 1024 * 1024);
        }

        public string Id { get { return Config.Id; } }
        public bool Alive { get { var p = proc; return p != null && !SafeExited(p); } }
        public long UptimeS { get { return Alive || Status == "running" || Status == "unhealthy" ? (long)(DateTime.UtcNow - startedAt).TotalSeconds : 0; } }
        public bool IsStatic { get { return Config.Kind == "static"; } }

        static bool SafeExited(Process p) { try { return p.HasExited; } catch (Exception) { return true; } }

        public void Log(string line)
        {
            console.Append(DateTime.Now.ToString("HH:mm:ss") + " " + line.TrimEnd('\r', '\n') + "\n");
        }

        void Event(string level, string msg)
        {
            LastEvent = msg;
            Events.Add(level, Id, "supervisor", msg);
            Log("[lingserve] " + msg);
        }

        public void Start(Engine eng)
        {
            lock (gate)
            {
                if (Alive) return;
                stopRequested = false;
                nextRestart = DateTime.MinValue;
                if (IsStatic)
                {
                    Status = "running"; startedAt = DateTime.UtcNow;
                    Event("info", "serving " + Config.Root + " as static site");
                    return;
                }
                if (Config.Command.Length == 0) { Status = "stopped"; Event("error", "no command configured (set command)"); return; }

                int pid;
                if (Config.Port > 0 && eng.PortOwner(Config.Port, out pid))
                {
                    Status = "external"; Pid = pid;
                    string nm = "pid " + pid;
                    try { nm = Process.GetProcessById(pid).ProcessName + " (pid " + pid + ")"; } catch (Exception) { }
                    ExternalNote = nm;
                    Event("warn", "port " + Config.Port + " already served by " + nm + "; leaving it alone");
                    return;
                }
                if (Config.Frozen) Freeze.RestoreToPin();
                if (Config.Locked) Freeze.VerifyAndHeal(true);
                try { LaunchProcess(); }
                catch (Exception e)
                {
                    Status = "crashed";
                    Event("error", "launch failed: " + e.Message);
                }
            }
        }

        void LaunchProcess()
        {
            string cmd = Config.Command;
            string exe; string args;
            SplitCommand(cmd, out exe, out args);
            string cwd = Config.Cwd;
            string exeFull = exe;
            if (!Path.IsPathRooted(exe))
            {
                string cand = Path.Combine(cwd, exe);
                if (File.Exists(cand)) exeFull = cand;
            }
            var psi = new ProcessStartInfo(exeFull, args)
            {
                WorkingDirectory = cwd,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            string tmp = Path.Combine(Home.Run, Id, "tmp");
            Directory.CreateDirectory(tmp);
            var env = psi.Environment;
            if (Config.Get("sandbox_env", "1") == "1")
            {
                var keep = new Dictionary<string, string>();
                foreach (string k in EnvKeep)
                {
                    string v = Environment.GetEnvironmentVariable(k);
                    if (v != null) keep[k] = v;
                }
                env.Clear();
                foreach (var kv in keep) env[kv.Key] = kv.Value;
            }
            env["TEMP"] = tmp; env["TMP"] = tmp;
            env["LINGSERVE_SITE"] = Id;
            env["LINGSERVE_PORT"] = Config.Port.ToString();
            foreach (var kv in Config.Kv)
                if (kv.Key.StartsWith("env.", StringComparison.OrdinalIgnoreCase)) env[kv.Key.Substring(4)] = kv.Value;
            string dotenv = Path.Combine(Config.Root, ".env");
            if (Config.Get("load_dotenv", "0") == "1" && File.Exists(dotenv))
                foreach (string l in File.ReadAllLines(dotenv))
                {
                    string t = l.Trim();
                    int i = t.IndexOf('=');
                    if (t.Length == 0 || t[0] == '#' || i <= 0) continue;
                    env[t.Substring(0, i).Trim()] = t.Substring(i + 1).Trim().Trim('"');
                }

            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.OutputDataReceived += (s, e) => { if (e.Data != null) Log(e.Data); };
            p.ErrorDataReceived += (s, e) => { if (e.Data != null) Log(e.Data); };
            job = new Job(Config.MemLimitMb, Config.GetInt("max_procs", 0));
            p.Start();
            if (!job.Assign(p)) Events.Warn(Id, "supervisor", "could not attach process to sandbox job object");
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            proc = p;
            Pid = p.Id;
            startedAt = DateTime.UtcNow;
            healthFails = 0;
            lastHealth = DateTime.MinValue;
            Status = "starting";
            lastCpu = 0; lastCpuAt = DateTime.UtcNow;
            Event("info", "started pid " + p.Id + ": " + cmd);
            StartCompanions();
        }

        void StartCompanions()
        {
            foreach (string c in Config.Get("companions").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string exe, args;
                    SplitCommand(c.Trim(), out exe, out args);
                    string full = Path.IsPathRooted(exe) || !File.Exists(Path.Combine(Config.Cwd, exe)) ? exe : Path.Combine(Config.Cwd, exe);
                    var psi = new ProcessStartInfo(full, args) { WorkingDirectory = Config.Cwd, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                    var p = new Process { StartInfo = psi };
                    p.OutputDataReceived += (s, e) => { if (e.Data != null) Log("[companion] " + e.Data); };
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null) Log("[companion] " + e.Data); };
                    p.Start(); job.Assign(p);
                    p.BeginOutputReadLine(); p.BeginErrorReadLine();
                    companions.Add(p);
                    Event("info", "companion started pid " + p.Id + ": " + c.Trim());
                }
                catch (Exception e) { Event("error", "companion failed: " + e.Message); }
            }
        }

        public static void SplitCommand(string cmd, out string exe, out string args)
        {
            cmd = cmd.Trim();
            if (cmd.StartsWith("\""))
            {
                int e = cmd.IndexOf('"', 1);
                exe = cmd.Substring(1, e - 1);
                args = cmd.Substring(e + 1).Trim();
            }
            else
            {
                int s = cmd.IndexOf(' ');
                exe = s < 0 ? cmd : cmd.Substring(0, s);
                args = s < 0 ? "" : cmd.Substring(s + 1).Trim();
            }
        }

        public void Stop()
        {
            lock (gate)
            {
                stopRequested = true;
                if (IsStatic) { Status = "stopped"; Event("info", "stopped"); return; }
                if (Status == "external") { Status = "stopped"; Event("info", "released external port (nothing was running from LingServe)"); return; }
                Process p = proc;
                if (p != null && !SafeExited(p))
                {
                    try { job.Kill(); } catch (Exception) { }
                    try { p.WaitForExit(5000); } catch (Exception) { }
                }
                foreach (var c in companions) { try { if (!c.HasExited) c.Kill(true); } catch (Exception) { } }
                companions.Clear();
                if (job != null) { job.Dispose(); job = null; }
                proc = null; Pid = 0; MemMb = 0; CpuPct = 0;
                if (Status != "stopped") Event("info", "stopped");
                Status = "stopped";
            }
        }

        public void Restart(Engine eng)
        {
            Stop();
            Restarts++;
            Start(eng);
        }

        public void Tick(Engine eng)
        {
            lock (gate)
            {
                if (IsStatic) return;
                if (Status == "external")
                {
                    // Whoever held the port is gone: take the site over.
                    int owner;
                    if (Config.Autostart != "none" && !eng.PortOwner(Config.Port, out owner)) { ExternalNote = ""; Start(eng); }
                    return;
                }
                Process p = proc;
                if (p != null && SafeExited(p) && Status != "stopped")
                {
                    int code = -1;
                    try { code = p.ExitCode; } catch (Exception) { }
                    if (job != null) { try { job.Kill(); } catch (Exception) { } job.Dispose(); job = null; }
                    proc = null; Pid = 0; MemMb = 0; CpuPct = 0;
                    if (stopRequested) { Status = "stopped"; return; }
                    if (YieldPort(eng)) return;
                    Status = "crashed";
                    Event("error", "process exited with code " + code);
                    string pol = Config.RestartPolicy;
                    bool again = pol == "always" || (pol == "on-failure" && code != 0);
                    if (again)
                    {
                        if ((DateTime.UtcNow - lastCrash).TotalMinutes > 10) fastCrashes = 0;
                        lastCrash = DateTime.UtcNow;
                        fastCrashes++;
                        if (fastCrashes > 8) { Event("error", "crash loop, giving up until started manually"); return; }
                        int delay = Math.Min(60, 2 << Math.Min(fastCrashes, 5));
                        nextRestart = DateTime.UtcNow.AddSeconds(delay);
                        Event("warn", "restart in " + delay + "s");
                    }
                    return;
                }
                if (p == null && Status == "crashed" && nextRestart != DateTime.MinValue && DateTime.UtcNow >= nextRestart)
                {
                    nextRestart = DateTime.MinValue;
                    if (YieldPort(eng)) return;
                    Restarts++;
                    try { LaunchProcess(); } catch (Exception e) { Event("error", "restart failed: " + e.Message); }
                    return;
                }
                if (p == null) return;

                try
                {
                    p.Refresh();
                    MemMb = p.WorkingSet64 / (1024 * 1024);
                }
                catch (Exception) { }
                if (job != null)
                {
                    long c = job.CpuTicks();
                    double secs = (DateTime.UtcNow - lastCpuAt).TotalSeconds;
                    if (secs >= 2)
                    {
                        CpuPct = Math.Round((c - lastCpu) / 1e7 / secs * 100 / Environment.ProcessorCount, 1);
                        lastCpu = c; lastCpuAt = DateTime.UtcNow;
                    }
                }
                if ((DateTime.UtcNow - lastHealth).TotalSeconds >= (Status == "starting" ? 1 : 5))
                {
                    lastHealth = DateTime.UtcNow;
                    bool ok = Probe();
                    if (ok)
                    {
                        healthFails = 0;
                        if (Status != "running") { Status = "running"; Event("info", "healthy on port " + Config.Port); }
                    }
                    else if (Status == "starting")
                    {
                        if ((DateTime.UtcNow - startedAt).TotalSeconds > 120) { Status = "unhealthy"; Event("warn", "no answer on port " + Config.Port + " after 120s"); }
                    }
                    else if (++healthFails >= 3 && Status != "unhealthy")
                    {
                        Status = "unhealthy";
                        Event("warn", "health check failing on port " + Config.Port);
                    }
                }
            }
        }

        // Another program bound the port (it may have won a startup race): not a crash.
        bool YieldPort(Engine eng)
        {
            int owner;
            if (Config.Port <= 0 || !eng.PortOwner(Config.Port, out owner)) return false;
            foreach (var c in companions) { try { if (!c.HasExited) c.Kill(true); } catch (Exception) { } }
            companions.Clear();
            Status = "external"; Pid = owner; ExternalNote = "pid " + owner;
            Event("warn", "port " + Config.Port + " already served by pid " + owner + "; leaving it alone");
            return true;
        }

        bool Probe()
        {
            int port = Config.Port;
            if (port <= 0) return true;
            string host = Config.BindHost == "0.0.0.0" || Config.BindHost.Length == 0 ? "127.0.0.1" : Config.BindHost;
            try
            {
                using (var c = new TcpClient())
                {
                    var ar = c.BeginConnect(host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(1500)) return false;
                    c.EndConnect(ar);
                }
            }
            catch (Exception) { return false; }
            string h = Config.Health;
            if (h.StartsWith("/"))
            {
                try
                {
                    var r = http.GetAsync("http://" + host + ":" + port + h).GetAwaiter().GetResult();
                    return (int)r.StatusCode < 500;
                }
                catch (Exception) { return false; }
            }
            return true;
        }

        public void Shutdown()
        {
            Freeze.StopWatching();
            lock (gate)
            {
                stopRequested = true;
                if (job != null) { try { job.Kill(); } catch (Exception) { } job.Dispose(); job = null; }
            }
        }
    }
}
