using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace GitHubAccel
{
    /// <summary>
    /// 网络检测：检查 hosts、本地端口，并经本机加速反代访问 GitHub 各常用域名。
    /// 结果通过回调逐项返回（回调在工作线程中触发，调用方负责切回 UI 线程）。
    /// </summary>
    public static class NetworkTest
    {
        public delegate void ItemCallback(string name, bool ok, long ms, string detail);

        /// <summary>需要测试的域名（与 Program.Domains 保持一致的常用入口）。</summary>
        public static readonly string[] TestHosts = new string[]
        {
            "github.com",
            "api.github.com",
            "raw.githubusercontent.com",
            "codeload.github.com",
            "gist.github.com",
            "ghcr.io",
            "github.githubassets.com"
        };

        public static void Run(ItemCallback cb)
        {
            ThreadPool.QueueUserWorkItem(delegate { RunCore(cb); });
        }

        static void RunCore(ItemCallback cb)
        {
            try
            {
                // Win7 上 .NET 4.0 默认只启用 TLS 1.0，这里尝试加上 TLS 1.2（值 3072）。
                try
                {
                    ServicePointManager.SecurityProtocol = (SecurityProtocolType)(((int)ServicePointManager.SecurityProtocol) | 3072);
                }
                catch { }

                // 1. hosts 是否已写入
                bool hasBlock = false;
                try { hasBlock = HostsManager.HasBlock(); } catch { }
                string hostsDetail = "未写入";
                if (hasBlock)
                {
                    int count = 0;
                    try
                    {
                        string[] lines = File.ReadAllLines(HostsManager.HostsPath);
                        for (int i = 0; i < lines.Length; i++)
                        {
                            if (lines[i].StartsWith("127.0.0.", StringComparison.Ordinal)) count++;
                        }
                    }
                    catch { }
                    hostsDetail = count > 0 ? ("已写入 " + count + " 条") : "已写入";
                }
                cb("hosts 加速条目", hasBlock, 0, hostsDetail);

                // 2. 本地 443 / 80 端口
                TestPort(443, cb);
                TestPort(80, cb);

                // 3. DNS 解析 github.com
                Stopwatch dnsSw = Stopwatch.StartNew();
                string dnsDetail;
                bool dnsOk;
                try
                {
                    IPAddress[] addrs = Dns.GetHostAddresses("github.com");
                    bool loopback = false;
                    string first = "";
                    for (int i = 0; i < addrs.Length; i++)
                    {
                        if (first.Length == 0) first = addrs[i].ToString();
                        if (IPAddress.IsLoopback(addrs[i])) loopback = true;
                    }
                    dnsOk = loopback;
                    dnsDetail = loopback ? "解析到 127.0.0.1（hosts 生效）" : ("解析到 " + (first.Length > 0 ? first : "?") + "（未走加速）");
                }
                catch (Exception ex)
                {
                    dnsOk = false;
                    dnsDetail = "解析失败：" + ex.Message;
                }
                dnsSw.Stop();
                cb("DNS 解析 github.com", dnsOk, dnsSw.ElapsedMilliseconds, dnsDetail);

                // 4. 各域名 HTTPS 请求
                for (int i = 0; i < TestHosts.Length; i++)
                {
                    TestHttps(TestHosts[i], cb);
                }
            }
            catch (Exception ex)
            {
                cb("检测异常", false, 0, ex.Message);
            }
        }

        static void TestPort(int port, ItemCallback cb)
        {
            Stopwatch sw = Stopwatch.StartNew();
            bool ok = false;
            string detail;
            try
            {
                using (TcpClient c = new TcpClient())
                {
                    IAsyncResult ar = c.BeginConnect(IPAddress.Loopback, port, null, null);
                    bool done = ar.AsyncWaitHandle.WaitOne(1500, false);
                    if (done)
                    {
                        c.EndConnect(ar);
                        ok = true;
                    }
                }
                detail = ok ? "监听中" : "未监听（请先启动加速）";
            }
            catch
            {
                detail = "未监听（请先启动加速）";
            }
            sw.Stop();
            cb("本地 " + port + " 端口", ok, sw.ElapsedMilliseconds, detail);
        }

        static void TestHttps(string host, ItemCallback cb)
        {
            Stopwatch sw = Stopwatch.StartNew();
            bool ok = false;
            string detail = "";
            HttpWebResponse resp = null;
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create("https://" + host + "/");
                req.Method = "GET";
                req.Timeout = 10000;
                req.ReadWriteTimeout = 10000;
                req.AllowAutoRedirect = false;
                req.Proxy = null;
                req.KeepAlive = false;
                req.UserAgent = "GitHubAccel-NetTest/1.0";
                try
                {
                    resp = (HttpWebResponse)req.GetResponse();
                    ok = (int)resp.StatusCode < 500;
                    detail = "HTTP " + (int)resp.StatusCode + " " + resp.StatusDescription;
                }
                catch (WebException ex)
                {
                    resp = ex.Response as HttpWebResponse;
                    if (resp != null)
                    {
                        // 301/302/404 等说明服务器可达；5xx 视为异常（例如 Fastly「未知域名」）。
                        ok = (int)resp.StatusCode < 500;
                        detail = "HTTP " + (int)resp.StatusCode + " " + resp.StatusDescription;
                    }
                    else
                    {
                        detail = ex.Status + "：" + ex.Message;
                        if (ex.InnerException != null && !string.IsNullOrEmpty(ex.InnerException.Message))
                            detail += "（" + ex.InnerException.Message + "）";
                    }
                }
            }
            catch (Exception ex)
            {
                detail = ex.Message;
            }
            finally
            {
                if (resp != null) { try { resp.Close(); } catch { } }
            }
            sw.Stop();
            cb(host, ok, sw.ElapsedMilliseconds, detail);
        }
    }
}
