using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace GitHubAccel
{
    /// <summary>
    /// 图片/资源域名（*.githubusercontent.com）的本地 TLS 终结通道。
    /// 背景：当前网络带 SNI=raw.githubusercontent.com 的 TLS 握手会被重置，且 185.199.108-111.133
    /// 这组 Fastly IP 的 TCP 直连也常被阻断；但用「其它 Fastly 入口 IP + 不发域名 SNI + Host 头」
    /// 可以正常拿到内容（Win10 原版反代就是这么工作的）。
    /// 做法：本地用内嵌的 *.githubusercontent.com 证书完成 TLS 握手拿到明文 HTTP 请求，
    /// 再以不带域名 SNI（TargetHost 传 IP 字面量、忽略证书名）的 TLS 连 Fastly 入口 IP 转发，
    /// 响应原样回写给浏览器。其余域名不走这里，仍是透传不解密。
    /// </summary>
    static class MitmTunnel
    {
        // Fastly 入口候选，按优先级尝试；前 5 个已实测可对 raw.githubusercontent.com 返回 200
        static readonly string[] UpstreamIps = new string[]
        {
            "23.235.37.133",
            "151.101.1.194", "199.232.1.194", "146.75.1.194", "151.101.65.194",
            "185.199.108.133", "185.199.109.133", "185.199.110.133", "185.199.111.133"
        };

        public static void Run(TcpClient client, string host, X509Certificate2 serverCert, Action<string> log)
        {
            bool loggedError = false;
            try
            {
                client.NoDelay = true;
                NetworkStream raw = client.GetStream();
                raw.ReadTimeout = 15000;
                raw.WriteTimeout = 15000;

                using (SslStream ssl = new SslStream(raw, false))
                {
                    ssl.AuthenticateAsServer(serverCert, false, SslProtocols.Tls12 | SslProtocols.Tls11, false);
                    ssl.ReadTimeout = 15000;
                    ssl.WriteTimeout = 15000;

                    // 1) 读取 HTTP 请求头（到 \r\n\r\n 为止）
                    byte[] hbuf = new byte[65536];
                    int hlen = 0;
                    int headerEnd = -1;
                    while (hlen < hbuf.Length)
                    {
                        int n = ssl.Read(hbuf, hlen, hbuf.Length - hlen);
                        if (n <= 0) return;
                        hlen += n;
                        headerEnd = FindHeaderEnd(hbuf, hlen);
                        if (headerEnd >= 0) break;
                    }
                    if (headerEnd < 0) return;

                    string headText = Encoding.ASCII.GetString(hbuf, 0, headerEnd);
                    string[] lines = headText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
                    if (lines.Length == 0 || lines[0].Length == 0) return;

                    // 2) 重写请求头：去掉连接复用相关头，统一 Connection: close，其余原样转发
                    StringBuilder fwd = new StringBuilder();
                    fwd.Append(lines[0]).Append("\r\n");
                    int contentLength = 0;
                    bool hasHost = false;
                    for (int i = 1; i < lines.Length; i++)
                    {
                        string ln = lines[i];
                        int c = ln.IndexOf(':');
                        if (c <= 0) continue;
                        string name = ln.Substring(0, c).Trim();
                        string val = ln.Substring(c + 1).Trim();
                        if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (name.Equals("Host", StringComparison.OrdinalIgnoreCase)) hasHost = true;
                        if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        {
                            int.TryParse(val, out contentLength);
                        }
                        fwd.Append(ln).Append("\r\n");
                    }
                    if (!hasHost) fwd.Append("Host: ").Append(host).Append("\r\n");
                    fwd.Append("Connection: close\r\n\r\n");
                    byte[] headBytes = Encoding.ASCII.GetBytes(fwd.ToString());
                    int bodyInBuf = hlen - (headerEnd + 4);

                    // 3) 连接 Fastly 入口（首个 TCP 连通的候选）
                    TcpClient up = null;
                    string usedIp = null;
                    for (int i = 0; i < UpstreamIps.Length; i++)
                    {
                        TcpClient t = TryConnect(UpstreamIps[i], 443, 2500);
                        if (t != null) { up = t; usedIp = UpstreamIps[i]; break; }
                    }
                    if (up == null)
                    {
                        WriteSimple(ssl, "502 Bad Gateway", "upstream connect failed");
                        if (log != null) log("图片通道：Fastly 入口全部连不上（" + host + "）");
                        return;
                    }

                    using (up)
                    {
                        up.NoDelay = true;
                        NetworkStream upRaw = up.GetStream();
                        upRaw.ReadTimeout = 15000;
                        upRaw.WriteTimeout = 15000;
                        using (SslStream upSsl = new SslStream(upRaw, false, delegate { return true; }))
                        {
                            // 关键：TargetHost 传 IP 字面量（不发域名 SNI），并忽略证书名不匹配
                            upSsl.AuthenticateAsClient(usedIp, null, SslProtocols.Tls12, false);
                            upSsl.ReadTimeout = 30000;
                            upSsl.WriteTimeout = 20000;

                            upSsl.Write(headBytes, 0, headBytes.Length);
                            if (bodyInBuf > 0) upSsl.Write(hbuf, headerEnd + 4, bodyInBuf);
                            int sent = Math.Min(bodyInBuf, contentLength);
                            while (sent < contentLength)
                            {
                                int n = ssl.Read(hbuf, 0, Math.Min(hbuf.Length, contentLength - sent));
                                if (n <= 0) break;
                                upSsl.Write(hbuf, 0, n);
                                sent += n;
                            }
                            upSsl.Flush();

                            // 4) 响应原样回写浏览器，直到上游关闭（请求已带 Connection: close）
                            byte[] rbuf = new byte[32768];
                            try
                            {
                                while (true)
                                {
                                    int rn = upSsl.Read(rbuf, 0, rbuf.Length);
                                    if (rn <= 0) break;
                                    ssl.Write(rbuf, 0, rn);
                                }
                                ssl.Flush();
                            }
                            catch (IOException ex)
                            {
                                if (log != null) log("图片通道中断（" + host + " -> " + usedIp + "）：" + ex.Message);
                            }
                            catch (ObjectDisposedException) { }
                        }
                    }
                }
            }
            catch (IOException) { }
            catch (AuthenticationException ex)
            {
                if (!loggedError && log != null) log("图片通道 TLS 失败（" + host + "）：" + ex.Message);
                loggedError = true;
            }
            catch (Exception ex)
            {
                if (!loggedError && log != null) log("图片通道异常（" + host + "）：" + ex.Message);
            }
            finally
            {
                try { client.Close(); } catch { }
            }
        }

        static int FindHeaderEnd(byte[] buf, int len)
        {
            for (int i = 0; i + 3 < len; i++)
            {
                if (buf[i] == 13 && buf[i + 1] == 10 && buf[i + 2] == 13 && buf[i + 3] == 10)
                    return i;
            }
            return -1;
        }

        static TcpClient TryConnect(string ip, int port, int timeoutMs)
        {
            TcpClient c = null;
            try
            {
                c = new TcpClient();
                IAsyncResult ar = c.BeginConnect(IPAddress.Parse(ip), port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs, false))
                {
                    try { c.Close(); } catch { }
                    return null;
                }
                c.EndConnect(ar);
                return c;
            }
            catch
            {
                try { if (c != null) c.Close(); } catch { }
                return null;
            }
        }

        static void WriteSimple(SslStream ssl, string status, string body)
        {
            try
            {
                byte[] b = Encoding.ASCII.GetBytes(body ?? "");
                string head = "HTTP/1.1 " + status + "\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: "
                    + b.Length + "\r\nConnection: close\r\n\r\n";
                byte[] hb = Encoding.ASCII.GetBytes(head);
                ssl.Write(hb, 0, hb.Length);
                if (b.Length > 0) ssl.Write(b, 0, b.Length);
                ssl.Flush();
            }
            catch { }
        }
    }
}
