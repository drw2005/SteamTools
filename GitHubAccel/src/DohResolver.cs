using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace GitHubAccel
{
    /// <summary>
    /// 通过 DoH（DNS over HTTPS，JSON 接口）解析域名 IPv4 地址，多个服务并行查询，失败回退系统 DNS。
    /// 结果缓存，避免每次连接都解析。针对 GitHub 在国内 DNS 污染/丢包的情况做多 IP 轮换。
    /// </summary>
    public static class DohResolver
    {
        public sealed class Entry
        {
            public List<IPAddress> Ips = new List<IPAddress>();
            public DateTime ExpireUtc = DateTime.MinValue;
        }

        static readonly string[] Providers = new string[]
        {
            "https://223.5.5.5/resolve?name={0}&type=A",          // 阿里 DoH
            "https://1.12.12.12/dns-query?name={0}&type=A",       // 腾讯 DNSPod DoH（dns-json）
            "https://1.1.1.1/dns-query?name={0}&type=A",          // Cloudflare（境外，作为补充）
            "https://8.8.8.8/resolve?name={0}&type=A"             // Google（境外，作为补充）
        };

        static readonly Regex IpRegex = new Regex(
            "\"data\"\\s*:\\s*\"(\\d{1,3}(?:\\.\\d{1,3}){3})\"",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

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

            List<IPAddress> ips = QueryParallel(host);
            if (ips.Count == 0)
                ips = QuerySystem(host);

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

            // 最多等待 5 秒；只要有一个返回就提前结束（给稍慢的服务留一点时间）
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(5000);
            DateTime firstSuccessDeadline = DateTime.MaxValue;
            while (DateTime.UtcNow < deadline)
            {
                lock (gate) { if (results.Count > 0) break; }
                int doneCount;
                lock (gate) { doneCount = done; }
                if (doneCount >= Providers.Length) break;
                Thread.Sleep(30);
            }
            // 若已经有结果，再等 400ms 收集其他服务的 IP，提高可选 IP 数量
            if (results.Count > 0)
            {
                firstSuccessDeadline = DateTime.UtcNow.AddMilliseconds(400);
                while (DateTime.UtcNow < firstSuccessDeadline)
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
                req.Timeout = 3500;
                req.ReadWriteTimeout = 3500;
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
