using System;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using GitHubAccel;

static class ProxyLiveTest
{
    static int Main()
    {
        bool ok = false;
        GitHubProxy proxy = new GitHubProxy(delegate(string m) { Console.WriteLine("[proxy] " + m); });
        try
        {
            proxy.Start();
            Thread.Sleep(300);

            for (int attempt = 1; attempt <= 3 && !ok; attempt++)
            {
                Console.WriteLine("--- attempt " + attempt + " ---");
                try
                {
                    using (TcpClient c = new TcpClient())
                    {
                        c.ReceiveTimeout = 15000;
                        c.SendTimeout = 15000;
                        c.Connect("127.0.0.1", 443);
                        using (SslStream ssl = new SslStream(c.GetStream(), false, delegate { return true; }))
                        {
                            ssl.AuthenticateAsClient("api.github.com", null, System.Security.Authentication.SslProtocols.Tls12, false);
                            Console.WriteLine("TLS OK, cert subject: " + ssl.RemoteCertificate.Subject);
                            string req = "GET / HTTP/1.1\r\nHost: api.github.com\r\nUser-Agent: GitHubAccel-test\r\nConnection: close\r\n\r\n";
                            byte[] rb = Encoding.ASCII.GetBytes(req);
                            ssl.Write(rb, 0, rb.Length);
                            ssl.Flush();
                            using (StreamReader sr = new StreamReader(ssl, Encoding.UTF8))
                            {
                                string status = sr.ReadLine();
                                string body = sr.ReadToEnd();
                                Console.WriteLine("status: " + status);
                                Console.WriteLine("body head: " + (body.Length > 160 ? body.Substring(0, 160) : body).Replace("\r", " ").Replace("\n", " "));
                                if (status != null && status.IndexOf(" 200 ", StringComparison.Ordinal) > 0) ok = true;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("attempt failed: " + ex.GetType().Name + ": " + ex.Message);
                    Thread.Sleep(500);
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("proxy start failed: " + ex.Message);
        }
        finally
        {
            try { proxy.Stop(); } catch { }
        }
        Console.WriteLine(ok ? "LIVE TEST PASS" : "LIVE TEST FAIL");
        return ok ? 0 : 1;
    }
}
