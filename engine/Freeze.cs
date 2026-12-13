using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace LingServe
{
    public sealed class Entry
    {
        public string Key;
        public long Size, Mtime;
        public string[] Chunks = new string[0];
    }

    public sealed class Manifest
    {
        public string Id, Parent = "", Kind = "data", Summary = "";
        public long Epoch;
        public Dictionary<string, Entry> Files = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        public string Serialize()
        {
            var sb = new StringBuilder();
            sb.Append("#id\t").Append(Id).Append('\n');
            sb.Append("#epoch\t").Append(Epoch).Append('\n');
            sb.Append("#kind\t").Append(Kind).Append('\n');
            sb.Append("#parent\t").Append(Parent).Append('\n');
            sb.Append("#summary\t").Append(U.Clean(Summary)).Append('\n');
            foreach (Entry e in Files.Values)
                sb.Append(e.Key).Append('\t').Append(e.Size).Append('\t').Append(e.Mtime).Append('\t').Append(string.Join(",", e.Chunks)).Append('\n');
            return sb.ToString();
        }

        public static Manifest Parse(string text)
        {
            var m = new Manifest();
            foreach (string line in text.Split('\n'))
            {
                if (line.Length == 0) continue;
                string[] f = line.Split('\t');
                if (line[0] == '#')
                {
                    string v = f.Length > 1 ? f[1] : "";
                    switch (f[0])
                    {
                        case "#id": m.Id = v; break;
                        case "#epoch": m.Epoch = U.ToLong(v, 0); break;
                        case "#kind": m.Kind = v; break;
                        case "#parent": m.Parent = v; break;
                        case "#summary": m.Summary = v; break;
                    }
                    continue;
                }
                if (f.Length < 4) continue;
                m.Files[f[0]] = new Entry { Key = f[0], Size = U.ToLong(f[1], 0), Mtime = U.ToLong(f[2], 0), Chunks = f[3].Length == 0 ? new string[0] : f[3].Split(',') };
            }
            return m;
        }
    }

    public sealed class Freeze
    {
        readonly SiteRuntime site;
        readonly object io = new object();
        Vault vault;
        readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
        readonly HashSet<string> dirtyPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly object dirtyGate = new object();
        DateTime lastEvent = DateTime.MinValue, firstDirty = DateTime.MinValue, lastCommit = DateTime.MinValue;
        readonly List<string[]> index = new List<string[]>();
        public int DriftFiles;
        public long StampEpoch;
        public int StampFiles;
        public long VaultBytes;
        DateTime lastVaultSize = DateTime.MinValue;
        bool timelineDisabled;
        volatile bool busy;
        public string Busy = "";

        public Freeze(SiteRuntime s) { site = s; }

        SiteConfig Cfg { get { return site.Config; } }
        string Id { get { return site.Id; } }

        Vault V
        {
            get
            {
                if (vault == null) vault = new Vault(Id);
                return vault;
            }
        }

        string HeadFile { get { return Path.Combine(V.Dir, "head.txt"); } }
        string StampFile { get { return Path.Combine(V.Dir, "stamp.txt"); } }
        string PinFile { get { return Path.Combine(V.Dir, "pin.txt"); } }
        string IndexFile { get { return Path.Combine(V.Dir, "index.tsv"); } }

        static string ReadId(string f) { try { return File.Exists(f) ? File.ReadAllText(f).Trim() : ""; } catch (Exception) { return ""; } }

        public void Init()
        {
            try
            {
                LoadIndex();
                string st = ReadId(StampFile);
                if (st.Length > 0)
                {
                    var m = LoadManifest(st);
                    if (m != null) { StampEpoch = m.Epoch; StampFiles = m.Files.Count; }
                }
                StartWatching();
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        if (ReadId(HeadFile).Length == 0 && DataRoots().Count > 0 && Cfg.Get("timeline", "1") == "1") CommitData("baseline", true);
                    }
                    catch (Exception e) { Events.Error(Id, "freeze", "baseline failed: " + e.Message); }
                });
            }
            catch (Exception e) { Events.Error(Id, "freeze", "vault init failed: " + e.Message); }
        }

        List<string> DataRoots() { return Cfg.DataPaths().Where(p => File.Exists(p) || Directory.Exists(p)).ToList(); }

        void LoadIndex()
        {
            lock (index)
            {
                index.Clear();
                if (File.Exists(IndexFile))
                    foreach (string l in File.ReadAllLines(IndexFile)) { var f = l.Split('\t'); if (f.Length >= 6) index.Add(f); }
            }
            WriteTimeline();
        }

        void AppendIndex(Manifest m, int changed, long added)
        {
            string summary = Cfg.Sensitive ? changed + " file(s)" : m.Summary;
            var row = new[] { m.Id, m.Epoch.ToString(), m.Kind, changed.ToString(), added.ToString(), U.Clean(summary) };
            lock (index)
            {
                index.Add(row);
                File.AppendAllText(IndexFile, string.Join("\t", row) + "\n");
            }
            WriteTimeline();
        }

        public void WriteTimeline()
        {
            var sb = new StringBuilder();
            lock (index) foreach (var r in index.Skip(Math.Max(0, index.Count - 400))) sb.Append(string.Join("\t", r)).Append('\n');
            U.WriteAtomic(Path.Combine(Home.State, "timeline_" + Id + ".tsv"), sb.ToString());
        }

        Manifest LoadManifest(string id)
        {
            string p = Path.Combine(V.Commits, id + ".cm");
            if (!File.Exists(p)) return null;
            return Manifest.Parse(V.ReadSealedText(p));
        }

        string NewId()
        {
            return DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + RandomNumberGenerator.GetInt32(0x100, 0xfff).ToString("x");
        }

        IEnumerable<KeyValuePair<string, string>> Walk(bool app)
        {
            string[] ignore = Cfg.IgnoreGlobs();
            long maxBytes = (long)Cfg.GetInt("max_file_mb", 512) * 1024 * 1024;
            if (app)
            {
                var data = Cfg.DataPaths();
                foreach (var kv in WalkDir(Cfg.Root, "a/", ignore, data, maxBytes)) yield return kv;
            }
            else
            {
                var roots = Cfg.DataPaths();
                for (int i = 0; i < roots.Count; i++)
                {
                    string r = roots[i];
                    if (File.Exists(r))
                    {
                        if (!Glob.Ignored(ignore, Path.GetFileName(r)) && Ok(r, maxBytes)) yield return new KeyValuePair<string, string>("d" + i + ":", r);
                    }
                    else if (Directory.Exists(r))
                        foreach (var kv in WalkDir(r, "d" + i + ":", ignore, null, maxBytes)) yield return kv;
                }
            }
        }

        static bool Ok(string path, long maxBytes)
        {
            try { return new FileInfo(path).Length <= maxBytes; } catch (Exception) { return false; }
        }

        IEnumerable<KeyValuePair<string, string>> WalkDir(string root, string prefix, string[] ignore, List<string> skipRoots, long maxBytes)
        {
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                string d = stack.Pop();
                string[] files, dirs;
                try { files = Directory.GetFiles(d); dirs = Directory.GetDirectories(d); }
                catch (Exception) { continue; }
                foreach (string sub in dirs)
                {
                    string rel = sub.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/') + "/";
                    if (Glob.Ignored(ignore, rel + "x")) continue;
                    if (skipRoots != null && skipRoots.Any(s => U.PathInside(sub, s))) continue;
                    try { if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue; } catch (Exception) { continue; }
                    stack.Push(sub);
                }
                foreach (string f in files)
                {
                    string rel = f.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/');
                    if (Glob.Ignored(ignore, rel)) continue;
                    if (skipRoots != null && skipRoots.Any(s => U.PathInside(f, s))) continue;
                    if (!Ok(f, maxBytes)) continue;
                    yield return new KeyValuePair<string, string>(prefix + rel, f);
                }
            }
        }

        string PathOf(string key)
        {
            if (key.StartsWith("a/")) return Path.Combine(Cfg.Root, key.Substring(2).Replace('/', '\\'));
            int c = key.IndexOf(':');
            int idx = int.Parse(key.Substring(1, c - 1));
            var roots = Cfg.DataPaths();
            string rel = key.Substring(c + 1);
            return rel.Length == 0 ? roots[idx] : Path.Combine(roots[idx], rel.Replace('/', '\\'));
        }

        Entry Capture(string key, string path, Dictionary<string, Entry> prev, ref long added)
        {
            FileInfo fi = new FileInfo(path);
            long mt = fi.LastWriteTimeUtc.Ticks;
            Entry old;
            if (prev != null && prev.TryGetValue(key, out old) && old.Size == fi.Length && old.Mtime == mt && old.Chunks.All(c => V.HasChunk(c))) return old;
            var list = new List<string>();
            byte[] buf = new byte[Vault.ChunkSize];
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        int n;
                        while ((n = ReadFull(fs, buf)) > 0)
                        {
                            string cid = V.ChunkId(buf, n);
                            added += V.PutChunk(cid, buf, n);
                            list.Add(cid);
                        }
                    }
                    break;
                }
                catch (IOException) when (attempt < 2) { list.Clear(); Thread.Sleep(150); }
            }
            return new Entry { Key = key, Size = fi.Length, Mtime = mt, Chunks = list.ToArray() };
        }

        static int ReadFull(Stream s, byte[] b)
        {
            int t = 0;
            while (t < b.Length) { int n = s.Read(b, t, b.Length - t); if (n <= 0) break; t += n; }
            return t;
        }

        Manifest Build(bool app, string kind, Manifest parent, out long added, out List<string> changed)
        {
            added = 0;
            changed = new List<string>();
            var m = new Manifest { Id = NewId(), Epoch = U.Now(), Kind = kind, Parent = parent != null ? parent.Id : "" };
            var prev = parent != null ? parent.Files : null;
            foreach (var kv in Walk(app))
            {
                try
                {
                    Entry e = Capture(kv.Key, kv.Value, prev, ref added);
                    m.Files[kv.Key] = e;
                    Entry o;
                    if (prev == null || !prev.TryGetValue(kv.Key, out o)) changed.Add("+" + ShortName(kv.Key));
                    else if (!SameChunks(o, e)) changed.Add("~" + ShortName(kv.Key));
                }
                catch (Exception ex) { Events.Warn(Id, "freeze", "skipped " + ShortName(kv.Key) + ": " + ex.Message); }
            }
            if (prev != null)
                foreach (string k in prev.Keys) if (!m.Files.ContainsKey(k)) changed.Add("-" + ShortName(k));
            m.Summary = string.Join(" ", changed.Take(3)) + (changed.Count > 3 ? " +" + (changed.Count - 3) + " more" : "");
            return m;
        }

        static bool SameChunks(Entry a, Entry b)
        {
            if (a.Size != b.Size || a.Chunks.Length != b.Chunks.Length) return false;
            for (int i = 0; i < a.Chunks.Length; i++) if (a.Chunks[i] != b.Chunks[i]) return false;
            return true;
        }

        static string ShortName(string key)
        {
            int i = key.LastIndexOf('/');
            string n = i >= 0 ? key.Substring(i + 1) : key;
            if (n.Length == 0) { int c = key.IndexOf(':'); n = key.Substring(0, c + 1); }
            return n;
        }

        public bool CommitData(string reason, bool force)
        {
            lock (io)
            {
                if (timelineDisabled) return false;
                if (DataRoots().Count == 0) return false;
                busy = true; Busy = "commit";
                try
                {
                    string headId = ReadId(HeadFile);
                    if (headId.Length == 0)
                    {
                        long total = 0;
                        foreach (var kv in Walk(false)) { try { total += new FileInfo(kv.Value).Length; } catch (Exception) { } }
                        long limit = (long)Cfg.GetInt("max_vault_gb", 4) * 1024 * 1024 * 1024;
                        if (total > limit)
                        {
                            timelineDisabled = true;
                            Events.Warn(Id, "freeze", "timeline off: data is " + U.FmtBytes(total) + ", over max_vault_gb. Exclude paths or raise the limit.");
                            return false;
                        }
                    }
                    Manifest parent = headId.Length > 0 ? LoadManifest(headId) : null;
                    long added; List<string> changed;
                    Manifest m = Build(false, "data", parent, out added, out changed);
                    if (parent != null && changed.Count == 0) return false;
                    if (parent == null) m.Summary = "baseline " + m.Files.Count + " files";
                    else if (reason == "pre-restore") m.Summary = "before restore: " + m.Summary;
                    V.WriteSealedText(Path.Combine(V.Commits, m.Id + ".cm"), m.Serialize());
                    File.WriteAllText(HeadFile, m.Id);
                    lastCommit = DateTime.UtcNow;
                    AppendIndex(m, parent == null ? m.Files.Count : changed.Count, added);
                    Events.Info(Id, "freeze", "commit " + m.Id + " (" + (Cfg.Sensitive ? changed.Count + " files" : m.Summary) + ", +" + U.FmtBytes(added) + ")");
                    return true;
                }
                finally { busy = false; Busy = ""; }
            }
        }

        void StartWatching()
        {
            StopWatching();
            foreach (string r in DataRoots())
            {
                try
                {
                    bool isDir = Directory.Exists(r);
                    var w = new FileSystemWatcher(isDir ? r : Path.GetDirectoryName(r));
                    if (isDir) w.IncludeSubdirectories = true; else w.Filter = Path.GetFileName(r);
                    w.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size;
                    w.InternalBufferSize = 64 * 1024;
                    string root = r;
                    FileSystemEventHandler h = (s, e) => OnChange(root, isDir, e.FullPath);
                    w.Changed += h; w.Created += h; w.Deleted += h;
                    w.Renamed += (s, e) => OnChange(root, isDir, e.FullPath);
                    w.Error += (s, e) => MarkDirty("*overflow*");
                    w.EnableRaisingEvents = true;
                    watchers.Add(w);
                }
                catch (Exception e) { Events.Warn(Id, "freeze", "cannot watch " + r + ": " + e.Message); }
            }
        }

        void MarkDirty(string p)
        {
            lock (dirtyGate)
            {
                dirtyPaths.Add(p);
                lastEvent = DateTime.UtcNow;
                if (firstDirty == DateTime.MinValue) firstDirty = DateTime.UtcNow;
            }
        }

        public void StopWatching()
        {
            foreach (var w in watchers) { try { w.EnableRaisingEvents = false; w.Dispose(); } catch (Exception) { } }
            watchers.Clear();
        }

        public void Reconfigure() { StartWatching(); }

        void OnChange(string root, bool isDir, string full)
        {
            string rel = isDir ? full.Substring(Math.Min(full.Length, root.Length)).TrimStart('\\', '/').Replace('\\', '/') : Path.GetFileName(full);
            if (rel.Length > 0 && Glob.Ignored(Cfg.IgnoreGlobs(), rel)) return;
            MarkDirty(full);
        }

        public void Tick()
        {
            bool go = false;
            lock (dirtyGate)
            {
                if (dirtyPaths.Count > 0)
                {
                    var now = DateTime.UtcNow;
                    if ((now - lastEvent).TotalSeconds >= 2 || (now - firstDirty).TotalSeconds >= 60)
                        if ((now - lastCommit).TotalSeconds >= Cfg.GetInt("commit_min_s", 10)) { go = true; dirtyPaths.Clear(); firstDirty = DateTime.MinValue; }
                }
            }
            if (go && !busy) ThreadPool.QueueUserWorkItem(_ => { try { CommitData("data", false); } catch (Exception e) { Events.Error(Id, "freeze", "commit failed: " + e.Message); } });
            if ((DateTime.UtcNow - lastVaultSize).TotalSeconds > 60 && !busy)
            {
                lastVaultSize = DateTime.UtcNow;
                ThreadPool.QueueUserWorkItem(_ => { try { VaultBytes = V.TotalBytes(); } catch (Exception) { } });
            }
        }

        public void Stamp()
        {
            lock (io)
            {
                busy = true; Busy = "stamp";
                try
                {
                    string prevId = ReadId(StampFile);
                    Manifest prev = prevId.Length > 0 ? LoadManifest(prevId) : null;
                    long added; List<string> changed;
                    Manifest m = Build(true, "stamp", prev, out added, out changed);
                    m.Summary = "stamp " + m.Files.Count + " app files" + (prev != null ? ", " + changed.Count + " changed" : "");
                    V.WriteSealedText(Path.Combine(V.Commits, m.Id + ".cm"), m.Serialize());
                    File.WriteAllText(StampFile, m.Id);
                    StampEpoch = m.Epoch; StampFiles = m.Files.Count; DriftFiles = 0;
                    WriteDrift(new List<string[]>());
                    AppendIndex(m, m.Files.Count, added);
                    Events.Info(Id, "freeze", "stamped " + m.Files.Count + " app files (" + U.FmtBytes(added) + " new in vault)");
                }
                finally { busy = false; Busy = ""; }
            }
        }

        List<string[]> FindDrift(Manifest stamp)
        {
            var drift = new List<string[]>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in Walk(true))
            {
                seen.Add(kv.Key);
                Entry e;
                if (!stamp.Files.TryGetValue(kv.Key, out e)) { drift.Add(new[] { "added", kv.Key }); continue; }
                var fi = new FileInfo(kv.Value);
                if (fi.Length == e.Size && fi.LastWriteTimeUtc.Ticks == e.Mtime) continue;
                try
                {
                    var ids = new List<string>();
                    byte[] buf = new byte[Vault.ChunkSize];
                    using (var fs = new FileStream(kv.Value, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        int n;
                        while ((n = ReadFull(fs, buf)) > 0) ids.Add(V.ChunkId(buf, n));
                    }
                    if (!ids.SequenceEqual(e.Chunks)) drift.Add(new[] { "modified", kv.Key });
                }
                catch (Exception) { drift.Add(new[] { "unreadable", kv.Key }); }
            }
            foreach (string k in stamp.Files.Keys) if (!seen.Contains(k)) drift.Add(new[] { "missing", k });
            return drift;
        }

        void WriteDrift(List<string[]> drift)
        {
            var sb = new StringBuilder();
            foreach (var d in drift.Take(500)) sb.Append(d[0]).Append('\t').Append(Cfg.Sensitive ? "(hidden)" : d[1].Substring(2)).Append('\n');
            U.WriteAtomic(Path.Combine(Home.State, "drift_" + Id + ".tsv"), sb.ToString());
        }

        public int Verify()
        {
            lock (io)
            {
                string sid = ReadId(StampFile);
                if (sid.Length == 0) { Events.Warn(Id, "freeze", "no stamp yet; run stamp first"); return -1; }
                busy = true; Busy = "verify";
                try
                {
                    Manifest st = LoadManifest(sid);
                    var drift = FindDrift(st);
                    DriftFiles = drift.Count;
                    WriteDrift(drift);
                    if (drift.Count == 0) Events.Info(Id, "freeze", "verified: app matches stamp (" + st.Files.Count + " files)");
                    else Events.Warn(Id, "freeze", "drift: " + drift.Count + " file(s) differ from stamp: " + string.Join(", ", drift.Take(4).Select(d => d[0] + " " + ShortName(d[1]))));
                    return drift.Count;
                }
                finally { busy = false; Busy = ""; }
            }
        }

        public int VerifyAndHeal(bool quiet)
        {
            string sid = ReadId(StampFile);
            if (sid.Length == 0) return 0;
            lock (io)
            {
                Manifest st = LoadManifest(sid);
                var drift = FindDrift(st);
                DriftFiles = drift.Count;
                if (drift.Count > 0) Heal(st, drift);
                return drift.Count;
            }
        }

        public int Heal()
        {
            lock (io)
            {
                string sid = ReadId(StampFile);
                if (sid.Length == 0) { Events.Warn(Id, "freeze", "no stamp yet; run stamp first"); return -1; }
                busy = true; Busy = "heal";
                try
                {
                    Manifest st = LoadManifest(sid);
                    var drift = FindDrift(st);
                    if (drift.Count == 0) { Events.Info(Id, "freeze", "nothing to heal: app matches stamp"); return 0; }
                    Heal(st, drift);
                    return drift.Count;
                }
                finally { busy = false; Busy = ""; }
            }
        }

        void Heal(Manifest st, List<string[]> drift)
        {
            string quarantine = Path.Combine(V.Dir, "quarantine", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
            int fixedN = 0, moved = 0;
            foreach (var d in drift)
            {
                try
                {
                    string path = PathOf(d[1]);
                    if (d[0] == "added")
                    {
                        string dest = Path.Combine(quarantine, d[1].Substring(2).Replace('/', '\\'));
                        Directory.CreateDirectory(Path.GetDirectoryName(dest));
                        File.Move(path, dest, true);
                        moved++;
                    }
                    else { WriteEntry(st.Files[d[1]], path); fixedN++; }
                }
                catch (Exception e) { Events.Warn(Id, "freeze", "heal skipped " + ShortName(d[1]) + ": " + e.Message); }
            }
            DriftFiles = 0;
            WriteDrift(new List<string[]>());
            string msg = "healed " + fixedN + " file(s) from stamp" + (moved > 0 ? ", quarantined " + moved + " unknown file(s)" : "");
            Events.Warn(Id, "freeze", msg);
            var hm = new Manifest { Id = NewId(), Epoch = U.Now(), Kind = "heal", Summary = msg };
            AppendIndex(hm, fixedN + moved, 0);
        }

        void WriteEntry(Entry e, string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tmp = path + ".lsrestore";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                foreach (string c in e.Chunks) { byte[] b = V.GetChunk(c); fs.Write(b, 0, b.Length); }
            try { File.SetLastWriteTimeUtc(tmp, new DateTime(e.Mtime, DateTimeKind.Utc)); } catch (Exception) { }
            if (File.Exists(path)) { try { File.SetAttributes(path, FileAttributes.Normal); } catch (Exception) { } }
            File.Move(tmp, path, true);
        }

        public bool RestoreData(string commitId, bool safety)
        {
            lock (io)
            {
                busy = true; Busy = "restore";
                try
                {
                    Manifest target = LoadManifest(commitId);
                    if (target == null || target.Kind != "data") { Events.Error(Id, "freeze", "no such data commit: " + commitId); return false; }
                    if (safety) CommitData("pre-restore", true);
                    string quarantine = Path.Combine(V.Dir, "quarantine", "restore-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
                    int wrote = 0, removed = 0;
                    var now = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in Walk(false)) now[kv.Key] = kv.Value;
                    foreach (Entry e in target.Files.Values)
                    {
                        string path = PathOf(e.Key);
                        bool same = false;
                        if (now.ContainsKey(e.Key))
                        {
                            var fi = new FileInfo(path);
                            same = fi.Length == e.Size && fi.LastWriteTimeUtc.Ticks == e.Mtime;
                        }
                        if (!same) { WriteEntry(e, path); wrote++; }
                    }
                    foreach (var kv in now)
                        if (!target.Files.ContainsKey(kv.Key))
                        {
                            string dest = Path.Combine(quarantine, kv.Key.Replace(':', '_').Replace('/', '\\'));
                            Directory.CreateDirectory(Path.GetDirectoryName(dest));
                            try { File.Move(kv.Value, dest, true); removed++; } catch (Exception) { }
                        }
                    File.WriteAllText(HeadFile, commitId);
                    lastCommit = DateTime.UtcNow;
                    lock (dirtyGate) { dirtyPaths.Clear(); firstDirty = DateTime.MinValue; }
                    var rm = new Manifest { Id = NewId(), Epoch = U.Now(), Kind = "restore", Summary = "data restored to " + commitId };
                    AppendIndex(rm, wrote + removed, 0);
                    Events.Info(Id, "freeze", "restored data to " + commitId + ": " + wrote + " written, " + removed + " moved to quarantine");
                    return true;
                }
                catch (Exception e) { Events.Error(Id, "freeze", "restore failed: " + e.Message); return false; }
                finally { busy = false; Busy = ""; }
            }
        }

        public void SetPin()
        {
            CommitData("pin", true);
            string head = ReadId(HeadFile);
            if (head.Length > 0)
            {
                File.WriteAllText(PinFile, head);
                Events.Info(Id, "freeze", "frozen at " + head + ": data resets to this point on every start");
            }
        }

        public void RestoreToPin()
        {
            string pin = ReadId(PinFile);
            if (pin.Length == 0) { SetPin(); return; }
            RestoreData(pin, false);
        }

        public string Export(string outPath, bool withData)
        {
            lock (io)
            {
                string sid = ReadId(StampFile);
                if (sid.Length == 0) { Stamp(); sid = ReadId(StampFile); }
                Manifest st = LoadManifest(sid);
                if (Directory.Exists(outPath)) outPath = Path.Combine(outPath, Id + ".lingsite");
                if (!outPath.EndsWith(".lingsite", StringComparison.OrdinalIgnoreCase)) outPath += ".lingsite";
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)));
                if (File.Exists(outPath)) File.Delete(outPath);
                using (var zip = ZipFile.Open(outPath, ZipArchiveMode.Create))
                {
                    foreach (Entry e in st.Files.Values)
                    {
                        var ze = zip.CreateEntry("app/" + e.Key.Substring(2), CompressionLevel.Fastest);
                        ze.LastWriteTime = new DateTimeOffset(new DateTime(e.Mtime, DateTimeKind.Utc));
                        using (var zs = ze.Open()) foreach (string c in e.Chunks) { byte[] b = V.GetChunk(c); zs.Write(b, 0, b.Length); }
                    }
                    if (withData)
                    {
                        string head = ReadId(HeadFile);
                        Manifest dm = head.Length > 0 ? LoadManifest(head) : null;
                        if (dm != null)
                            foreach (Entry e in dm.Files.Values)
                            {
                                var ze = zip.CreateEntry("data-seed/" + e.Key.Replace(':', '/').Replace("//", "/"), CompressionLevel.Fastest);
                                using (var zs = ze.Open()) foreach (string c in e.Chunks) { byte[] b = V.GetChunk(c); zs.Write(b, 0, b.Length); }
                            }
                    }
                    var ini = new StringBuilder();
                    ini.Append("# LingServe site bundle\n");
                    ini.Append("id=").Append(Id).Append('\n');
                    ini.Append("name=").Append(Cfg.Name).Append('\n');
                    ini.Append("kind=").Append(Cfg.Kind).Append('\n');
                    ini.Append("domain=").Append(Cfg.Get("domain")).Append('\n');
                    ini.Append("port=").Append(Cfg.Port).Append('\n');
                    ini.Append("command=").Append(Cfg.Command).Append('\n');
                    ini.Append("health=").Append(Cfg.Health).Append('\n');
                    ini.Append("autostart=").Append(Cfg.Autostart).Append('\n');
                    ini.Append("restart_policy=").Append(Cfg.RestartPolicy).Append('\n');
                    ini.Append("data_paths=").Append(string.Join(";", Cfg.Get("data_paths").Split(';').Where(p => p.Length > 0 && !Path.IsPathRooted(p)))).Append('\n');
                    foreach (var kv in Cfg.Kv)
                    {
                        string k = kv.Key.ToLowerInvariant();
                        if (k.StartsWith("env.") && !k.Contains("key") && !k.Contains("secret") && !k.Contains("pass") && !k.Contains("token"))
                            ini.Append(kv.Key).Append('=').Append(kv.Value).Append('\n');
                    }
                    Put(zip, "lingsite.ini", ini.ToString());
                    Put(zip, "run.bat", "@echo off\r\nrem Start this site bundle on Windows. Reads command from lingsite.ini.\r\ncd /d \"%~dp0app\"\r\nfor /f \"tokens=1,* delims==\" %%a in ('findstr /b /c:\"command=\" \"%~dp0lingsite.ini\"') do set CMD=%%b\r\n%CMD%\r\n");
                    Put(zip, "run.sh", "#!/bin/sh\n# Start this site bundle on LingOS or any POSIX system. Reads command from lingsite.ini.\ncd \"$(dirname \"$0\")/app\" || exit 1\nCMD=$(sed -n 's/^command=//p' ../lingsite.ini | sed 's/\\\\/\\//g; s/\\.exe//')\nexec sh -c \"$CMD\"\n");
                    Put(zip, "README.txt", "LingServe site bundle for " + Cfg.Name + "\r\n\r\napp/          clean app files as stamped (no user data)\r\nlingsite.ini  port, command, domain, autostart and data paths\r\n" + (withData ? "data-seed/    data snapshot at export time\r\n" : "") + "\r\nCopy the bundle to a LingOS or Windows machine, unzip, then run run.sh or run.bat.\r\n");
                }
                Events.Info(Id, "freeze", "exported bundle " + outPath);
                return outPath;
            }
        }

        static void Put(ZipArchive z, string name, string text)
        {
            var e = z.CreateEntry(name);
            using (var s = new StreamWriter(e.Open(), new UTF8Encoding(false))) s.Write(text);
        }

        public void Prune()
        {
            lock (io)
            {
                List<string[]> rows;
                lock (index) rows = index.ToList();
                if (rows.Count < 60) return;
                string head = ReadId(HeadFile), stamp = ReadId(StampFile), pin = ReadId(PinFile);
                long now = U.Now();
                var keep = new HashSet<string>();
                var buckets = new HashSet<string>();
                foreach (var r in rows.OrderByDescending(x => U.ToLong(x[1], 0)))
                {
                    long age = now - U.ToLong(r[1], 0);
                    bool force = r[0] == head || r[0] == stamp || r[0] == pin || r[2] != "data";
                    string b = age < 86400 ? "all:" + r[0] : age < 30 * 86400 ? "h:" + U.ToLong(r[1], 0) / 3600 : "d:" + U.ToLong(r[1], 0) / 86400;
                    if (force || buckets.Add(b)) keep.Add(r[0]);
                }
                int dropped = 0;
                foreach (var r in rows)
                    if (!keep.Contains(r[0]) && r[2] == "data")
                    {
                        try { File.Delete(Path.Combine(V.Commits, r[0] + ".cm")); dropped++; } catch (Exception) { }
                    }
                if (dropped == 0) return;
                var refs = new HashSet<string>();
                foreach (string f in Directory.GetFiles(V.Commits, "*.cm"))
                {
                    try { foreach (Entry e in Manifest.Parse(V.ReadSealedText(f)).Files.Values) foreach (string c in e.Chunks) refs.Add(c); } catch (Exception) { }
                }
                long freed = 0;
                foreach (string id in V.AllChunkIds().ToList())
                    if (!refs.Contains(id)) { freed += V.ChunkFileSize(id); V.DeleteChunk(id); }
                lock (index)
                {
                    index.RemoveAll(r => !keep.Contains(r[0]) && r[2] == "data");
                    File.WriteAllLines(IndexFile, index.Select(r => string.Join("\t", r)));
                }
                WriteTimeline();
                Events.Info(Id, "freeze", "pruned " + dropped + " old commits, freed " + U.FmtBytes(freed));
            }
        }
    }
}
