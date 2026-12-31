using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace GitHubAccel
{
    /// <summary>
    /// 本地反向代理：在本机多个回环地址（127.0.0.1、127.0.0.2 …）的 443/80 端口监听。
    /// 大部分域名 TLS 不终止：只读取 ClientHello 里的 SNI，再解析 GitHub 的真实 IP 做 TCP 直通转发。
    /// 仅图片/资源一族（*.githubusercontent.com）走本地 TLS 终结（MitmTunnel）：用内嵌证书解密后，
    /// 以不带域名 SNI 的 TLS 连 Fastly 入口 IP 并带 Host 头转发（绕开 SNI 阻断与 185.199.108-111.133 的 TCP 阻断）。
    /// 每个域名使用独立的回环 IP：浏览器只在「证书覆盖 + 解析到相同 IP」时才把不同域名的
    /// 请求合并（HTTP/2 connection coalescing）到同一条连接；独立 IP 可避免 github.com 的请求
    /// 被合并到 raw.githubusercontent.com 等 Fastly 连接上（Fastly 会返回 500 Domain Not Found）。
    /// </summary>
    public sealed class GitHubProxy
    {
        readonly Action<string> log;
        readonly List<TcpListener> listeners = new List<TcpListener>();
        readonly object listenersLock = new object();
        readonly List<TcpClient> active = new List<TcpClient>();
        readonly object activeLock = new object();
        X509Certificate2 mitmCert;
        volatile bool running;

        sealed class AcceptState
        {
            public TcpListener Listener;
            public bool Tls;
            public string Domain;
        }

        static readonly Regex HostHeader = new Regex(
            @"^Host\s*:\s*([^\r\n]+)", RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.IgnoreCase);

        public bool IsRunning { get { return running; } }

        /// <summary>设置 *.githubusercontent.com 本地 TLS 终结用的泛域名证书；未设置时这些域名仍走透传。</summary>
        public void SetMitmCertificate(X509Certificate2 cert)
        {
            mitmCert = cert;
        }

        bool IsMitmDomain(string domain)
        {
            return mitmCert != null && !string.IsNullOrEmpty(domain)
                && domain.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
        }

        public GitHubProxy(Action<string> log)
        {
            this.log = log;
            DohResolver.Log = log;
        }

        /// <summary>只在 127.0.0.1 上监听（测试/兼容用）。</summary>
        public void Start()
        {
            Start(new IPAddress[] { IPAddress.Loopback });
        }

        /// <summary>在每个给定回环 IP 的 443（TLS 直通）与 80（HTTP）端口监听。</summary>
        public void Start(IList<IPAddress> bindIps)
        {
            Start(bindIps, null);
        }

        /// <summary>在每个给定回环 IP 监听，并按序号把回环 IP 与域名对应（第 i 个回环 IP 对应 domains[i]）。</summary>
        public void Start(IList<IPAddress> bindIps, string[] domains)
        {
            if (running) return;
            if (bindIps == null || bindIps.Count == 0) bindIps = new IPAddress[] { IPAddress.Loopback };
            running = true;
            int ok443 = 0;
            int ok80 = 0;
            for (int i = 0; i < bindIps.Count; i++)
            {
                string dom = (domains != null && i < domains.Length) ? domains[i] : null;
                if (StartOne(bindIps[i], 443, true, dom)) ok443++;
                if (StartOne(bindIps[i], 80, false, dom)) ok80++;
            }
            if (ok443 == 0)
            {
                running = false;
                lock (listenersLock)
                {
                    for (int i = 0; i < listeners.Count; i++)
                    {
                        try { listeners[i].Stop(); } catch { }
                    }
                    listeners.Clear();
                }
                throw new InvalidOperationException("无法在本机回环地址监听 443 端口（可能被其他程序占用，或未以管理员身份运行）");
            }
            if (ok443 < bindIps.Count)
                Log("提示：有 " + (bindIps.Count - ok443) + " 个回环地址的 443 端口监听失败");
            Log("本地反代已启动：监听 " + ok443 + " 个回环地址的 443 端口"
                + (ok80 > 0 ? " 和 " + ok80 + " 个回环地址的 80 端口" : "（80 端口不可用，仅影响 http 跳转）"));
        }

        bool StartOne(IPAddress ip, int port, bool tls, string domain)
        {
            try
            {
                TcpListener l = new TcpListener(ip, port);
                l.Start(256);
                lock (listenersLock) { listeners.Add(l); }
                BeginAccept(l, tls, domain);
                return true;
            }
            catch (Exception ex)
            {
                if (port == 80) Log("提示：本地 80 端口监听失败（" + ip + "），仅影响 http 跳转：" + ex.Message);
                else Log("提示：本地 443 端口监听失败（" + ip + "）：" + ex.Message);
                return false;
            }
        }

        void BeginAccept(TcpListener listener, bool tls, string domain)
        {
            try
            {
                AcceptState st = new AcceptState();
                st.Listener = listener;
                st.Tls = tls;
                st.Domain = domain;
                listener.BeginAcceptTcpClient(OnAccepted, st);
            }
            catch { }
        }

        void OnAccepted(IAsyncResult ar)
        {
            AcceptState st = (AcceptState)ar.AsyncState;
            TcpClient client = null;
            try { client = st.Listener.EndAcceptTcpClient(ar); }
            catch { }
            if (client != null)
            {
                if (running)
                {
                    // 每条连接用独立线程处理，不能交给线程池：Relay 会阻塞到连接关闭，
                    // 而浏览器的 HTTP/2 长连接会一直保持，线程池线程会被逐个占满，
                    // 后加载的图片等请求只能排队，表现为页面能开但图片打叉。
                    lock (activeLock) { active.Add(client); }
                    ThreadStart work;
                    if (st.Tls && IsMitmDomain(st.Domain))
                    {
                        string dom = st.Domain;
                        work = delegate { try { HandleMitm(client, dom); } finally { Untrack(client); } };
                    }
                    else if (st.Tls) work = delegate { try { HandleTls(client); } finally { Untrack(client); } };
                    else work = delegate { try { HandleHttp(client); } finally { Untrack(client); } };
                    Thread t = new Thread(work, 256 * 1024);
                    t.IsBackground = true;
                    t.Start();
                }
                else
                {
                    CloseQuietly(client);
                }
            }
            if (running) BeginAccept(st.Listener, st.Tls, st.Domain);
        }

        void Untrack(TcpClient client)
        {
            lock (activeLock) { active.Remove(client); }
        }

        void HandleMitm(TcpClient client, string host)
        {
            MitmTunnel.Run(client, host, mitmCert, log);
        }

        public void Stop()
        {
            if (!running) return;
            running = false;
            lock (listenersLock)
            {
                for (int i = 0; i < listeners.Count; i++)
                {
                    try { listeners[i].Stop(); } catch { }
                }
                listeners.Clear();
            }
            // 主动关闭已建立的浏览器连接，停止后不会有残留长连接继续占用上游连接
            List<TcpClient> snapshot;
            lock (activeLock)
            {
                snapshot = new List<TcpClient>(active);
                active.Clear();
            }
            for (int i = 0; i < snapshot.Count; i++)
            {
                try { snapshot[i].Close(); } catch { }
            }
            Log("本地反代已停止");
        }

        /// <summary>
        /// 透传域名的 TLS 处理：读完 ClientHello 后，不再以「TCP 先连上」为准，
        /// 而是把缓存的 ClientHello 同时发给最多 6 个候选 IP（滑动窗口：谁失败就立刻补下一个候选，整张候选表一轮试完），
        /// 谁先回出第一段数据（ServerHello）谁胜出；TCP 能连但 TLS 一直不回/被重置的 IP 会被跳过并冷却 90 秒。
        /// </summary>
        void HandleTls(TcpClient client)
        {
            TcpClient target = null;
            NetworkStream ts = null;
            try
            {
                client.NoDelay = true;
                NetworkStream cs = client.GetStream();
                cs.ReadTimeout = 8000;

                byte[] buf = new byte[16384];
                int len = 0;
                string host = null;
                bool parsed = false;
                while (len < buf.Length)
                {
                    int n;
                    try { n = cs.Read(buf, len, buf.Length - len); }
                    catch { break; }
                    if (n <= 0) break;
                    len += n;
                    int needed;
                    if (SniParser.TryParse(buf, len, out host, out needed)) { parsed = true; break; }
                    if (needed > buf.Length) break;
                }

                if (!parsed || string.IsNullOrEmpty(host))
                {
                    CloseQuietly(client);
                    return;
                }

                TlsRaceWinner win = null;
                for (int attempt = 0; attempt < 2 && win == null; attempt++)
                {
                    List<IPAddress> ips;
                    if (attempt == 0)
                    {
                        ips = DohResolver.Resolve(host);
                    }
                    else
                    {
                        // 重试不再同步等 DoH 之后的 HEAD 探测（最多会额外等 1~3 秒）：
                        // 直接拿「DoH + 种子」的完整候选开始 TLS 竞速，探测校验放到后台补做并回写缓存。
                        Log("重试：重新解析 " + host + " 的候选并直接竞速（不等探测）");
                        ips = DohResolver.ResolveForRetry(host);
                    }
                    if (ips == null || ips.Count == 0)
                    {
                        if (attempt == 0) continue;
                        Log("DNS 解析失败：" + host);
                        break;
                    }
                    List<IPAddress> candidates = SelectTlsCandidates(host, ips);
                    win = RaceTlsStart(host, candidates, buf, len);
                }
                if (win == null)
                {
                    // 两轮竞速都失败：清掉该域名缓存，下次请求重新解析，避免继续用已经失效的候选
                    DohResolver.Invalidate(host);
                    Log("连接失败（TLS 无响应）：" + host + ":443");
                    CloseQuietly(client);
                    return;
                }

                target = win.Client;
                ts = win.Stream;
                MarkGood(BadKey(host, win.Ip));
                try { DohResolver.RecordSuccess(host, win.Ip); } catch { }

                cs.ReadTimeout = 10000;
                ts.ReadTimeout = 10000;
                try
                {
                    cs.Write(win.First, 0, win.FirstLen);
                    cs.Flush();
                }
                catch
                {
                    CloseQuietly(target);
                    CloseQuietly(client);
                    return;
                }
                Relay(client, cs, target, ts);
            }
            catch (Exception ex)
            {
                Log("TLS 转发异常：" + ex.Message);
            }
            finally
            {
                CloseQuietly(target);
                CloseQuietly(client);
            }
        }

        sealed class TlsRaceWinner
        {
            public TcpClient Client;
            public NetworkStream Stream;
            public byte[] First;
            public int FirstLen;
            public IPAddress Ip;
            public long ElapsedMs;
        }

        void HandleHttp(object state)
        {
            TcpClient client = (TcpClient)state;
            try
            {
                client.NoDelay = true;
                NetworkStream cs = client.GetStream();
                cs.ReadTimeout = 5000;

                byte[] buf = new byte[16384];
                int len = 0;
                bool headerEnd = false;
                while (len < buf.Length)
                {
                    int n;
                    try { n = cs.Read(buf, len, buf.Length - len); }
                    catch { break; }
                    if (n <= 0) break;
                    len += n;
                    string head = Encoding.ASCII.GetString(buf, 0, len);
                    if (head.IndexOf("\r\n\r\n", StringComparison.Ordinal) >= 0) { headerEnd = true; break; }
                }
                if (!headerEnd)
                {
                    CloseQuietly(client);
                    return;
                }

                string headerText = Encoding.ASCII.GetString(buf, 0, len);
                Match m = HostHeader.Match(headerText);
                if (!m.Success)
                {
                    CloseQuietly(client);
                    return;
                }
                string host = m.Groups[1].Value.Trim();
                int colon = host.IndexOf(':');
                if (colon > 0) host = host.Substring(0, colon);
                host = host.ToLowerInvariant();

                TcpClient target = ConnectWithRetry(host, 80);
                if (target == null)
                {
                    CloseQuietly(client);
                    return;
                }

                try
                {
                    cs.ReadTimeout = Timeout.Infinite;
                    target.NoDelay = true;
                    NetworkStream ts = target.GetStream();
                    ts.Write(buf, 0, len);
                    ts.Flush();
                    Relay(client, cs, target, ts);
                }
                finally
                {
                    CloseQuietly(target);
                    CloseQuietly(client);
                }
            }
            catch (Exception ex)
            {
                Log("HTTP 转发异常：" + ex.Message);
                CloseQuietly(client);
            }
        }

        // ===== TLS 首字节竞速 =====
        const int ConnectTimeoutPerIpMs = 2000;
        const int FirstByteTimeoutMs = 2600;
        const int TlsWaveSize = 6;
        const int BadIpSeconds = 90;

        static readonly object badLock = new object();
        static readonly Dictionary<string, DateTime> badUntil =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        static string BadKey(string host, IPAddress ip) { return host + "|" + ip; }

        static bool IsBadNow(string key)
        {
            lock (badLock)
            {
                DateTime t;
                return badUntil.TryGetValue(key, out t) && t > DateTime.UtcNow;
            }
        }

        static void MarkBad(string key)
        {
            lock (badLock)
            {
                badUntil[key] = DateTime.UtcNow.AddSeconds(BadIpSeconds);
                // 极端情况下防止字典无限增长；清空后重新学习即可
                if (badUntil.Count > 512) badUntil.Clear();
            }
        }

        static void MarkGood(string key)
        {
            lock (badLock) { badUntil.Remove(key); }
        }

        /// <summary>
        /// 未冷却的候选排前面，冷却中的排后面兜底（不丢弃）；不再截断到 6 个，
        /// 交给 RaceTlsStart 的滑动窗口按顺序把整张候选表在一轮内试完。
        /// </summary>
        static List<IPAddress> SelectTlsCandidates(string host, List<IPAddress> ips)
        {
            List<IPAddress> good = new List<IPAddress>();
            List<IPAddress> bad = new List<IPAddress>();
            for (int i = 0; i < ips.Count; i++)
            {
                if (IsBadNow(BadKey(host, ips[i]))) bad.Add(ips[i]);
                else good.Add(ips[i]);
            }
            List<IPAddress> result = new List<IPAddress>(good);
            result.AddRange(bad);
            return result;
        }

        /// <summary>
        /// 把 ClientHello 同时发给最多 TlsWaveSize 个候选 IP（滑动窗口）：谁先回出字节（ServerHello）谁胜出；
        /// 某个候选失败（TCP 超时 / 连接被重置 / TLS 无响应）会立刻腾出窗口去试下一个候选，
        /// 整张候选表在一轮内试完，不再像旧版只试前 6 个就结束。
        /// 全部候选在 2+2.6 秒内都没有响应则返回 null，由调用方重试或报错。
        /// 失败的 IP 记入 90 秒冷却；期间成功过的 IP 一票恢复。
        /// </summary>
        TlsRaceWinner RaceTlsStart(string host, List<IPAddress> candidates, byte[] hello, int helloLen)
        {
            if (candidates == null || candidates.Count == 0) return null;
            object gate = new object();
            TlsRaceWinner winner = null;
            bool abandoned = false;
            int next = -1;
            int finished = 0;
            int failedSnapshot = 0;
            string failSnapshot = "";
            DateTime start = DateTime.UtcNow;
            int workers = Math.Min(TlsWaveSize, candidates.Count);
            using (ManualResetEvent doneEvent = new ManualResetEvent(false))
            {
                for (int w = 0; w < workers; w++)
                {
                    Thread t = new Thread(delegate()
                    {
                        while (true)
                        {
                            int idx = Interlocked.Increment(ref next);
                            if (idx >= candidates.Count) break;
                            lock (gate)
                            {
                                if (winner != null || abandoned) break;
                            }
                            IPAddress ip = candidates[idx];
                            TcpClient c = null;
                            NetworkStream ns = null;
                            byte[] first = null;
                            string fail = null;
                            try
                            {
                                c = new TcpClient(ip.AddressFamily);
                                IAsyncResult ar = c.BeginConnect(ip, 443, null, null);
                                if (!ar.AsyncWaitHandle.WaitOne(ConnectTimeoutPerIpMs, false)) fail = "TCP 超时";
                                else
                                {
                                    c.EndConnect(ar);
                                    c.NoDelay = true;
                                    ns = c.GetStream();
                                    ns.WriteTimeout = 2000;
                                    ns.Write(hello, 0, helloLen);
                                    ns.Flush();
                                    ns.ReadTimeout = FirstByteTimeoutMs;
                                    byte[] tmp = new byte[8192];
                                    int k = ns.Read(tmp, 0, tmp.Length);
                                    if (k > 0)
                                    {
                                        first = new byte[k];
                                        Buffer.BlockCopy(tmp, 0, first, 0, k);
                                    }
                                    else fail = "对端关闭";
                                }
                            }
                            catch (IOException ex)
                            {
                                SocketException se = ex.InnerException as SocketException;
                                fail = (se != null && se.SocketErrorCode == SocketError.TimedOut) ? "TLS 无响应" : "连接被重置";
                            }
                            catch (Exception ex) { fail = ex.Message; }

                            bool isWinner = false;
                            lock (gate)
                            {
                                if (first != null && winner == null && !abandoned)
                                {
                                    TlsRaceWinner tw = new TlsRaceWinner();
                                    tw.Client = c;
                                    tw.Stream = ns;
                                    tw.First = first;
                                    tw.FirstLen = first.Length;
                                    tw.Ip = ip;
                                    tw.ElapsedMs = (long)(DateTime.UtcNow - start).TotalMilliseconds;
                                    winner = tw;
                                    isWinner = true;
                                    try { doneEvent.Set(); } catch { }
                                }
                                else if (fail != null)
                                {
                                    failedSnapshot++;
                                    MarkBad(BadKey(host, ip));
                                    if (failSnapshot.Length < 160)
                                        failSnapshot += (failSnapshot.Length > 0 ? "、" : "") + ip + "(" + fail + ")";
                                }
                            }
                            if (!isWinner && c != null) { try { c.Close(); } catch { } }
                            if (isWinner) break;
                            lock (gate)
                            {
                                if (winner != null || abandoned) break;
                            }
                        }
                        lock (gate)
                        {
                            finished++;
                            if (finished >= workers && winner == null)
                            {
                                try { doneEvent.Set(); } catch { }
                            }
                        }
                    });
                    t.IsBackground = true;
                    t.Start();
                }
                doneEvent.WaitOne(ConnectTimeoutPerIpMs + FirstByteTimeoutMs + 700, false);
                lock (gate)
                {
                    if (winner == null) abandoned = true;
                }
            }
            TlsRaceWinner result = winner;
            if (result != null)
            {
                MarkGood(BadKey(host, result.Ip));
                if (failedSnapshot > 0)
                    Log("TLS 候选无响应（" + host + "）：跳过 " + failedSnapshot + " 个"
                        + (failSnapshot.Length > 0 ? "[" + failSnapshot + "]" : "")
                        + "，改用 " + result.Ip + "（" + result.ElapsedMs + " ms）");
                else if (result.ElapsedMs > 1500)
                    Log("TLS 上游响应慢（" + host + "）：" + result.Ip + " 首字节 " + result.ElapsedMs + " ms");
            }
            return result;
        }

        /// <summary>浏览器连接在两个方向都没有数据超过 75 秒才回收；单向空闲不会半关连接。</summary>
        const int IdleTimeoutMs = 75000;

        sealed class RelayState
        {
            public long LastTicks;
        }

        /// <summary>双向转发；不做 TLS 解密，原样透传字节。空闲超时（两个方向都无流量）后整体关闭。</summary>
        static void Relay(TcpClient a, NetworkStream sa, TcpClient b, NetworkStream sb)
        {
            RelayState st = new RelayState();
            st.LastTicks = DateTime.UtcNow.Ticks;
            try { sa.ReadTimeout = 10000; } catch { }
            try { sb.ReadTimeout = 10000; } catch { }
            try { sa.WriteTimeout = 15000; } catch { }
            try { sb.WriteTimeout = 15000; } catch { }

            bool[] upIdle = new bool[1];
            Thread up = new Thread(delegate()
            {
                upIdle[0] = Pump(sa, sb, st);
                if (!upIdle[0]) { try { b.Client.Shutdown(SocketShutdown.Send); } catch { } }
            });
            up.IsBackground = true;
            up.Start();

            bool downIdle = Pump(sb, sa, st);
            if (downIdle || upIdle[0])
            {
                // 空闲回收：直接关闭两端，让浏览器立刻收到断开并重建连接
                CloseQuietly(a);
                CloseQuietly(b);
            }
            else
            {
                try { a.Client.Shutdown(SocketShutdown.Send); } catch { }
            }
            up.Join(10000);
        }

        /// <summary>单向搬运；返回 true 表示因双向空闲超过 IdleTimeoutMs 而退出。</summary>
        static bool Pump(Stream src, Stream dst, RelayState st)
        {
            byte[] buffer = new byte[16384];
            long idleTicks = TimeSpan.FromMilliseconds(IdleTimeoutMs).Ticks;
            try
            {
                while (true)
                {
                    int n;
                    try { n = src.Read(buffer, 0, buffer.Length); }
                    catch (IOException ex)
                    {
                        SocketException se = ex.InnerException as SocketException;
                        if (se != null && se.SocketErrorCode == SocketError.TimedOut)
                        {
                            if (DateTime.UtcNow.Ticks - Interlocked.Read(ref st.LastTicks) > idleTicks) return true;
                            continue;
                        }
                        break;
                    }
                    if (n <= 0) break;
                    Interlocked.Exchange(ref st.LastTicks, DateTime.UtcNow.Ticks);
                    dst.Write(buffer, 0, n);
                }
            }
            catch { }
            try { dst.Flush(); } catch { }
            return false;
        }

        /// <summary>
        /// 解析域名后，把所有候选 IP 同时发起连接（并发竞速），最先连上的胜出，其余关闭。
        /// 单个 IP 连不上或 6 秒内没连上都不影响其他 IP；全部失败则清缓存重解析再试一轮。
        /// </summary>
        TcpClient ConnectWithRetry(string host, int port)
        {
            string tried = "";
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (attempt == 1)
                {
                    // 只清该域名的缓存，不能清全部（否则一个域名失败会让所有域名重新解析，页面整页卡几秒）
                    DohResolver.Invalidate(host);
                    Log("重试：清除 " + host + " 的解析缓存后重新解析");
                }
                List<IPAddress> ips = DohResolver.Resolve(host);
                if (ips.Count == 0)
                {
                    if (attempt == 0) continue;
                    Log("DNS 解析失败：" + host);
                    return null;
                }
                int limit = Math.Min(ips.Count, 12);
                List<IPAddress> candidates = ips.GetRange(0, limit);
                // 第一轮 4 秒、重试轮 5 秒：候选 IP 并行竞速，连得上的通常 1 秒内就胜出；
                // 等满更久只会让页面白等，尽早失败才能尽快换一轮新解析结果。
                TcpClient c = ConnectRace(candidates, port, attempt == 0 ? 4000 : 5000);
                if (c != null)
                {
                    try
                    {
                        IPEndPoint ep = (IPEndPoint)c.Client.RemoteEndPoint;
                        DohResolver.RecordSuccess(host, ep.Address);
                        if (attempt == 1) Log("重试连接成功：" + host + " -> " + ep.Address);
                    }
                    catch { }
                    return c;
                }
                tried = FormatIps(candidates);
                Log("连接失败：" + host + ":" + port + "（本轮 " + candidates.Count + " 个 IP 均未连上：" + tried + "）");
            }
            Log("连接超时：" + host + ":" + port + "（已尝试全部解析到的 IP：" + tried + "）");
            return null;
        }

        /// <summary>并发连接多个 IP，返回第一个成功建立的连接；超时或全部失败返回 null。</summary>
        static TcpClient ConnectRace(List<IPAddress> ips, int port, int timeoutMs)
        {
            object gate = new object();
            List<TcpClient> clients = new List<TcpClient>();
            TcpClient winner = null;
            int pending = ips.Count;
            if (pending == 0) return null;

            using (ManualResetEvent done = new ManualResetEvent(false))
            {
                for (int i = 0; i < ips.Count; i++)
                {
                    TcpClient c = null;
                    try { c = new TcpClient(ips[i].AddressFamily); }
                    catch { lock (gate) { pending--; } continue; }

                    lock (gate) { clients.Add(c); }
                    try
                    {
                        c.BeginConnect(ips[i], port, delegate(IAsyncResult ar)
                        {
                            bool ok = false;
                            try { c.EndConnect(ar); ok = true; }
                            catch { }
                            lock (gate)
                            {
                                pending--;
                                if (ok && winner == null)
                                {
                                    winner = c;
                                    try { done.Set(); } catch { }
                                }
                                else if (pending <= 0 && winner == null)
                                {
                                    try { done.Set(); } catch { }
                                }
                            }
                        }, null);
                    }
                    catch
                    {
                        lock (gate) { pending--; }
                        try { c.Close(); } catch { }
                    }
                }

                lock (gate)
                {
                    if (winner == null && pending <= 0) done.Set();
                }
                done.WaitOne(timeoutMs, false);

                TcpClient result;
                lock (gate)
                {
                    result = winner;
                    winner = null;
                    for (int i = 0; i < clients.Count; i++)
                    {
                        if (!object.ReferenceEquals(clients[i], result))
                        {
                            try { clients[i].Close(); } catch { }
                        }
                    }
                }
                return result;
            }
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

        static void CloseQuietly(TcpClient c)
        {
            try { if (c != null) c.Close(); } catch { }
        }

        void Log(string msg)
        {
            if (log != null) log(msg);
        }
    }
}
