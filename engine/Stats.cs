using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace LingServe
{
    public sealed class Bucket
    {
        public long Min;
        public long Req, In, Out, S2, S3, S4, S5, Ms;
    }

    public sealed class SiteStats
    {
        public readonly string Id;
        readonly object gate = new object();
        readonly List<Bucket> buckets = new List<Bucket>();
        readonly Dictionary<string, long[]>[] tops = new Dictionary<string, long[]>[5];
        static readonly string[] TopKinds = { "path", "ip", "host", "ua", "status" };
        public long ReqTotal, InTotal, OutTotal, Err5xx;
        readonly RollingLog access;
        public long LastReqEpoch;

        public SiteStats(string id)
        {
            Id = id;
            for (int i = 0; i < tops.Length; i++) tops[i] = new Dictionary<string, long[]>();
            access = new RollingLog(Path.Combine(Home.SiteLogs(id), "access.log"), 5 * 1024 * 1024);
            Load();
        }

        string StatsFile { get { return Path.Combine(Home.State, "traffic_" + Id + ".tsv"); } }
        string TotalsFile { get { return Path.Combine(Home.Sites, Id + ".totals"); } }

        void Load()
        {
            try
            {
                if (File.Exists(StatsFile))
                    foreach (string line in File.ReadAllLines(StatsFile))
                    {
                        string[] f = line.Split('\t');
                        if (f.Length < 9) continue;
                        buckets.Add(new Bucket
                        {
                            Min = U.ToLong(f[0], 0), Req = U.ToLong(f[1], 0), In = U.ToLong(f[2], 0), Out = U.ToLong(f[3], 0),
                            S2 = U.ToLong(f[4], 0), S3 = U.ToLong(f[5], 0), S4 = U.ToLong(f[6], 0), S5 = U.ToLong(f[7], 0),
                            Ms = U.ToLong(f[8], 0) * U.ToLong(f[1], 0)
                        });
                    }
                var t = Ini.Read(TotalsFile);
                ReqTotal = U.ToLong(t.ContainsKey("req") ? t["req"] : "0", 0);
                InTotal = U.ToLong(t.ContainsKey("in") ? t["in"] : "0", 0);
                OutTotal = U.ToLong(t.ContainsKey("out") ? t["out"] : "0", 0);
                Err5xx = U.ToLong(t.ContainsKey("err5xx") ? t["err5xx"] : "0", 0);
            }
            catch (Exception) { }
        }

        public void Record(string method, string host, string path, int status, long bytesIn, long bytesOut, long ms, string ip, string ua)
        {
            long now = U.Now();
            long min = now / 60;
            lock (gate)
            {
                Bucket b = buckets.Count > 0 ? buckets[buckets.Count - 1] : null;
                if (b == null || b.Min != min)
                {
                    b = new Bucket { Min = min };
                    buckets.Add(b);
                    while (buckets.Count > 180) buckets.RemoveAt(0);
                }
                b.Req++; b.In += bytesIn; b.Out += bytesOut; b.Ms += ms;
                if (status >= 500) { b.S5++; Err5xx++; }
                else if (status >= 400) b.S4++;
                else if (status >= 300) b.S3++;
                else b.S2++;
                ReqTotal++; InTotal += bytesIn; OutTotal += bytesOut;
                LastReqEpoch = now;
                int q = path.IndexOf('?');
                string p = q >= 0 ? path.Substring(0, q) : path;
                if (p.Length > 120) p = p.Substring(0, 120);
                Bump(0, p, bytesOut);
                Bump(1, ip, bytesOut);
                Bump(2, host, bytesOut);
                if (ua != null && ua.Length > 0) Bump(3, ua.Length > 80 ? ua.Substring(0, 80) : ua, bytesOut);
                Bump(4, status.ToString(), bytesOut);
            }
            access.Append(now + "\t" + method + "\t" + host + "\t" + U.Clean(path) + "\t" + status + "\t" + bytesOut + "\t" + ms + "\t" + ip + "\n");
        }

        void Bump(int kind, string key, long bytes)
        {
            var d = tops[kind];
            long[] v;
            if (!d.TryGetValue(key, out v))
            {
                if (d.Count >= 2000)
                {
                    foreach (string k in d.OrderBy(x => x.Value[0]).Take(500).Select(x => x.Key).ToList()) d.Remove(k);
                }
                v = new long[2];
                d[key] = v;
            }
            v[0]++; v[1] += bytes;
        }

        public long ReqLastMinute()
        {
            long min = U.Now() / 60;
            lock (gate)
            {
                long s = 0;
                foreach (Bucket b in buckets) if (b.Min >= min - 1) s += b.Req;
                return s;
            }
        }

        public void Flush()
        {
            var sb = new StringBuilder();
            var tp = new StringBuilder();
            lock (gate)
            {
                foreach (Bucket b in buckets)
                    sb.Append(b.Min).Append('\t').Append(b.Req).Append('\t').Append(b.In).Append('\t').Append(b.Out).Append('\t')
                      .Append(b.S2).Append('\t').Append(b.S3).Append('\t').Append(b.S4).Append('\t').Append(b.S5).Append('\t')
                      .Append(b.Req > 0 ? b.Ms / b.Req : 0).Append('\n');
                for (int i = 0; i < tops.Length; i++)
                    foreach (var kv in tops[i].OrderByDescending(x => x.Value[0]).Take(10))
                        tp.Append(TopKinds[i]).Append('\t').Append(U.Clean(kv.Key)).Append('\t').Append(kv.Value[0]).Append('\t').Append(kv.Value[1]).Append('\n');
            }
            U.WriteAtomic(StatsFile, sb.ToString());
            U.WriteAtomic(Path.Combine(Home.State, "top_" + Id + ".tsv"), tp.ToString());
            var t = new Dictionary<string, string>();
            t["req"] = ReqTotal.ToString(); t["in"] = InTotal.ToString(); t["out"] = OutTotal.ToString(); t["err5xx"] = Err5xx.ToString();
            Ini.Write(TotalsFile, t);
        }
    }
}
