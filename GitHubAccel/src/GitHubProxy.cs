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
    /// 本地反向代理：监听 127.0.0.1:443/80。
    /// TLS 不终止，仅读取 ClientHello 里的 SNI，再解析 GitHub 的真实 IP 做 TCP 直通转发，
    /// 因此不需要安装任何根证书，也不会出现证书告警。
    /// </summary>
    public sealed class GitHubProxy
    {
        readonly Action<string> log;
        TcpListener listener443;
        TcpListener listener80;
        Thread thread443;
        Thread thread80;
        volatile bool running;
        static int alpnDroppedLogged;

        static readonly Regex HostHeader = new Regex(
            @"^Host\s*:\s*([^\r\n]+)", RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.IgnoreCase);

        public bool IsRunning { get { return running; } }

        public GitHubProxy(Action<string> log)
        {
            this.log = log;
            DohResolver.Log = log;
        }

        public void Start()
        {
            if (running) return;
            listener443 = new TcpListener(IPAddress.Loopback, 443);
            listener443.Start(512);
            try
            {
                listener80 = new TcpListener(IPAddress.Loopback, 80);
                listener80.Start(256);
            }
            catch (Exception ex)
            {
                listener80 = null;
                Log("提示：本地 80 端口监听失败，仅影响 http 跳转：" + ex.Message);
            }
            running = true;
            thread443 = new Thread(delegate() { AcceptLoop(listener443, true); });
            thread443.IsBackground = true;
            thread443.Start();
            if (listener80 != null)
            {
                thread80 = new Thread(delegate() { AcceptLoop(listener80, false); });
                thread80.IsBackground = true;
                thread80.Start();
            }
            Log("本地反代已启动：监听 127.0.0.1:443" + (listener80 != null ? " 和 :80" : ""));
        }

        public void Stop()
        {
            if (!running) return;
            running = false;
            try { if (listener443 != null) listener443.Stop(); } catch { }
            try { if (listener80 != null) listener80.Stop(); } catch { }
            Log("本地反代已停止");
        }

        void AcceptLoop(TcpListener listener, bool tls)
        {
            while (running)
            {
                TcpClient client = null;
                try
                {
                    client = listener.AcceptTcpClient();
                }
                catch
                {
                    if (!running) break;
                    Thread.Sleep(50);
                    continue;
                }
                if (tls) ThreadPool.QueueUserWorkItem(HandleTls, client);
                else ThreadPool.QueueUserWorkItem(HandleHttp, client);
            }
        }

        void HandleTls(object state)
        {
            TcpClient client = (TcpClient)state;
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

                // 把 ALPN 改写成只含 http/1.1：避免浏览器把 github.com 的请求「连接合并」到
                // 已打开的 Fastly 连接（raw/githubassets 等 TLS 证书 SAN 也覆盖 github.com）上，
                // 否则会被直通到 Fastly 返回 500 Domain Not Found。
                int sendLen;
                byte[] sendBuf = SniParser.ForceHttp11(buf, len, out sendLen);
                if (!object.ReferenceEquals(sendBuf, buf) && Interlocked.Exchange(ref alpnDroppedLogged, 1) == 0)
                    Log("已对 " + host + " 强制使用 HTTP/1.1，避免浏览器连接合并复用到 Fastly 导致「未知域名」");

                TcpClient target = ConnectWithRetry(host, 443);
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
                    ts.Write(sendBuf, 0, sendLen);
                    ts.Flush();
                    Relay(client, cs, target, ts);
                }
                finally
                {
                    CloseQuietly(target);
                    CloseQuietly(client);
                }
            }
            catch
            {
                CloseQuietly(client);
            }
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
            catch
            {
                CloseQuietly(client);
            }
        }

        /// <summary>双向转发；不做 TLS 解密，原样透传字节。</summary>
        static void Relay(TcpClient a, NetworkStream sa, TcpClient b, NetworkStream sb)
        {
            Thread up = new Thread(delegate()
            {
                Copy(sa, sb);
                try { b.Client.Shutdown(SocketShutdown.Send); } catch { }
            });
            up.IsBackground = true;
            up.Start();

            Copy(sb, sa);
            try { a.Client.Shutdown(SocketShutdown.Send); } catch { }
            up.Join(30000);
        }

        static void Copy(Stream src, Stream dst)
        {
            byte[] buffer = new byte[16384];
            try
            {
                while (true)
                {
                    int n = src.Read(buffer, 0, buffer.Length);
                    if (n <= 0) break;
                    dst.Write(buffer, 0, n);
                }
            }
            catch { }
            try { dst.Flush(); } catch { }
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
                    DohResolver.ClearCache();
                    Log("重试：清空解析缓存后重新解析 " + host);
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
                TcpClient c = ConnectRace(candidates, port, 6000);
                if (c != null)
                {
                    if (attempt == 1)
                    {
                        try
                        {
                            IPEndPoint ep = (IPEndPoint)c.Client.RemoteEndPoint;
                            Log("重试连接成功：" + host + " -> " + ep.Address);
                        }
                        catch { }
                    }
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
