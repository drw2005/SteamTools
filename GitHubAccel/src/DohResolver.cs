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
        static readonly HashSet<string> refreshing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static DohResolver()
        {
            try
            {
                // TLS 1.2；Win7 需要系统已启用 TLS1.2（KB3140245 / 安装 .NET 4.5+）
                ServicePointManager.SecurityProtocol =
                    (SecurityProtocolType)((int)SecurityProtocolType.Tls11 | 3072);
                ServicePointManager.Expect100Continue = false;
                ServicePointManager.DefaultConnectionLimit = 64;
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

        /// <summary>
        /// 取缓存：有旧结果就先返回旧结果（即使已过期），过期时在后台异步刷新，
        /// 避免缓存到期那一刻的请求同步等待 DoH + 探测而卡住几秒。
        /// </summary>
        static List<IPAddress> TryGetCached(string host)
        {
            lock (cacheLock)
            {
                Entry e;
                if (cache.TryGetValue(host, out e) && e.Ips.Count > 0)
                {
                    if (DateTime.UtcNow >= e.ExpireUtc)
                        StartRefreshLocked(host);
                    return new List<IPAddress>(e.Ips);
                }
            }
            return null;
        }

        /// <summary>在持有 cacheLock 时调用：启动后台刷新线程（同一域名只允许一个刷新在跑）。</summary>
        static void StartRefreshLocked(string host)
        {
            if (refreshing.Contains(host)) return;
            refreshing.Add(host);
            string h = host;
            Thread t = new Thread(delegate()
            {
                try
                {
                    lock (GateFor(h))
                    {
                        Entry old;
                        lock (cacheLock) { cache.TryGetValue(h, out old); }
                        if (old != null && old.Ips.Count > 0 && DateTime.UtcNow < old.ExpireUtc)
                            return; // 已经被别的线程刷新过
                        ResolveCore(h, old);
                    }
                }
                catch { }
                finally
                {
                    lock (cacheLock) { refreshing.Remove(h); }
                }
            });
            t.IsBackground = true;
            t.Start();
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
                return ResolveCore(host, null);
            }
        }

        // 定时保鲜：加速期间每隔一段时间检查所有域名的解析缓存，快到期就在后台提前刷新，
        // 这样空闲一段时间后再访问，用的也是新鲜 IP，不会撞上「缓存刚过期 + 旧 IP 已失效」而卡几秒。
        static Timer keepFreshTimer;
        static string[] keepFreshHosts;
        static readonly object keepFreshLock = new object();
        static int keepFreshBusy;
        static int keepFreshAlive;

        public static void StartKeepFresh(string[] hosts, int intervalMs)
        {
            lock (keepFreshLock)
            {
                if (keepFreshTimer != null)
                {
                    try { keepFreshTimer.Dispose(); } catch { }
                    keepFreshTimer = null;
                }
                if (hosts == null || hosts.Length == 0) return;
                List<string> hs = new List<string>();
                for (int i = 0; i < hosts.Length; i++)
                {
                    if (!string.IsNullOrEmpty(hosts[i]) && !ContainsHost(hs, hosts[i])) hs.Add(hosts[i]);
                }
                if (hs.Count == 0) return;
                keepFreshHosts = hs.ToArray();
                keepFreshTimer = new Timer(delegate { KeepFreshTick(); }, null, intervalMs, intervalMs);
            }
        }

        public static void StopKeepFresh()
        {
            lock (keepFreshLock)
            {
                if (keepFreshTimer != null)
                {
                    try { keepFreshTimer.Dispose(); } catch { }
                    keepFreshTimer = null;
                }
                keepFreshHosts = null;
            }
        }

        static void KeepFreshTick()
        {
            string[] hosts;
            lock (keepFreshLock) { hosts = keepFreshHosts; }
            if (hosts == null || hosts.Length == 0) return;

            // 只刷新「剩余有效期不足 10 分钟」或还没有结果的域名；纯内存检查，开销很小
            List<string> todo = new List<string>();
            DateTime now = DateTime.UtcNow;
            lock (cacheLock)
            {
                for (int i = 0; i < hosts.Length; i++)
                {
                    Entry e;
                    if (!cache.TryGetValue(hosts[i], out e) || e.Ips.Count == 0
                        || e.ExpireUtc - now < TimeSpan.FromMinutes(10))
                        todo.Add(hosts[i]);
                }
            }
            if (todo.Count == 0) return;

            // 上一轮保鲜刷新还没结束就跳过本次，避免网络极慢时线程和探测任务堆积
            if (Interlocked.CompareExchange(ref keepFreshBusy, 1, 0) != 0) return;

            int next = -1;
            int workers = Math.Min(2, todo.Count);
            Interlocked.Exchange(ref keepFreshAlive, workers);
            for (int w = 0; w < workers; w++)
            {
                Thread t = new Thread(delegate()
                {
                    try
                    {
                        while (true)
                        {
                            int idx = Interlocked.Increment(ref next);
                            if (idx >= todo.Count) break;
                            string h = todo[idx];
                            try
                            {
                                lock (GateFor(h))
                                {
                                    Entry old;
                                    bool fresh;
                                    lock (cacheLock)
                                    {
                                        Entry e;
                                        fresh = cache.TryGetValue(h, out e) && e.Ips.Count > 0
                                            && e.ExpireUtc - DateTime.UtcNow >= TimeSpan.FromMinutes(10);
                                        cache.TryGetValue(h, out old);
                                    }
                                    if (!fresh) ResolveCore(h, old);
                                }
                            }
                            catch { }
                        }
                    }
                    finally
                    {
                        // 最后一个保鲜线程结束时复位忙标志；线程全部退出，不常驻
                        if (Interlocked.Decrement(ref keepFreshAlive) <= 0)
                            Interlocked.Exchange(ref keepFreshBusy, 0);
                    }
                });
                t.IsBackground = true;
                t.Start();
            }
        }

        /// <summary>
        /// 后台预热：启动加速后提前解析所有加速域名，第一次点开页面时直接命中缓存，不再现场等 DoH/探测。
        /// </summary>
        public static void Prewarm(string[] hosts)
        {
            if (hosts == null || hosts.Length == 0) return;
            List<string> todo = new List<string>();
            lock (cacheLock)
            {
                for (int i = 0; i < hosts.Length; i++)
                {
                    string h = hosts[i];
                    if (string.IsNullOrEmpty(h)) continue;
                    Entry e;
                    if (!cache.TryGetValue(h, out e) || e.Ips.Count == 0 || DateTime.UtcNow >= e.ExpireUtc)
                    {
                        if (!ContainsHost(todo, h)) todo.Add(h);
                    }
                }
            }
            if (todo.Count == 0) return;
            LogLine("后台预热解析 " + todo.Count + " 个域名（不阻塞界面和浏览）");
            int next = -1;
            int workers = Math.Min(4, todo.Count);
            for (int w = 0; w < workers; w++)
            {
                Thread t = new Thread(delegate()
                {
                    while (true)
                    {
                        int idx = Interlocked.Increment(ref next);
                        if (idx >= todo.Count) break;
                        string h = todo[idx];
                        try
                        {
                            lock (GateFor(h))
                            {
                                Entry old;
                                bool fresh = false;
                                lock (cacheLock)
                                {
                                    Entry e;
                                    fresh = cache.TryGetValue(h, out e) && e.Ips.Count > 0 && DateTime.UtcNow < e.ExpireUtc;
                                    cache.TryGetValue(h, out old);
                                }
                                if (!fresh) ResolveCore(h, old);
                            }
                        }
                        catch { }
                    }
                });
                t.IsBackground = true;
                t.Start();
            }
        }

        static bool ContainsHost(List<string> list, string host)
        {
            for (int i = 0; i < list.Count; i++)
                if (string.Equals(list[i], host, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>收集候选 IP：并行 DoH + 域名种子 + 硬过滤（不做 HEAD 探测）。</summary>
        static List<IPAddress> Gather(string host, out int dohCount, out string[] seeds, out List<IPAddress> rejected)
        {
            List<IPAddress> dohIps = QueryParallel(host);
            List<IPAddress> ips = new List<IPAddress>();
            AddUnique(ips, dohIps);
            dohCount = ips.Count;
            seeds = SeedIps(host);
            AddUnique(ips, seeds);

            if (ips.Count == 0)
                ips = QuerySystem(host);

            rejected = new List<IPAddress>();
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
            return ips;
        }

        // 合并后候选上限：防止旧缓存里失效 IP 越攒越多
        const int MaxCandidates = 16;

        static List<IPAddress> ResolveCore(string host, Entry previous)
        {
            int dohCount;
            string[] seeds;
            List<IPAddress> rejected;
            List<IPAddress> ips = Gather(host, out dohCount, out seeds, out rejected);

            if (ips.Count > 0 && NeedsProbe(host))
            {
                int unknownCount;
                ips = Validate(host, ips, rejected, out unknownCount);
            }

            // 刷新失败时保留上次可用结果，短时间后重试，避免把可用缓存覆盖成空
            if (ips.Count == 0 && previous != null && previous.Ips.Count > 0)
            {
                LogLine("刷新解析失败，沿用上次结果：" + host + " -> " + FormatIps(previous.Ips));
                KeepPrevious(host, previous.Ips, 30);
                return new List<IPAddress>(previous.Ips);
            }

            LogLine("DNS 解析：" + host + " -> " + FormatIps(ips)
                + "（DoH " + dohCount + " 个，种子 " + seeds.Length + " 个"
                + (rejected.Count > 0 ? "，剔除 " + rejected.Count + " 个错误节点：" + FormatIps(rejected) : "") + "）");

            return StoreMerged(host, ips, previous);
        }

        /// <summary>
        /// 本次结果与上一次缓存合并写入：本次校验通过的排前面，上次可用过的 IP 保留在后面当备选，
        /// 不会因为某次刷新恰好只测出 1 个节点就把其它可用 IP 全丢掉。
        /// </summary>
        static List<IPAddress> StoreMerged(string host, List<IPAddress> fresh, Entry previous)
        {
            List<IPAddress> merged = new List<IPAddress>();
            AddUnique(merged, fresh);
            if (previous != null && previous.Ips != null)
                AddUnique(merged, previous.Ips);
            if (merged.Count > MaxCandidates)
                merged.RemoveRange(MaxCandidates, merged.Count - MaxCandidates);

            lock (cacheLock)
            {
                Entry ne = new Entry();
                ne.Ips = new List<IPAddress>(merged);
                // 正结果缓存 30 分钟（到期后台刷新，不阻塞请求）；失败结果 20 秒后重试
                ne.ExpireUtc = DateTime.UtcNow.AddSeconds(merged.Count > 0 ? 1800 : 20);
                cache[host] = ne;
            }
            return new List<IPAddress>(merged);
        }

        /// <summary>
        /// 重试路径专用：不等同步探测，立刻返回「DoH + 种子」的完整候选（硬过滤后），让调用方马上开始 TLS 竞速；
        /// 同时在后台补做 Validate 并把校验后的结果合并写回缓存。重试时不必再等 1~3 秒的 HEAD 探测。
        /// </summary>
        public static List<IPAddress> ResolveForRetry(string host)
        {
            if (string.IsNullOrEmpty(host)) return new List<IPAddress>();
            int dohCount;
            string[] seeds;
            List<IPAddress> rejected;
            List<IPAddress> quick = Gather(host, out dohCount, out seeds, out rejected);
            List<IPAddress> snapshot = new List<IPAddress>(quick);
            if (snapshot.Count == 0) return snapshot;

            Entry previous;
            lock (cacheLock) { cache.TryGetValue(host, out previous); }

            string h = host;
            Thread t = new Thread(delegate()
            {
                try
                {
                    lock (GateFor(h))
                    {
                        List<IPAddress> validated = snapshot;
                        if (NeedsProbe(h))
                        {
                            int unknownCount;
                            validated = Validate(h, snapshot, rejected, out unknownCount);
                        }
                        if (validated.Count == 0)
                        {
                            if (previous != null && previous.Ips.Count > 0) KeepPrevious(h, previous.Ips, 30);
                            return;
                        }
                        Entry prev;
                        lock (cacheLock) { cache.TryGetValue(h, out prev); }
                        LogLine("DNS 解析：" + h + " -> " + FormatIps(validated)
                            + "（DoH " + dohCount + " 个，种子 " + seeds.Length + " 个"
                            + (rejected.Count > 0 ? "，剔除 " + rejected.Count + " 个错误节点：" + FormatIps(rejected) : "") + "）");
                        StoreMerged(h, validated, prev);
                    }
                }
                catch { }
            });
            t.IsBackground = true;
            t.Start();
            return snapshot;
        }

        static void KeepPrevious(string host, List<IPAddress> ips, int seconds)
        {
            lock (cacheLock)
            {
                Entry keep = new Entry();
                keep.Ips = new List<IPAddress>(ips);
                keep.ExpireUtc = DateTime.UtcNow.AddSeconds(seconds);
                cache[host] = keep;
            }
        }

        /// <summary>只清除指定域名的缓存（重试时用，避免一个域名失败把其他域名的缓存也清掉）。</summary>
        public static void Invalidate(string host)
        {
            if (string.IsNullOrEmpty(host)) return;
            lock (cacheLock) { cache.Remove(host); }
        }

        /// <summary>记录实际连接成功的 IP，把它挪到候选列表最前面，下次优先使用。</summary>
        public static void RecordSuccess(string host, IPAddress ip)
        {
            if (string.IsNullOrEmpty(host) || ip == null) return;
            lock (cacheLock)
            {
                Entry e;
                if (!cache.TryGetValue(host, out e) || e.Ips == null || e.Ips.Count == 0) return;
                int idx = -1;
                for (int i = 0; i < e.Ips.Count; i++)
                {
                    if (e.Ips[i].Equals(ip)) { idx = i; break; }
                }
                if (idx > 0)
                {
                    e.Ips.RemoveAt(idx);
                    e.Ips.Insert(0, ip);
                }
            }
        }

        /// <summary>清空全部缓存（保留给手动刷新场景）。</summary>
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
        /// 并行探测候选 IP。返回顺序：已验证可用的（按探测耗时从快到慢）在前，无法判定的（Unknown，未测完或探测失败）
        /// 接在后面当备选；明确错误节点（Wrong）剔除。有 Good 时不再丢掉 Unknown——它们只是没来得及确认，
        /// 后端 TLS 竞速会真正筛一遍，留着比丢掉更抗单点失效。
        /// </summary>
        static List<IPAddress> Validate(string host, List<IPAddress> ips, List<IPAddress> rejected, out int unknownCount)
        {
            int count = ips.Count;
            int[] results = new int[count];
            int[] latency = new int[count];
            for (int i = 0; i < count; i++) results[i] = 1;
            object gate = new object();
            int done = 0;
            ManualResetEvent firstGood = new ManualResetEvent(false);
            ManualResetEvent allDone = new ManualResetEvent(false);
            for (int i = 0; i < count; i++)
            {
                int idx = i;
                Thread t = new Thread(delegate()
                {
                    int r;
                    int ms = 0;
                    try { r = ProbeServerTimed(ips[idx], host, out ms); }
                    catch { r = 1; }
                    lock (gate)
                    {
                        results[idx] = r;
                        latency[idx] = ms;
                        done++;
                        if (r == 0) { try { firstGood.Set(); } catch { } }
                        if (done >= count) { try { allDone.Set(); } catch { } }
                    }
                });
                t.IsBackground = true;
                t.Start();
            }
            // 等第一个可用节点最多 4.2 秒；出现后最多再等 1.2 秒收集其它节点（刷新多在后台跑，多等这一会不占请求路径），
            // 避免旧版只等 250ms 时把大多数可用节点当成 Unknown 丢掉、候选表缩水到只剩 1 个 IP。
            WaitHandle.WaitAny(new WaitHandle[] { firstGood, allDone }, 4200);
            if (firstGood.WaitOne(0)) allDone.WaitOne(1200);

            List<int> goodIdx = new List<int>();
            List<IPAddress> unknown = new List<IPAddress>();
            lock (gate)
            {
                for (int i = 0; i < count; i++)
                {
                    if (results[i] == 0) goodIdx.Add(i);
                    else if (results[i] == 2) rejected.Add(ips[i]);
                    else unknown.Add(ips[i]);
                }
            }
            // 可用的按探测耗时从快到慢排：最快的优先给竞速（旧版只按 DoH/种子顺序排）
            goodIdx.Sort(delegate(int a, int b)
            {
                int c = latency[a].CompareTo(latency[b]);
                return c != 0 ? c : a.CompareTo(b);
            });

            List<IPAddress> result = new List<IPAddress>();
            for (int i = 0; i < goodIdx.Count; i++) result.Add(ips[goodIdx[i]]);
            unknownCount = unknown.Count;
            result.AddRange(unknown);
            return result;
        }

        /// <summary>0=Good，1=Unknown（无法判定），2=Wrong（明确不是该域名的节点）。</summary>
        static int ProbeServer(IPAddress ip, string host)
        {
            int ms;
            return ProbeServerTimed(ip, host, out ms);
        }

        /// <summary>同 ProbeServer，额外返回本次探测耗时（毫秒）。</summary>
        static int ProbeServerTimed(IPAddress ip, string host, out int elapsedMs)
        {
            DateTime t0 = DateTime.UtcNow;
            elapsedMs = 0;
            TcpClient c = null;
            try
            {
                c = new TcpClient(ip.AddressFamily);
                IAsyncResult ar = c.BeginConnect(ip, 443, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(2000, false)) return 1;
                c.EndConnect(ar);
                c.ReceiveTimeout = 2000;
                c.SendTimeout = 2000;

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
            finally
            {
                elapsedMs = (int)(DateTime.UtcNow - t0).TotalMilliseconds;
                try { if (c != null) c.Close(); } catch { }
            }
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

            // 任一节点返回即可，最多再等 120ms 收集其他节点；总等待上限 2 秒
            DateTime start = DateTime.UtcNow;
            while ((DateTime.UtcNow - start).TotalMilliseconds < 2000)
            {
                int doneNow, resCount;
                lock (gate) { doneNow = done; resCount = results.Count; }
                if (doneNow >= Providers.Length) break;
                if (resCount > 0) break;
                Thread.Sleep(15);
            }
            if (results.Count > 0)
            {
                DateTime extra = DateTime.UtcNow.AddMilliseconds(120);
                while (DateTime.UtcNow < extra)
                {
                    int doneCount2;
                    lock (gate) { doneCount2 = done; }
                    if (doneCount2 >= Providers.Length) break;
                    Thread.Sleep(15);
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
                req.Timeout = 2000;
                req.ReadWriteTimeout = 2000;
                req.Proxy = null; // 直连 DoH 节点，避免走系统代理或自动检测拖慢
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
