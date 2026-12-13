using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace LingServe
{
    public sealed class Listener
    {
        readonly IPAddress ip;
        readonly int port;
        readonly string fixedSite;
        readonly Engine eng;
        TcpListener tcp;
        volatile bool stop;
        public string Label;

        public Listener(Engine eng, string ip, int port, string fixedSite)
        {
            this.eng = eng; this.ip = IPAddress.Parse(ip); this.port = port; this.fixedSite = fixedSite;
            Label = ip + ":" + port;
        }

        public bool Start()
        {
            try
            {
                tcp = new TcpListener(ip, port);
                tcp.Server.ExclusiveAddressUse = true;
                tcp.Start(512);
            }
            catch (Exception e)
            {
                Events.Error(fixedSite, "proxy", "cannot listen on " + Label + ": " + e.Message);
                return false;
            }
            var t = new Thread(Loop) { IsBackground = true, Name = "listen-" + Label };
            t.Start();
            return true;
        }

        public void Stop()
        {
            stop = true;
            try { tcp.Stop(); } catch (Exception) { }
        }

        void Loop()
        {
            while (!stop)
            {
                TcpClient c;
                try { c = tcp.AcceptTcpClient(); }
                catch (Exception) { if (stop) return; Thread.Sleep(20); continue; }
                ThreadPool.UnsafeQueueUserWorkItem(_ => { try { Proxy.Handle(c, fixedSite, eng); } catch (Exception) { } finally { try { c.Close(); } catch (Exception) { } } }, null);
            }
        }
    }

    public static class Proxy
    {
        static readonly Encoding L1 = Encoding.Latin1;

        static readonly Dictionary<string, string> Mime = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            {".html","text/html; charset=utf-8"},{".htm","text/html; charset=utf-8"},{".css","text/css; charset=utf-8"},
            {".js","application/javascript; charset=utf-8"},{".mjs","application/javascript; charset=utf-8"},{".json","application/json; charset=utf-8"},
            {".svg","image/svg+xml"},{".png","image/png"},{".jpg","image/jpeg"},{".jpeg","image/jpeg"},{".gif","image/gif"},
            {".webp","image/webp"},{".ico","image/x-icon"},{".txt","text/plain; charset=utf-8"},{".md","text/plain; charset=utf-8"},
            {".xml","application/xml"},{".pdf","application/pdf"},{".woff","font/woff"},{".woff2","font/woff2"},{".ttf","font/ttf"},
            {".otf","font/otf"},{".mp4","video/mp4"},{".webm","video/webm"},{".mp3","audio/mpeg"},{".ogg","audio/ogg"},
            {".wav","audio/wav"},{".flac","audio/flac"},{".wasm","application/wasm"},{".zip","application/zip"},
            {".iso","application/octet-stream"},{".ps1","text/plain; charset=utf-8"},{".sh","text/plain; charset=utf-8"},
            {".pub","text/plain; charset=utf-8"},{".ling","text/plain; charset=utf-8"},{".map","application/json"}
        };

        sealed class Req
        {
            public string Method, Target, Version, Host, Ip;
            public List<KeyValuePair<string, string>> Headers = new List<KeyValuePair<string, string>>();
            public string H(string name)
            {
                foreach (var kv in Headers) if (kv.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) return kv.Value;
                return null;
            }
        }

        public static void Handle(TcpClient cl, string fixedSite, Engine eng)
        {
            cl.NoDelay = true;
            cl.ReceiveTimeout = 30000;
            var cs = cl.GetStream();
            byte[] buf = new byte[65536];
            int have = 0, headEnd = -1;
            while (headEnd < 0 && have < buf.Length)
            {
                int n = cs.Read(buf, have, buf.Length - have);
                if (n <= 0) return;
                have += n;
                headEnd = FindHeadEnd(buf, have);
            }
            if (headEnd < 0) { Respond(cs, 431, "Request header too large", "", null); return; }
            string head = L1.GetString(buf, 0, headEnd);
            string[] lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] rl = lines[0].Split(' ');
            if (rl.Length < 3) { Respond(cs, 400, "Bad request", "", null); return; }
            var rq = new Req { Method = rl[0], Target = rl[1], Version = rl[2] };
            rq.Ip = ((IPEndPoint)cl.Client.RemoteEndPoint).Address.ToString();
            for (int i = 1; i < lines.Length; i++)
            {
                int c = lines[i].IndexOf(':');
                if (c <= 0) continue;
                rq.Headers.Add(new KeyValuePair<string, string>(lines[i].Substring(0, c).Trim(), lines[i].Substring(c + 1).Trim()));
            }
            string hostHdr = rq.H("Host") ?? "";
            rq.Host = hostHdr;
            string hostOnly = hostHdr;
            int colon = hostOnly.LastIndexOf(':');
            if (colon > 0 && hostOnly.IndexOf(']') < colon) hostOnly = hostOnly.Substring(0, colon);

            SiteRuntime site = fixedSite != null ? eng.FindById(fixedSite) : eng.FindByHost(hostOnly);
            long t0 = Stopwatch.GetTimestamp();
            if (site == null)
            {
                Respond(cs, 404, "No site is configured for host " + System.Net.WebUtility.HtmlEncode(hostOnly), eng.SiteListHtml(), null);
                return;
            }
            var cfg = site.Config;
            string ua = rq.H("User-Agent") ?? "";
            if (cfg.Kind == "static")
            {
                long sent = 0; int st = Static.Serve(cs, rq.Method, rq.Target, cfg.Root, rq.H("Range"), out sent);
                site.Stats.Record(rq.Method, hostOnly, rq.Target, st, have, sent, Ms(t0), rq.Ip, ua);
                return;
            }

            string upHost = cfg.BindHost == "0.0.0.0" || cfg.BindHost.Length == 0 ? "127.0.0.1" : cfg.BindHost;
            TcpClient up = new TcpClient();
            try
            {
                up.NoDelay = true;
                var ar = up.BeginConnect(upHost, cfg.Port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(3000)) throw new IOException("connect timeout");
                up.EndConnect(ar);
            }
            catch (Exception)
            {
                up.Close();
                string why = site.Status == "stopped" ? "is stopped" : "is not answering on port " + cfg.Port;
                int code = site.Status == "stopped" ? 503 : 502;
                Maintenance(cs, code, cfg, why);
                site.Stats.Record(rq.Method, hostOnly, rq.Target, code, have, 0, Ms(t0), rq.Ip, ua);
                return;
            }

            bool upgrade = (rq.H("Upgrade") ?? "").Length > 0;
            var sb = new StringBuilder();
            sb.Append(rq.Method).Append(' ').Append(rq.Target).Append(' ').Append(rq.Version).Append("\r\n");
            bool ipHost = System.Net.IPAddress.TryParse(hostOnly, out _);
            string outHost = (ipHost || fixedSite != null) && cfg.PrimaryDomain.Length > 0 ? cfg.PrimaryDomain : hostHdr;
            string xff = null;
            foreach (var kv in rq.Headers)
            {
                string k = kv.Key;
                if (k.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
                if (k.Equals("Connection", StringComparison.OrdinalIgnoreCase) || k.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase) || k.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)) continue;
                if (k.Equals("X-Forwarded-For", StringComparison.OrdinalIgnoreCase)) { xff = kv.Value; continue; }
                sb.Append(k).Append(": ").Append(kv.Value).Append("\r\n");
            }
            sb.Append("Host: ").Append(outHost).Append("\r\n");
            sb.Append("X-Forwarded-For: ").Append(xff == null ? rq.Ip : xff + ", " + rq.Ip).Append("\r\n");
            if (rq.H("X-Forwarded-Host") == null) sb.Append("X-Forwarded-Host: ").Append(hostHdr).Append("\r\n");
            if (rq.H("X-Forwarded-Proto") == null) sb.Append("X-Forwarded-Proto: http\r\n");
            sb.Append("X-LingServe-Site: ").Append(cfg.Id).Append("\r\n");
            sb.Append(upgrade ? "Connection: Upgrade\r\n" : "Connection: close\r\n");
            sb.Append("\r\n");

            var us = up.GetStream();
            up.ReceiveTimeout = 300000;
            long bytesIn = have;
            long bytesOut = 0;
            int status = 0;
            try
            {
                byte[] hb = L1.GetBytes(sb.ToString());
                us.Write(hb, 0, hb.Length);
                if (have > headEnd) us.Write(buf, headEnd, have - headEnd);

                var inCounter = new long[1];
                var pump = new Thread(() =>
                {
                    byte[] b = new byte[16384];
                    try
                    {
                        cl.ReceiveTimeout = 0;
                        int n;
                        while ((n = cs.Read(b, 0, b.Length)) > 0) { us.Write(b, 0, n); inCounter[0] += n; }
                    }
                    catch (Exception) { }
                    try { up.Client.Shutdown(SocketShutdown.Send); } catch (Exception) { }
                }) { IsBackground = true };
                pump.Start();

                byte[] ob = new byte[16384];
                var hdrBuf = new System.IO.MemoryStream();
                bool headDone = false;
                int r;
                while ((r = us.Read(ob, 0, ob.Length)) > 0)
                {
                    if (!headDone)
                    {
                        hdrBuf.Write(ob, 0, r);
                        byte[] hbuf = hdrBuf.GetBuffer();
                        int hl = (int)hdrBuf.Length;
                        int he = FindHeadEnd(hbuf, hl);
                        if (he < 0 && hl < 65536) continue;   // keep collecting the header
                        headDone = true;
                        if (he < 0) he = hl;
                        if (hl >= 12 && hbuf[0] == 'H') status = U.ToInt(L1.GetString(hbuf, 9, 3), 0);
                        // Plain-http front ports: drop "Secure" so cookies survive in browsers
                        // that refuse Secure cookies on non-localhost http hosts.
                        string rhead = L1.GetString(hbuf, 0, he);
                        string fixedHead = StripSecureCookies(rhead);
                        byte[] fb = L1.GetBytes(fixedHead);
                        cs.Write(fb, 0, fb.Length);
                        if (hl > he) cs.Write(hbuf, he, hl - he);
                        bytesOut += hl - he + fb.Length;
                        continue;
                    }
                    cs.Write(ob, 0, r);
                    bytesOut += r;
                }
                if (!headDone && hdrBuf.Length > 0)
                {
                    cs.Write(hdrBuf.GetBuffer(), 0, (int)hdrBuf.Length);
                    bytesOut += hdrBuf.Length;
                }
                bytesIn += inCounter[0];
            }
            catch (Exception) { }
            finally { try { up.Close(); } catch (Exception) { } }
            if (status == 0) status = 502;
            site.Stats.Record(rq.Method, hostOnly, rq.Target, status, bytesIn, bytesOut, Ms(t0), rq.Ip, ua);
        }

        static string StripSecureCookies(string head)
        {
            if (head.IndexOf("Set-Cookie", StringComparison.OrdinalIgnoreCase) < 0) return head;
            var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
            for (int i = 0; i < lines.Length; i++)
            {
                if (!lines[i].StartsWith("Set-Cookie:", StringComparison.OrdinalIgnoreCase)) continue;
                var parts = lines[i].Split(';');
                var keep = new System.Collections.Generic.List<string>();
                foreach (var p in parts)
                    if (!p.Trim().Equals("Secure", StringComparison.OrdinalIgnoreCase)) keep.Add(p);
                lines[i] = string.Join(";", keep);
            }
            return string.Join("\r\n", lines);
        }

        static long Ms(long t0) { return (Stopwatch.GetTimestamp() - t0) * 1000 / Stopwatch.Frequency; }

        static int FindHeadEnd(byte[] b, int n)
        {
            for (int i = 3; i < n; i++)
                if (b[i] == '\n' && b[i - 1] == '\r' && b[i - 2] == '\n' && b[i - 3] == '\r') return i + 1;
            return -1;
        }

        static readonly string[] Quips = {
            "The head priestess is chasing a laser dot through the server room. Back shortly.",
            "A monk knocked the web server off the shelf, on purpose, while maintaining eye contact.",
            "The temple cats are inspecting the cables. Some of them are going to be chewed.",
            "Sacred bandwidth is being re-blessed. Please do not tap the glass.",
            "Our guardian lion has curled up on the keyboard. We are negotiating.",
            "The incense has been refilled and the packets are being re-folded by paw.",
            "Nine lives, and this site is spending one on a quick nap. It will be right back.",
            "The scrolls are being swept. A cat is helping by sitting on the broom."
        };

        // Friendly "site is down" page. Per-site override: set <id> offline_message "text".
        static void Maintenance(NetworkStream cs, int code, SiteConfig cfg, string why)
        {
            string custom = cfg.Get("offline_message", "");
            string headline = custom.Length > 0 ? custom : "Temple Restoration in progress, miao!";
            string quip = Quips[new Random().Next(Quips.Length)];
            string name = System.Net.WebUtility.HtmlEncode(cfg.Get("domain", "").Length > 0 ? cfg.Get("domain", "") : cfg.Name);
            string body = "<!doctype html><html><head><meta charset=utf-8><meta name=viewport content=\"width=device-width,initial-scale=1\">" +
                "<meta http-equiv=refresh content=8><title>" + System.Net.WebUtility.HtmlEncode(headline) + "</title></head>" +
                "<body style=\"margin:0;background:#1b1b1b;color:#cdd0d8;font:15px/1.6 Segoe UI,system-ui,sans-serif;display:grid;place-items:center;min-height:100vh;text-align:center\">" +
                "<div style=\"max-width:560px;padding:34px;border:1px solid #3c3c3c;background:#16171a\">" +
                "<div style=\"font-size:54px;line-height:1\">&#128008;</div>" +
                "<div style=\"letter-spacing:.3em;font-size:11px;color:#3baaeb;margin:14px 0 4px\">" + name.ToUpperInvariant() + "</div>" +
                "<h1 style=\"font-weight:600;font-size:24px;margin:.2em 0 .5em;color:#fff\">" + System.Net.WebUtility.HtmlEncode(headline) + "</h1>" +
                "<p style=\"margin:0 0 1.2em\">" + quip + "</p>" +
                "<p style=\"font-size:12px;color:#8a8e99;margin:0\">This page refreshes by itself. Status: " + System.Net.WebUtility.HtmlEncode(why) + ".</p>" +
                "<div style=\"margin-top:18px;letter-spacing:.25em;font-size:10px;color:#555\">SERVED BY LINGSERVE</div></div></body></html>";
            byte[] bb = Encoding.UTF8.GetBytes(body);
            string h = "HTTP/1.1 " + code + (code == 503 ? " Service Unavailable" : " Bad Gateway") + "\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: " + bb.Length + "\r\nConnection: close\r\nCache-Control: no-store\r\nRetry-After: 5\r\n\r\n";
            byte[] hb = L1.GetBytes(h);
            try { cs.Write(hb, 0, hb.Length); cs.Write(bb, 0, bb.Length); } catch (Exception) { }
        }

        public static void Respond(NetworkStream cs, int code, string title, string extraHtml, string extraHeader)
        {
            string reason = code == 404 ? "Not Found" : code == 502 ? "Bad Gateway" : code == 503 ? "Service Unavailable" : code == 400 ? "Bad Request" : "Error";
            string body = "<!doctype html><meta charset=utf-8><title>" + code + " " + reason + "</title>" +
                "<body style=\"margin:0;background:#1b1b1b;color:#cdd0d8;font:14px/1.5 Segoe UI,system-ui,sans-serif;display:grid;place-items:center;min-height:100vh\">" +
                "<div style=\"max-width:640px;padding:28px;border:1px solid #3c3c3c;background:#16171a\">" +
                "<div style=\"letter-spacing:.25em;font-size:11px;color:#3baaeb\">LINGSERVE</div>" +
                "<h1 style=\"font-weight:600;font-size:20px;margin:.4em 0\">" + code + " " + reason + "</h1><p>" + title + "</p>" + extraHtml + "</div>";
            byte[] bb = Encoding.UTF8.GetBytes(body);
            string h = "HTTP/1.1 " + code + " " + reason + "\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: " + bb.Length + "\r\nConnection: close\r\nCache-Control: no-store\r\n" +
                (extraHeader != null ? extraHeader + "\r\n" : "") + "\r\n";
            byte[] hb = L1.GetBytes(h);
            try { cs.Write(hb, 0, hb.Length); cs.Write(bb, 0, bb.Length); } catch (Exception) { }
        }

        public static string MimeOf(string path)
        {
            string e = Path.GetExtension(path);
            string m;
            return Mime.TryGetValue(e, out m) ? m : "application/octet-stream";
        }
    }

    public static class Static
    {
        public static int Serve(NetworkStream cs, string method, string target, string root, string range, out long sent)
        {
            sent = 0;
            if (method != "GET" && method != "HEAD")
            {
                Proxy.Respond(cs, 400, "Method not allowed for static sites", "", null);
                return 400;
            }
            string p = target;
            int q = p.IndexOfAny(new[] { '?', '#' });
            if (q >= 0) p = p.Substring(0, q);
            p = Uri.UnescapeDataString(p).Replace('/', '\\').TrimStart('\\');
            string full;
            try { full = Path.GetFullPath(Path.Combine(root, p)); }
            catch (Exception) { Proxy.Respond(cs, 400, "Bad path", "", null); return 400; }
            if (!U.PathInside(full, root)) { Proxy.Respond(cs, 404, "Not found", "", null); return 404; }
            if (Directory.Exists(full))
            {
                string idx = Path.Combine(full, "index.html");
                if (File.Exists(idx)) full = idx;
            }
            else if (!File.Exists(full) && File.Exists(full + ".html")) full += ".html";
            if (!File.Exists(full))
            {
                string nf = Path.Combine(root, "404.html");
                if (File.Exists(nf)) { return Send(cs, method, nf, 404, null, out sent); }
                Proxy.Respond(cs, 404, "Not found: " + WebUtilityEncode(target), "", null);
                return 404;
            }
            return Send(cs, method, full, 200, range, out sent);
        }

        static string WebUtilityEncode(string s) { return System.Net.WebUtility.HtmlEncode(s); }

        static int Send(NetworkStream cs, string method, string file, int code, string range, out long sent)
        {
            sent = 0;
            var fi = new FileInfo(file);
            long len = fi.Length, from = 0, to = len - 1;
            int status = code;
            if (code == 200 && range != null && range.StartsWith("bytes="))
            {
                string[] pr = range.Substring(6).Split('-');
                long a = U.ToLong(pr[0], -1), b = pr.Length > 1 ? U.ToLong(pr[1], -1) : -1;
                if (a >= 0) { from = a; to = b >= 0 ? Math.Min(b, len - 1) : len - 1; }
                else if (b > 0) { from = Math.Max(0, len - b); to = len - 1; }
                if (from <= to && from < len) status = 206; else { from = 0; to = len - 1; }
            }
            long count = to - from + 1;
            string reason = status == 206 ? "Partial Content" : status == 404 ? "Not Found" : "OK";
            string h = "HTTP/1.1 " + status + " " + reason + "\r\nContent-Type: " + Proxy.MimeOf(file) + "\r\nContent-Length: " + count +
                "\r\nAccept-Ranges: bytes\r\nLast-Modified: " + fi.LastWriteTimeUtc.ToString("R") + "\r\nCache-Control: no-cache\r\nConnection: close\r\n" +
                (status == 206 ? "Content-Range: bytes " + from + "-" + to + "/" + len + "\r\n" : "") + "\r\n";
            byte[] hb = Encoding.Latin1.GetBytes(h);
            try
            {
                cs.Write(hb, 0, hb.Length);
                if (method == "HEAD") return status;
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    fs.Seek(from, SeekOrigin.Begin);
                    byte[] b = new byte[65536];
                    long left = count;
                    while (left > 0)
                    {
                        int n = fs.Read(b, 0, (int)Math.Min(b.Length, left));
                        if (n <= 0) break;
                        cs.Write(b, 0, n);
                        left -= n; sent += n;
                    }
                }
            }
            catch (Exception) { }
            return status;
        }
    }
}
