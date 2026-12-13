using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace LingServe
{
    public static class Home
    {
        public static string Root;
        public static string State, Logs, Cmd, Sites, Vault, Run;

        public static void Init()
        {
            string env = Environment.GetEnvironmentVariable("LINGSERVE_HOME");
            Root = string.IsNullOrWhiteSpace(env)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lingserve")
                : env;
            State = Path.Combine(Root, "state");
            Logs = Path.Combine(Root, "logs");
            Cmd = Path.Combine(Root, "cmd");
            Sites = Path.Combine(Root, "sites");
            Vault = Path.Combine(Root, "vault");
            Run = Path.Combine(Root, "run");
            foreach (string d in new[] { Root, State, Logs, Cmd, Sites, Vault, Run })
                Directory.CreateDirectory(d);
        }

        public static string SiteLogs(string id)
        {
            string d = Path.Combine(Logs, id);
            Directory.CreateDirectory(d);
            return d;
        }
    }

    public static class U
    {
        public static long Now() { return DateTimeOffset.UtcNow.ToUnixTimeSeconds(); }
        public static long NowMs() { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }

        public static string Clean(string s)
        {
            if (s == null) return "";
            return s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }

        public static int ToInt(string s, int def)
        {
            int v;
            return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        public static long ToLong(string s, long def)
        {
            long v;
            return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        public static string Slug(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s.ToLowerInvariant())
            {
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '-') sb.Append(c);
                else if (c == '_' || c == ' ' || c == '[' || c == ']') sb.Append('-');
            }
            string r = sb.ToString().Trim('-', '.');
            while (r.Contains("--")) r = r.Replace("--", "-");
            return r.Length == 0 ? "site" : r;
        }

        public static void WriteAtomic(string path, string text)
        {
            string tmp = path + ".tmp";
            for (int i = 0; i < 4; i++)
            {
                try
                {
                    File.WriteAllText(tmp, text, new UTF8Encoding(false));
                    File.Move(tmp, path, true);
                    return;
                }
                catch (IOException) { Thread.Sleep(20); }
                catch (UnauthorizedAccessException) { Thread.Sleep(20); }
            }
        }

        public static string FmtBytes(long b)
        {
            string[] u = { "B", "KB", "MB", "GB", "TB" };
            double v = b; int i = 0;
            while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            return v.ToString(i == 0 ? "0" : "0.#", CultureInfo.InvariantCulture) + " " + u[i];
        }

        public static string Hex(byte[] b)
        {
            var sb = new StringBuilder(b.Length * 2);
            foreach (byte x in b) sb.Append(x.ToString("x2"));
            return sb.ToString();
        }

        public static bool PathInside(string child, string parent)
        {
            string c = Path.GetFullPath(child).TrimEnd('\\', '/');
            string p = Path.GetFullPath(parent).TrimEnd('\\', '/');
            return c.Equals(p, StringComparison.OrdinalIgnoreCase)
                || c.StartsWith(p + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static class Ini
    {
        public static Dictionary<string, string> Read(string path)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(path)) return d;
            foreach (string line in File.ReadAllLines(path))
            {
                string t = line.Trim();
                if (t.Length == 0 || t[0] == '#' || t[0] == ';') continue;
                int i = t.IndexOf('=');
                if (i <= 0) continue;
                d[t.Substring(0, i).Trim()] = t.Substring(i + 1).Trim();
            }
            return d;
        }

        public static void Write(string path, Dictionary<string, string> d)
        {
            var sb = new StringBuilder();
            foreach (var kv in d) sb.Append(kv.Key).Append('=').Append(U.Clean(kv.Value)).Append('\n');
            U.WriteAtomic(path, sb.ToString());
        }
    }

    public static class Events
    {
        static readonly object gate = new object();
        static string file;
        const long MaxBytes = 5 * 1024 * 1024;

        public static void Init() { file = Path.Combine(Home.Logs, "events.tsv"); }

        public static void Add(string level, string site, string source, string msg)
        {
            string line = U.Now() + "\t" + level + "\t" + (string.IsNullOrEmpty(site) ? "-" : site) + "\t" + source + "\t" + U.Clean(msg) + "\n";
            lock (gate)
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Exists && fi.Length > MaxBytes)
                        File.Move(file, file + ".1", true);
                    File.AppendAllText(file, line, new UTF8Encoding(false));
                }
                catch (IOException) { }
            }
        }

        public static void Info(string site, string source, string msg) { Add("info", site, source, msg); }
        public static void Warn(string site, string source, string msg) { Add("warn", site, source, msg); }
        public static void Error(string site, string source, string msg) { Add("error", site, source, msg); }
    }

    public sealed class RollingLog
    {
        readonly string path;
        readonly long max;
        readonly object gate = new object();
        public RollingLog(string path, long max) { this.path = path; this.max = max; }

        public void Append(string text)
        {
            lock (gate)
            {
                try
                {
                    var fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > max)
                        File.Move(path, path + ".1", true);
                    File.AppendAllText(path, text, new UTF8Encoding(false));
                }
                catch (IOException) { }
            }
        }
    }
}
