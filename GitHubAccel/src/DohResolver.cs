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
    /// 通过 DoH（DNS over HTTPS，JSON 接口）解析域名 IPv4 地址，并与按域名配置的实测种子 IP 合并。
    /// 解析结果会用 HTTPS HEAD 探测做三态校验：
    ///   Good    —— 目标域名在该 IP 上得到正常响应（2xx/3xx/4xx，api.github.com 要求 200）；
    ///   Wrong   —— Fastly/Varnish「500 Domain Not Found」或 api 指向 Web 前端等错误节点，直接剔除；
    ///   Unknown —— 探测超时/TLS 握手失败，无法判定；有 Good 时不采用，没有 Good 时作为兜底候选。
    /// 结果缓存，避免每次连接都解析。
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

        // 只使用国内可信的 DoH 节点：阿里 DNS（主/备）与腾讯 DNSPod（主/备）。
        // 实测 1.1.1.1 / 8.8.8.8 的 DoH 在国内通常不可达，且在放行证书校验时存在被劫持投毒的风险，故不再使用。
        static readonly string[] Providers = new string[]
        {
            "https://223.5.5.5/resolve?name={0}&type=A",          // 阿里 DoH 主
            "https://1.12.12.12/dns-query?name={0}&type=A",       // 腾讯 DNSPod DoH 主（dns-json）
            "https://223.6.6.6/resolve?name={0}&type=A",          // 阿里 DoH 备
            "https://120.53.53.53/resolve?name={0}&type=A"        // 腾讯 DNSPod DoH 备
        };

        static readonly Regex IpRegex = new Regex(
            "\"data\"\\s*:\\s*\"(\\d{1,3}(?:\\.\\d{1,3}){3})\"",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // 按域名归类的实测种子 IP（api.github.com/meta 对应服务段 + 本机 HTTPS 实测）。
        static readonly string[] WebSeeds = new string[]
        {
            "20.205.243.166", "20.6.7.17", "20.27.177.113", "20.200.245.247",
            "20.233.83.145", "20.26.156.215", "4.237.22.38",
            "140.82.112.3", "140.82.113.3", "140.82.114.3", "140.82.121.3"
        };
        static readonly string[] ApiSeeds = new string[] { "20.205.243.168" };
        static readonly string[] CodeloadSeeds = new string[] { "20.6.7.16", "20.247.166.65" };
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

        // 分段锁：同一域名同时只允许一个线程做解析，避免冷启动/缓存过期时多个并发连接各自开一批 DoH 与探测线程。
        static readonly object[] resolveGates = CreateGates();

        static object[] CreateGates()
        {
            object[] gates = new object[32];
            for (int i = 0; i < gates.Length; i++) gates[i] = new object();
            return gates;
        }

        static object GateFor(string host)
        {
            int h = 17;
            for (int i = 0; i < host.Length; i++)
                unchecked { h = h * 31 + char.ToLowerInvariant(host[i]); }
            return resolveGates[(h & 0x7fffffff) % resolveGates.Length];
        }

        static List<IPAddress> TryGetCached(string host)
        {
            lock (cacheLock)
            {
                Entry e;
                if (cache.TryGetValue(host, out e) && DateTime.UtcNow < e.ExpireUtc && e.Ips.Count > 0)
                    return new List<IPAddress>(e.Ips);
            }
            return null;
        }

        public static List<IPAddress> Resolve(string host)
        {
            if (string.IsNullOrEmpty(host)) return new List<IPAddress>();
            List<IPAddress> hit = TryGetCached(host);
            if (hit != null) return hit;
            lock (GateFor(host))
            {
                hit = TryGetCached(host);
                if (hit != null) return hit;
                return ResolveCore(host);
            }
        }

        static List<IPAddress> ResolveCore(string host)
        {
            List<IPAddress> dohIps = QueryParallel(host);
            List<IPAddress> ips = new List<IPAddress>();
            AddUnique(ips, dohIps);
            int dohCount = ips.Count;
            string[] seeds = SeedIps(host);
            AddUnique(ips, seeds);

            if (ips.Count == 0)
                ips = QuerySystem(host);

            List<IPAddress> rejected = new List<IPAddress>();
            // 硬过滤：github.com / api / gist / codeload / uploads 永远不走 Fastly（185.199.108.0/22 等是
            // GitHub Pages / raw 等用的 Fastly 节点），无论 DoH 返回什么、探测是否超时都直接剔除。
            if (NeverOnFastly(host))
            {
                for (int i = ips.Count - 1; i >= 0; i--)
                {
                    if (IsFastlyRange(ips[i]))
                    {
                        rejected.Add(ips[i]);
                        ips.RemoveAt(i);
                    }
                }
            }
            if (ips.Count > 0 && NeedsProbe(host))
            {
                int unknownCount;
                ips = Validate(host, ips, rejected, out unknownCount);
            }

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

        /// <summary>按域名给出实测种子 IP；没有可靠种子的域名返回空数组（只用 DoH 结果）。</summary>
        static string[] SeedIps(string host)
        {
            if (string.IsNullOrEmpty(host)) return new string[0];
            string h = host.ToLowerInvariant();
            if (h == "github.com" || h == "www.github.com") return WebSeeds;
            if (h == "api.github.com") return ApiSeeds;
            if (h == "codeload.github.com") return CodeloadSeeds;
            if (h == "github.githubassets.com") return AssetsSeeds;
            if (h == "raw.githubusercontent.com" || h == "gist.githubusercontent.com"
                || h == "objects.githubusercontent.com" || h == "release-assets.githubusercontent.com"
                || h == "avatars.githubusercontent.com" || h == "camo.githubusercontent.com"
                || h == "user-images.githubusercontent.com" || h == "media.githubusercontent.com"
                || h == "private-user-images.githubusercontent.com")
                return RawSeeds;
            return new string[0];
        }

        /// <summary>不允许走 Fastly 的域名：github.com 等主站/API 由 GitHub 自有边缘（20.x / 140.82.x 等）提供。</summary>
        static bool NeverOnFastly(string host)
        {
            string h = host.ToLowerInvariant();
            return h == "github.com" || h == "www.github.com" || h == "api.github.com"
                || h == "gist.github.com" || h == "codeload.github.com" || h == "uploads.github.com";
        }

        /// <summary>Fastly 常用 IPv4 段（判断依据为 ipinfo/实测：185.199.108.0/22 承载 GitHub Pages 与 raw 等）。</summary>
        static bool IsFastlyRange(IPAddress ip)
        {
            byte[] b = ip.GetAddressBytes();
            if (b.Length != 4) return false;
            if (b[0] == 185 && b[1] == 199 && b[2] >= 108 && b[2] <= 111) return true; // GitHub Pages / raw
            if (b[0] == 199 && b[1] == 232) return true; // Fastly
            if (b[0] == 151 && b[1] == 101) return true; // Fastly
            if (b[0] == 146 && b[1] == 75) return true;  // Fastly
            return false;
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
        /// 并行探测候选 IP。返回：有已验证节点时只保留它们；没有时退回“未知”节点；错误节点一律剔除。
        /// </summary>
        static List<IPAddress> Validate(string host, List<IPAddress> ips, List<IPAddress> rejected, out int unknownCount)
        {
            int[] results = new int[ips.Count];
            for (int i = 0; i < results.Length; i++) results[i] = 1;
            Thread[] threads = new Thread[ips.Count];
            for (int i = 0; i < ips.Count; i++)
            {
                int idx = i;
                Thread t = new Thread(delegate()
                {
                    try { results[idx] = ProbeServer(ips[idx], host); }
                    catch { results[idx] = 1; }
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

            List<IPAddress> good = new List<IPAddress>();
            List<IPAddress> unknown = new List<IPAddress>();
            for (int i = 0; i < ips.Count; i++)
            {
                if (results[i] == 0) good.Add(ips[i]);
                else if (results[i] == 2) rejected.Add(ips[i]);
                else unknown.Add(ips[i]);
            }
            unknownCount = unknown.Count;
            if (good.Count > 0) return good;
            return unknown;
        }

        /// <summary>0=Good，1=Unknown（无法判定），2=Wrong（明确不是该域名的节点）。</summary>
        static int ProbeServer(IPAddress ip, string host)
        {
            TcpClient c = null;
            try
            {
                c = new TcpClient(ip.AddressFamily);
                IAsyncResult ar = c.BeginConnect(ip, 443, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(2500, false)) return 1;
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
                    catch { return 1; } // 握手失败（如系统不支持 TLS1.2）时无法判定

                    string req = "HEAD / HTTP/1.1\r\nHost: " + host + "\r\nUser-Agent: Mozilla/5.0\r\nConnection: close\r\n\r\n";
                    byte[] rb = Encoding.ASCII.GetBytes(req);
                    ssl.Write(rb, 0, rb.Length);
                    ssl.Flush();

                    byte[] buf = new byte[1024];
                    int n = 0;
                    try { n = ssl.Read(buf, 0, buf.Length); } catch { return 1; }
                    if (n <= 0) return 1;
                    string head = Encoding.ASCII.GetString(buf, 0, n);
                    string lower = head.ToLowerInvariant();
                    int eol = head.IndexOf('\n');
                    string firstLine = (eol > 0 ? head.Substring(0, eol) : head).Trim();
                    string firstLower = firstLine.ToLowerInvariant();

                    // Fastly 对未知域名的响应：HTTP/1.1 500 Domain Not Found + Server: Varnish
                    if (firstLower.IndexOf(" 500 ", StringComparison.Ordinal) >= 0
                        && (lower.IndexOf("domain not found", StringComparison.Ordinal) >= 0
                            || lower.IndexOf("varnish", StringComparison.Ordinal) >= 0
                            || lower.IndexOf("fastly", StringComparison.Ordinal) >= 0))
                        return 2;

                    int code = ParseStatusCode(firstLine);
                    if (code <= 0) return 1;

                    string h = host.ToLowerInvariant();
                    if (h == "api.github.com")
                    {
                        // API 域名必须由 API 前端直接返回 200；Web 前端 IP 会 301 到 https://github.com/，不能用
                        return code == 200 ? 0 : 2;
                    }
                    if (code >= 200 && code < 500) return 0;
                    return 1;
                }
            }
            catch { return 1; }
            finally { try { if (c != null) c.Close(); } catch { } }
        }

        static int ParseStatusCode(string statusLine)
        {
            // HTTP/1.1 200 OK
            int sp = statusLine.IndexOf(' ');
            if (sp < 0) return 0;
            int start = sp + 1;
            while (start < statusLine.Length && statusLine[start] == ' ') start++;
            if (start + 3 > statusLine.Length) return 0;
            int code;
            if (int.TryParse(statusLine.Substring(start, 3), out code)) return code;
            return 0;
        }

        static List<IPAddress> QueryParallel(string host)
        {
            List<IPAddress> results = new List<IPAddress>();
            object gate = new object();
            Thread[] threads = new Thread[Providers.Length];
            int done = 0;

            for (int i = 0; i < Providers.Length; i++)
            {
                string fmt = Providers[i];
                Thread t = new Thread(delegate()
                {
                    List<IPAddress> r = QueryOne(fmt, host);
                    lock (gate)
                    {
                        done++;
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

            // 等所有国内节点最多 2.5 秒；只要已有结果且至少 2 个节点返回，再宽限 300ms 收集其余
            DateTime start = DateTime.UtcNow;
            while ((DateTime.UtcNow - start).TotalMilliseconds < 2500)
            {
                int doneNow, resCount;
                lock (gate) { doneNow = done; resCount = results.Count; }
                if (doneNow >= Providers.Length) break;
                if (doneNow >= 2 && resCount > 0) break;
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
