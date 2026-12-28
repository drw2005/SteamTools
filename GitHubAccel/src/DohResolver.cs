using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace GitHubAccel
{
    /// <summary>
    /// 通过 DoH（DNS over HTTPS，JSON 接口）解析域名 IPv4 地址，多个服务并行查询，失败回退系统 DNS。
    /// 额外做三件事：
    /// 1) 合并多个来源的结果，并追加实测可用的 GitHub 种子 IP，避免单一来源出错或无解；
    /// 2) 对解析结果做 HTTPS HEAD 探测，剔除会被 Fastly 以「500 Domain Not Found」拒绝的错误 IP；
    /// 3) 结果缓存，避免每次连接都解析。
    /// </summary>
    public static class DohResolver
    {
        public sealed class Entry
        {
            public List<IPAddress> Ips = new List<IPAddress>();
            public DateTime ExpireUtc = DateTime.MinValue;
        }

        /// <summary>日志回调（由 GitHubProxy 注入）。</summary>
        public static Action<string> Log;

        static readonly string[] Providers = new string[]
        {
            "https://223.5.5.5/resolve?name={0}&type=A",          // 阿里 DoH
            "https://1.12.12.12/dns-query?name={0}&type=A",       // 腾讯 DNSPod DoH（dns-json）
            "https://1.1.1.1/dns-query?name={0}&type=A",          // Cloudflare（境外，仅作补充）
            "https://8.8.8.8/resolve?name={0}&type=A"             // Google（境外，仅作补充）
        };

        static readonly Regex IpRegex = new Regex(
            "\"data\"\\s*:\\s*\"(\\d{1,3}(?:\\.\\d{1,3}){3})\"",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // 实测可用的 GitHub 官方 IP（api.github.com/meta 的 web 段 + 实测 HTTPS 200），作为 DoH 的兜底。
        static readonly string[] WebSeeds = new string[]
        {
            "20.205.243.166", "20.6.7.17", "20.27.177.113", "20.200.245.247",
            "20.233.83.145", "20.26.156.215", "4.237.22.38",
            "140.82.112.3", "140.82.113.3", "140.82.114.3", "140.82.121.3"
        };
        static readonly string[] ApiSeeds = new string[]
        {
            "20.205.243.168", "20.205.243.166", "20.6.7.17", "140.82.114.3"
        };
        static readonly string[] AssetsSeeds = new string[]
        {
            "185.199.108.215", "185.199.109.215", "185.199.110.215", "185.199.111.215"
        };
        static readonly string[] RawSeeds = new string[]
        {
            "185.199.108.133", "185.199.109.133", "185.199.110.133", "185.199.111.133"
        };

        static readonly Dictionary<string, Entry> cache =
            new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        static readonly object cacheLock = new object();

        static DohResolver()
        {
            try
            {
                // TLS 1.2；Win7 需要系统已启用 TLS1.2（KB3140245 / 安装 .NET 4.5+）
                ServicePointManager.SecurityProtocol =
                    (SecurityProtocolType)((int)SecurityProtocolType.Tls11 | 3072);
            }
            catch { }
            // DoH 使用固定 IP 访问，证书 CN 可能与 IP 不匹配，这里放行校验。
            // 解析结果是否可信由 Validate 的 HTTP 探测兜底。
            ServicePointManager.ServerCertificateValidationCallback =
                delegate { return true; };
        }

        public static List<IPAddress> Resolve(string host)
        {
            if (string.IsNullOrEmpty(host)) return new List<IPAddress>();

            lock (cacheLock)
            {
                Entry e;
                if (cache.TryGetValue(host, out e) && DateTime.UtcNow < e.ExpireUtc && e.Ips.Count > 0)
                    return new List<IPAddress>(e.Ips);
            }

            List<IPAddress> dohIps = QueryParallel(host);
            List<IPAddress> ips = new List<IPAddress>();
            AddUnique(ips, dohIps);
            int dohCount = ips.Count;
            string[] seeds = SeedIps(host);
            AddUnique(ips, seeds);

            if (ips.Count == 0)
                ips = QuerySystem(host);

            List<IPAddress> rejected = new List<IPAddress>();
            if (ips.Count > 0 && NeedsProbe(host))
                ips = Validate(host, ips, rejected);

            LogLine("DNS 解析：" + host + " -> " + FormatIps(ips)
                + "（DoH " + dohCount + " 个，种子 " + seeds.Length + " 个"
                + (rejected.Count > 0 ? "，剔除 " + rejected.Count + " 个错误节点：" + FormatIps(rejected) : "") + "）");

            lock (cacheLock)
            {
                Entry ne = new Entry();
                ne.Ips = new List<IPAddress>(ips);
                ne.ExpireUtc = DateTime.UtcNow.AddSeconds(ips.Count > 0 ? 300 : 20);
                cache[host] = ne;
            }
            return ips;
        }

        /// <summary>清空缓存（重试/手动刷新时用）</summary>
        public static void ClearCache()
        {
            lock (cacheLock) { cache.Clear(); }
        }

        static void LogLine(string msg)
        {
            Action<string> l = Log;
            if (l != null) { try { l(msg); } catch { } }
        }

        static void AddUnique(List<IPAddress> list, List<IPAddress> add)
        {
            for (int i = 0; i < add.Count; i++)
                if (!Contains(list, add[i])) list.Add(add[i]);
        }

        static void AddUnique(List<IPAddress> list, string[] add)
        {
            for (int i = 0; i < add.Length; i++)
            {
                IPAddress ip;
                if (IPAddress.TryParse(add[i], out ip) && !Contains(list, ip))
                    list.Add(ip);
            }
        }

        /// <summary>按域名给出兜底种子 IP；未知域名返回空数组。</summary>
        static string[] SeedIps(string host)
        {
            if (string.IsNullOrEmpty(host)) return new string[0];
            string h = host.ToLowerInvariant();
            if (h == "api.github.com") return ApiSeeds;
            if (h == "github.com" || h == "www.github.com" || h == "gist.github.com"
                || h == "codeload.github.com" || h == "uploads.github.com" || h == "alive.github.com")
                return WebSeeds;
            if (h == "github.githubassets.com") return AssetsSeeds;
            if (h == "raw.githubusercontent.com" || h == "gist.githubusercontent.com"
                || h == "objects.githubusercontent.com" || h == "release-assets.githubusercontent.com"
                || h == "avatars.githubusercontent.com" || h == "camo.githubusercontent.com"
                || h == "user-images.githubusercontent.com" || h == "media.githubusercontent.com"
                || h == "private-user-images.githubusercontent.com")
                return RawSeeds;
            return new string[0];
        }

        /// <summary>Fastly 承载的 *.githubusercontent.com / githubassets 本身就是合法节点，不需要探测。</summary>
        static bool NeedsProbe(string host)
        {
            string h = host.ToLowerInvariant();
            if (h.EndsWith(".githubusercontent.com", StringComparison.Ordinal)) return false;
            if (h == "github.githubassets.com") return false;
            if (h == "github.io" || h == "www.github.io") return false;
            return true;
        }

        static string FormatIps(List<IPAddress> ips)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < ips.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(ips[i]);
            }
            return sb.ToString();
        }

        /// <summary>
        /// 并行探测候选 IP：对目标域名发一次 HTTPS HEAD 请求，若返回 Fastly/Varnish 的
        /// 「500 Domain Not Found」则判定为错误节点并剔除（例如 185.199.x.x 被误解析给 github.com）。
        /// 探测超时或 TLS 握手失败时无法判定，保留该 IP，不误杀。
        /// </summary>
        static List<IPAddress> Validate(string host, List<IPAddress> ips, List<IPAddress> rejected)
        {
            bool[] bad = new bool[ips.Count];
            Thread[] threads = new Thread[ips.Count];
            for (int i = 0; i < ips.Count; i++)
            {
                int idx = i;
                Thread t = new Thread(delegate()
                {
                    try { bad[idx] = IsWrongServer(ips[idx], host); }
                    catch { bad[idx] = false; }
                });
                t.IsBackground = true;
                threads[i] = t;
                t.Start();
            }
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(3500);
            for (int i = 0; i < threads.Length; i++)
            {
                int remain = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                if (remain < 1) remain = 1;
                try { threads[i].Join(remain); } catch { }
            }

            List<IPAddress> kept = new List<IPAddress>();
            for (int i = 0; i < ips.Count; i++)
            {
                if (bad[i]) rejected.Add(ips[i]);
                else kept.Add(ips[i]);
            }
            return kept;
        }

        static bool IsWrongServer(IPAddress ip, string host)
        {
            TcpClient c = null;
            try
            {
                c = new TcpClient(ip.AddressFamily);
                IAsyncResult ar = c.BeginConnect(ip, 443, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(2500, false)) return false;
                c.EndConnect(ar);
                c.ReceiveTimeout = 2500;
                c.SendTimeout = 2500;

                using (SslStream ssl = new SslStream(c.GetStream(), false, delegate { return true; }))
                {
                    try
                    {
                        // TLS 1.2（枚举数值 3072，兼容 .NET 4.0 引用程序集）
                        ssl.AuthenticateAsClient(host, null, (SslProtocols)3072, false);
                    }
                    catch { return false; } // 握手失败（如系统不支持 TLS1.2）时无法判定，保留

                    string req = "HEAD / HTTP/1.1\r\nHost: " + host + "\r\nUser-Agent: Mozilla/5.0\r\nConnection: close\r\n\r\n";
                    byte[] rb = Encoding.ASCII.GetBytes(req);
                    ssl.Write(rb, 0, rb.Length);
                    ssl.Flush();

                    byte[] buf = new byte[1024];
                    int n = 0;
                    try { n = ssl.Read(buf, 0, buf.Length); } catch { return false; }
                    if (n <= 0) return false;
                    string head = Encoding.ASCII.GetString(buf, 0, n).ToLowerInvariant();
                    // Fastly 对未知域名的响应：HTTP/1.1 500 Domain Not Found + Server: Varnish
                    if (head.IndexOf(" 500 ", StringComparison.Ordinal) >= 0
                        && (head.IndexOf("domain not found", StringComparison.Ordinal) >= 0
                            || head.IndexOf("varnish", StringComparison.Ordinal) >= 0
                            || head.IndexOf("fastly", StringComparison.Ordinal) >= 0))
                        return true;
                    return false;
                }
            }
            catch { return false; }
            finally { try { if (c != null) c.Close(); } catch { } }
        }

        static List<IPAddress> QueryParallel(string host)
        {
            List<IPAddress> results = new List<IPAddress>();
            object gate = new object();
            Thread[] threads = new Thread[Providers.Length];
            int done = 0;
            int primaryDone = 0;

            for (int i = 0; i < Providers.Length; i++)
            {
                string fmt = Providers[i];
                bool primary = i < 2; // 223.5.5.5、1.12.12.12 为主力；1.1.1.1、8.8.8.8 在国内通常不可达
                Thread t = new Thread(delegate()
                {
                    List<IPAddress> r = QueryOne(fmt, host);
                    lock (gate)
                    {
                        done++;
                        if (primary) primaryDone++;
                        if (r != null && r.Count > 0)
                        {
                            for (int k = 0; k < r.Count; k++)
                            {
                                if (!Contains(results, r[k])) results.Add(r[k]);
                            }
                        }
                    }
                });
                t.IsBackground = true;
                threads[i] = t;
                t.Start();
            }

            // 最多等主力源 3 秒或全部返回；已有结果后再给 300ms 收集其他来源
            DateTime start = DateTime.UtcNow;
            while ((DateTime.UtcNow - start).TotalMilliseconds < 3000)
            {
                bool primDone, allDone, hasResult;
                lock (gate) { primDone = primaryDone >= 2; allDone = done >= Providers.Length; hasResult = results.Count > 0; }
                if (primDone || allDone) break;
                Thread.Sleep(25);
            }
            if (results.Count > 0)
            {
                DateTime extra = DateTime.UtcNow.AddMilliseconds(300);
                while (DateTime.UtcNow < extra)
                {
                    int doneCount2;
                    lock (gate) { doneCount2 = done; }
                    if (doneCount2 >= Providers.Length) break;
                    Thread.Sleep(20);
                }
            }
            lock (gate) { return new List<IPAddress>(results); }
        }

        static bool Contains(List<IPAddress> list, IPAddress ip)
        {
            for (int i = 0; i < list.Count; i++)
                if (list[i].Equals(ip)) return true;
            return false;
        }

        static List<IPAddress> QueryOne(string fmt, string host)
        {
            List<IPAddress> list = new List<IPAddress>();
            try
            {
                string url = string.Format(fmt, Uri.EscapeDataString(host));
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = 2500;
                req.ReadWriteTimeout = 2500;
                req.UserAgent = "GitHubAccel/1.0";
                req.KeepAlive = false;
                if (url.IndexOf("/dns-query", StringComparison.OrdinalIgnoreCase) >= 0)
                    req.Headers["accept"] = "application/dns-json";
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    string json = sr.ReadToEnd();
                    MatchCollection ms = IpRegex.Matches(json);
                    foreach (Match m in ms)
                    {
                        IPAddress ip;
                        if (IPAddress.TryParse(m.Groups[1].Value, out ip))
                        {
                            if (ip.AddressFamily == AddressFamily.InterNetwork && !IsBad(ip))
                            {
                                if (!Contains(list, ip)) list.Add(ip);
                            }
                        }
                    }
                }
            }
            catch { }
            return list;
        }

        static List<IPAddress> QuerySystem(string host)
        {
            List<IPAddress> list = new List<IPAddress>();
            try
            {
                IPAddress[] arr = Dns.GetHostAddresses(host);
                foreach (IPAddress ip in arr)
                {
                    if (ip.AddressFamily == AddressFamily.InterNetwork && !IsBad(ip))
                        list.Add(ip);
                }
            }
            catch { }
            return list;
        }

        // 过滤明显不可用的地址（0.0.0.0、127.x、224+ 多播）
        static bool IsBad(IPAddress ip)
        {
            byte[] b = ip.GetAddressBytes();
            if (b[0] == 0 || b[0] == 127 || b[0] >= 224) return true;
            return false;
        }
    }
}
