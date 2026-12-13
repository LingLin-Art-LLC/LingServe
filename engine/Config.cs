using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace LingServe
{
    public sealed class SiteConfig
    {
        public Dictionary<string, string> Kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public string Get(string k, string def = "")
        {
            string v;
            return Kv.TryGetValue(k, out v) ? v : def;
        }
        public int GetInt(string k, int def) { return U.ToInt(Get(k), def); }
        public void Set(string k, string v) { Kv[k] = U.Clean(v); }

        public string Id { get { return Get("id"); } }
        public string Name { get { return Get("name", Id); } }
        public string Root { get { return Get("root"); } }
        public string Kind { get { return Get("kind", "exe"); } }
        public string Command { get { return Get("command"); } }
        public string Cwd { get { string c = Get("cwd"); return c.Length == 0 ? Root : Path.GetFullPath(Path.Combine(Root, c)); } }
        public int Port { get { return GetInt("port", 0); } }
        public int FrontPort { get { return GetInt("front_port", 0); } }
        public string BindHost { get { return Get("bind", "127.0.0.1"); } }
        public string Loopback { get { return Get("loopback_ip", "127.0.0.1"); } }
        public string Autostart { get { return Get("autostart", "none"); } }
        public string Health { get { return Get("health", ""); } }
        public bool Locked { get { return Get("locked", "0") == "1"; } }
        public bool Frozen { get { return Get("frozen", "0") == "1"; } }
        public bool Sensitive { get { return Get("sensitive", "0") == "1"; } }
        public int MemLimitMb { get { return GetInt("mem_limit_mb", 0); } }
        public string RestartPolicy { get { return Get("restart_policy", "always"); } }
        public string[] Domains
        {
            get { return Get("domain").Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries); }
        }
        public string PrimaryDomain { get { var d = Domains; return d.Length > 0 ? d[0] : ""; } }

        public List<string> DataPaths()
        {
            var r = new List<string>();
            foreach (string p in Get("data_paths").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string t = p.Trim();
                if (t.Length == 0) continue;
                r.Add(Path.IsPathRooted(t) ? Path.GetFullPath(t) : Path.GetFullPath(Path.Combine(Root, t)));
            }
            return r;
        }

        public string[] IgnoreGlobs()
        {
            return (Get("ignore", Detect.DefaultIgnore)).Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
        }

        public string FilePath { get { return Path.Combine(Home.Sites, Id + ".ini"); } }
        public void Save() { Ini.Write(FilePath, Kv); }

        public static SiteConfig Load(string path)
        {
            var c = new SiteConfig();
            c.Kv = Ini.Read(path);
            return c;
        }
    }

    public static class Glob
    {
        static readonly Dictionary<string, Regex> cache = new Dictionary<string, Regex>();

        public static bool Match(string pattern, string text)
        {
            Regex r;
            lock (cache)
            {
                if (!cache.TryGetValue(pattern, out r))
                {
                    r = new Regex("^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$",
                        RegexOptions.IgnoreCase | RegexOptions.Compiled);
                    cache[pattern] = r;
                }
            }
            return r.IsMatch(text);
        }

        public static bool Ignored(string[] globs, string relPath)
        {
            string p = relPath.Replace('\\', '/');
            string name = p.Substring(p.LastIndexOf('/') + 1);
            string[] parts = p.Split('/');
            foreach (string g in globs)
            {
                if (g.EndsWith("/"))
                {
                    string dir = g.TrimEnd('/');
                    for (int i = 0; i < parts.Length - 1; i++)
                        if (Match(dir, parts[i])) return true;
                }
                else if (Match(g, name)) return true;
            }
            return false;
        }
    }

    public static class Detect
    {
        public const string DefaultIgnore =
            "logs/;log/;run/;tmp/;temp/;cache/;.venv/;venv/;node_modules/;__pycache__/;.git/;.claude/;target/;dist/;.ling-build/;mail_outbox/;weights/;*.log;*.log.*;*.pid;*.lock;*.tmp;*.gguf;*.pyc;*.bak*;Thumbs.db";

        static readonly string[] DataDirNames =
            { "data", "storage", "uploads", "instance", "db", "keys", "inbox", "media", "users", "avatars", "downloads", "blockchain_data", "mempool_data", "backups", "custody", "exports" };
        static readonly string[] DataFileGlobs =
            { "*.db", "*.db-wal", "*.db-shm", "*.sqlite", "*.sqlite3", ".env", "*.seed", "*.key", "*.pem" };

        static string FindServeEntry(string folder, out int litPort)
        {
            litPort = 0;
            var skip = new Regex(@"\\(dist|bin|data|\.ling-build|node_modules|\.git|static|run|tools)(\\|$)", RegexOptions.IgnoreCase);
            var q = new Queue<KeyValuePair<string, int>>();
            q.Enqueue(new KeyValuePair<string, int>(folder, 0));
            while (q.Count > 0)
            {
                var cur = q.Dequeue();
                try
                {
                    foreach (string f in Directory.GetFiles(cur.Key))
                    {
                        string ext = Path.GetExtension(f);
                        if (!(ext.Equals(".ling", StringComparison.OrdinalIgnoreCase) || ext.Length == 2)) continue;
                        FileInfo fi = new FileInfo(f);
                        if (fi.Length > 2_000_000) continue;
                        var m = Regex.Match(File.ReadAllText(f), @"http_serve\(\s*(?:""[^""]*""\s*,\s*(\d{2,5})|[^)]*)\)");
                        if (!m.Success) continue;
                        if (m.Groups[1].Success) litPort = int.Parse(m.Groups[1].Value);
                        return f.Substring(folder.Length + 1);
                    }
                    if (cur.Value < 3)
                        foreach (string d in Directory.GetDirectories(cur.Key))
                            if (!skip.IsMatch(d + "\\")) q.Enqueue(new KeyValuePair<string, int>(d, cur.Value + 1));
                }
                catch (Exception) { }
            }
            return "";
        }

        public static SiteConfig FromFolder(string folder, Func<int, bool> portTaken)
        {
            folder = Path.GetFullPath(folder).TrimEnd('\\', '/');
            var c = new SiteConfig();
            string name = Path.GetFileName(folder);
            string id = U.Slug(name);
            c.Set("id", id);
            c.Set("name", name);
            c.Set("root", folder);
            c.Set("autostart", "none");
            c.Set("restart_policy", "always");
            c.Set("sandbox_env", "1");

            string[] names = Directory.GetFileSystemEntries(folder).Select(p => Path.GetFileName(p)).ToArray();
            bool Has(string n) { return names.Any(x => x.Equals(n, StringComparison.OrdinalIgnoreCase)); }

            string domain = Regex.IsMatch(name, @"^[a-z0-9-]+(\.[a-z0-9-]+)+(\[.*\])?$", RegexOptions.IgnoreCase)
                ? Regex.Replace(name, @"\[.*\]$", "") : "";
            if (domain.Length > 0) c.Set("domain", domain.ToLowerInvariant());

            int port = 0;
            string dataRoot = "";
            string script = "";
            string scriptExe = "";
            foreach (string f in new[] { "run.bat", "start.bat", "run_app.bat", "run_server.bat", "start_" + name + ".bat" })
            {
                string p = Path.Combine(folder, f);
                if (!File.Exists(p)) continue;
                string txt = File.ReadAllText(p);
                // Last --port wins (earlier ones often start helper services); resolve %VAR% defaults.
                var ms = Regex.Matches(txt, @"--port\s+(\d{2,5}|%[A-Za-z_]+%)");
                if (ms.Count > 0 && port == 0)
                {
                    string pv = ms[ms.Count - 1].Groups[1].Value;
                    if (pv.StartsWith("%"))
                    {
                        var dv = Regex.Match(txt, @"set\s+""?" + Regex.Escape(pv.Trim('%')) + @"=(\d{2,5})", RegexOptions.IgnoreCase);
                        if (dv.Success) port = int.Parse(dv.Groups[1].Value);
                    }
                    else port = int.Parse(pv);
                }
                var d = Regex.Match(txt, @"--data-root\s+""?([^\s""]+)");
                if (d.Success && dataRoot.Length == 0) dataRoot = d.Groups[1].Value.Replace('/', '\\');
                if (script.Length == 0) script = f;
                var ex = Regex.Match(txt, @"(ling[\w\-]*\.exe)", RegexOptions.IgnoreCase);
                if (ex.Success && scriptExe.Length == 0) scriptExe = ex.Groups[1].Value;
            }

            if (port == 0)
            {
                var more = new List<string>();
                foreach (string sub in new[] { "", "daemon", "scripts", "deploy" })
                {
                    string sd = Path.Combine(folder, sub);
                    if (Directory.Exists(sd)) more.AddRange(Directory.GetFiles(sd, "*.ps1").Take(12));
                }
                foreach (string f in more)
                {
                    var pm2 = Regex.Match(File.ReadAllText(f), @"(?:--port|-Port)\s+""?(\d{3,5})", RegexOptions.IgnoreCase);
                    if (pm2.Success) { port = int.Parse(pm2.Groups[1].Value); break; }
                    var pm3 = Regex.Match(File.ReadAllText(f), @"^\s*\$port\s*=\s*(\d{3,5})", RegexOptions.IgnoreCase | RegexOptions.Multiline);
                    if (pm3.Success) { port = int.Parse(pm3.Groups[1].Value); break; }
                }
            }
            string tomlEntry = "";
            foreach (string tn in new[] { "Ling.toml" })
            {
                string tp = Path.Combine(folder, tn);
                if (!File.Exists(tp)) continue;
                var em = Regex.Match(File.ReadAllText(tp), @"^\s*entry\s*=\s*""([^""]+)""", RegexOptions.Multiline);
                if (em.Success && File.Exists(Path.Combine(folder, em.Groups[1].Value.Replace('/', '\\')))) tomlEntry = em.Groups[1].Value.Replace('/', '\\');
            }
            string binExe = "";
            string[] srcs = { "site.ling", "app.ling", "main.ling" };
            foreach (string sf in srcs)
            {
                string sp = Path.Combine(folder, sf);
                if (port != 0 || !File.Exists(sp)) continue;
                var pm = Regex.Match(File.ReadAllText(sp), "cli_arg\\(\"port\"\\s*,\\s*\"(\\d{2,5})\"");
                if (pm.Success) port = int.Parse(pm.Groups[1].Value);
            }
            string binDir = Path.Combine(folder, "bin");
            if (Directory.Exists(binDir))
            {
                if (scriptExe.Length > 0 && File.Exists(Path.Combine(binDir, scriptExe))) binExe = scriptExe;
                else
                {
                    var exes = Directory.GetFiles(binDir, "ling*.exe");
                    string[] pref = { "ling.exe", "ling-web.exe" };
                    string pick = pref.FirstOrDefault(x => File.Exists(Path.Combine(binDir, x)));
                    if (pick != null) binExe = pick; else if (exes.Length > 0) binExe = Path.GetFileName(exes[0]);
                }
            }

            bool lingToml = Has("Ling.toml") || Has("ลิงฟู.toml") || Has("灵符.toml");
            string entry = tomlEntry.Length > 0 ? tomlEntry : Has("app.ling") ? "app.ling" : Has("main.ling") ? "main.ling" : Has("site.ling") ? "site.ling" : "";

            // Fallback: find the file that calls http_serve("host", N) (any depth <= 3, any 1-char or .ling extension).
            bool portFixed = false;
            if (entry.Length == 0 || tomlEntry.Length == 0 && !Has("app.ling") && !Has("main.ling") && !Has("site.ling"))
            {
                string found = FindServeEntry(folder, out int litPort);
                if (found.Length > 0) { entry = found; if (litPort > 0) { port = litPort; portFixed = true; } }
            }
            else if (port == 0)
            {
                string ep = Path.Combine(folder, entry);
                if (File.Exists(ep))
                {
                    var hm = Regex.Match(File.ReadAllText(ep), @"http_serve\(\s*""[^""]*""\s*,\s*(\d{2,5})\s*\)");
                    if (hm.Success) { port = int.Parse(hm.Groups[1].Value); portFixed = true; }
                }
            }

            var data = new List<string>();
            if (entry.Length > 0 && (entry == "site.ling" || (!Has("app.py") && !Has("run.py"))))
            {
                c.Set("kind", "ling");
                if (port == 0) port = FreePort(portTaken, 8600);
                string exe = binExe.Length > 0 ? "bin\\" + binExe : "ling";
                string args = portFixed ? "run --interp " + Quote(entry)
                            : entry == "site.ling" ? "run " + entry + " --host 0.0.0.0 --port " + port : "run --interp " + entry + " --listen 0.0.0.0 --port " + port;
                if (dataRoot.Length > 0) args += " --data-root " + dataRoot;
                c.Set("command", Quote(exe) + " " + args);
                c.Set("bind", "127.0.0.1");
                c.Set("health", "/");
            }
            else if (Has("app.py") || Has("run.py") || Has("serve.py") || Has("server.py"))
            {
                c.Set("kind", "python");
                string py = File.Exists(Path.Combine(folder, ".venv", "Scripts", "python.exe")) ? ".venv\\Scripts\\python.exe"
                          : File.Exists(Path.Combine(folder, "venv", "Scripts", "python.exe")) ? "venv\\Scripts\\python.exe" : "python";
                string main = Has("run.py") ? "run.py" : Has("serve.py") ? "serve.py" : Has("server.py") ? "server.py" : "app.py";
                if (port == 0) port = FreePort(portTaken, 8600);
                c.Set("command", Quote(py) + " " + main);
                c.Set("env.PORT", port.ToString());
                c.Set("env.HOST", "0.0.0.0");
                c.Set("health", "/");
            }
            else if (Has("index.html"))
            {
                c.Set("kind", "static");
                c.Set("command", "");
                if (port == 0) port = FreePort(portTaken, 8600);
                c.Set("health", "/");
            }
            else if (script.Length > 0)
            {
                c.Set("kind", "bat");
                c.Set("command", "cmd /c " + script);
                if (port == 0) port = FreePort(portTaken, 8600);
            }
            else
            {
                c.Set("kind", "exe");
                c.Set("command", "");
                if (port == 0) port = FreePort(portTaken, 8600);
            }
            c.Set("port", port.ToString());

            foreach (string n in DataDirNames)
                if (Directory.Exists(Path.Combine(folder, n))) data.Add(n);
            foreach (string g in DataFileGlobs)
                foreach (string f in Directory.GetFiles(folder, g))
                    data.Add(Path.GetFileName(f));
            if (dataRoot.Length > 0 && Directory.Exists(dataRoot)) data.Add(dataRoot);
            c.Set("data_paths", string.Join(";", data.Distinct(StringComparer.OrdinalIgnoreCase)));
            if (data.Any(d => d.Equals(".env", StringComparison.OrdinalIgnoreCase) || d.Equals("keys", StringComparison.OrdinalIgnoreCase) || d.EndsWith(".seed") || d.EndsWith(".key") || d.EndsWith(".pem")))
                c.Set("sensitive", "1");

            string outbox = Path.Combine(folder, "mail_outbox");
            if (Directory.Exists(outbox)) c.Set("mail_outbox", "mail_outbox");
            else if (dataRoot.Length > 0 && Directory.Exists(Path.Combine(dataRoot, "mail_outbox")))
                c.Set("mail_outbox", Path.Combine(dataRoot, "mail_outbox"));
            return c;
        }

        static string Quote(string s) { return s.Contains(' ') ? "\"" + s + "\"" : s; }

        public static int FreePort(Func<int, bool> taken, int start)
        {
            int p = start;
            while (taken(p) && p < 65000) p++;
            return p;
        }
    }
}
