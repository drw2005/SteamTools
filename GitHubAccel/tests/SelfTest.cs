using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using GitHubAccel;

static class SelfTest
{
    static int Main()
    {
        int failed = 0;

        // 1) 合成一个带 SNI 的 ClientHello，验证解析
        byte[] hello = BuildClientHello("raw.githubusercontent.com");
        string host; int needed;
        bool done = SniParser.TryParse(hello, hello.Length, out host, out needed);
        Console.WriteLine("[SNI] done=" + done + " host=" + host + " needed=" + needed);
        if (!done || host != "raw.githubusercontent.com") failed++;

        // 2) 分片到达：只给前 10 字节，应返回 false 且 needed 合理
        done = SniParser.TryParse(hello, 10, out host, out needed);
        Console.WriteLine("[SNI-frag] done=" + done + " needed=" + needed + " total=" + hello.Length);
        if (done) failed++;

        // 3) 非 TLS 数据
        byte[] plain = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: github.com\r\n\r\n");
        done = SniParser.TryParse(plain, plain.Length, out host, out needed);
        Console.WriteLine("[SNI-nonTLS] done=" + done + " host=" + (host == null ? "(null)" : host));
        if (!done || host != null) failed++;

        // 4) DoH 解析（本机网络实测）
        string[] hosts = new string[] { "github.com", "api.github.com", "raw.githubusercontent.com", "codeload.github.com", "objects.githubusercontent.com" };
        foreach (string h in hosts)
        {
            DateTime t0 = DateTime.UtcNow;
            DohResolver.ClearCache();
            List<IPAddress> ips = DohResolver.Resolve(h);
            double ms = (DateTime.UtcNow - t0).TotalMilliseconds;
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < ips.Count; i++) { if (i > 0) sb.Append(", "); sb.Append(ips[i]); }
            Console.WriteLine("[DoH] " + h + " -> " + ips.Count + " ip(s) in " + ((int)ms) + "ms: " + sb);
            if (ips.Count == 0) failed++;
        }

        Console.WriteLine(failed == 0 ? "ALL PASS" : ("FAILED=" + failed));
        return failed;
    }

    static byte[] BuildClientHello(string serverName)
    {
        byte[] name = Encoding.ASCII.GetBytes(serverName);
        // server_name extension body
        int sniListLen = 1 + 2 + name.Length;
        int sniExtLen = 2 + sniListLen;
        int extTotal = 4 + sniExtLen;

        List<byte> body = new List<byte>();
        body.Add(0x03); body.Add(0x03);                 // client version TLS1.2
        for (int i = 0; i < 32; i++) body.Add((byte)i);  // random
        body.Add(0x00);                                  // session id len
        body.Add(0x00); body.Add(0x02); body.Add(0x00); body.Add(0x2f); // cipher suites
        body.Add(0x01); body.Add(0x00);                  // compression methods

        body.Add((byte)(extTotal >> 8)); body.Add((byte)(extTotal & 0xFF));
        body.Add(0x00); body.Add(0x00);                  // ext type server_name
        body.Add((byte)(sniExtLen >> 8)); body.Add((byte)(sniExtLen & 0xFF));
        body.Add((byte)(sniListLen >> 8)); body.Add((byte)(sniListLen & 0xFF));
        body.Add(0x00);                                  // name type host_name
        body.Add((byte)(name.Length >> 8)); body.Add((byte)(name.Length & 0xFF));
        body.AddRange(name);

        int hsLen = body.Count;
        List<byte> hs = new List<byte>();
        hs.Add(0x01);                                    // ClientHello
        hs.Add((byte)(hsLen >> 16)); hs.Add((byte)((hsLen >> 8) & 0xFF)); hs.Add((byte)(hsLen & 0xFF));
        hs.AddRange(body);

        int recLen = hs.Count;
        List<byte> rec = new List<byte>();
        rec.Add(0x16); rec.Add(0x03); rec.Add(0x01);
        rec.Add((byte)(recLen >> 8)); rec.Add((byte)(recLen & 0xFF));
        rec.AddRange(hs);
        return rec.ToArray();
    }
}
