using System;
using System.Net;
using System.Reflection;
using GitHubAccel;

static class ProbeTest
{
    static int Main()
    {
        MethodInfo mi = typeof(DohResolver).GetMethod("IsWrongServer",
            BindingFlags.NonPublic | BindingFlags.Static);
        if (mi == null) { Console.WriteLine("IsWrongServer not found"); return 2; }
        int failed = 0;

        // 1) 185.199.110.133 当作 github.com 会被 Fastly 以 500 Domain Not Found 拒绝 -> 应判为错误节点
        bool bad = (bool)mi.Invoke(null, new object[] { IPAddress.Parse("185.199.110.133"), "github.com" });
        Console.WriteLine("[github.com @185.199.110.133] wrong-server=" + bad + " (expect True)");
        if (!bad) failed++;

        // 2) 真 GitHub 前端 IP 应放行
        bool good = (bool)mi.Invoke(null, new object[] { IPAddress.Parse("20.205.243.166"), "github.com" });
        Console.WriteLine("[github.com @20.205.243.166] wrong-server=" + good + " (expect False)");
        if (good) failed++;

        // 3) 同一个 Fastly IP 对 docs.github.com 是合法节点 -> 应放行
        bool docs = (bool)mi.Invoke(null, new object[] { IPAddress.Parse("185.199.108.154"), "docs.github.com" });
        Console.WriteLine("[docs.github.com @185.199.108.154] wrong-server=" + docs + " (expect False)");
        if (docs) failed++;

        Console.WriteLine(failed == 0 ? "PROBE TEST PASS" : "PROBE TEST FAILED=" + failed);
        return failed;
    }
}
