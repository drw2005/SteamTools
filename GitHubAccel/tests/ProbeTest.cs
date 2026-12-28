using System;
using System.Net;
using System.Reflection;
using GitHubAccel;

static class ProbeTest
{
    static int Call(object o)
    {
        MethodInfo mi = typeof(DohResolver).GetMethod("ProbeServer",
            BindingFlags.NonPublic | BindingFlags.Static);
        if (mi == null) throw new InvalidOperationException("ProbeServer not found");
        return (int)mi.Invoke(null, (object[])o);
    }

    static int Main()
    {
        int failed = 0;

        // ProbeServer 返回：0=Good，1=Unknown，2=Wrong
        int r1 = Call(new object[] { IPAddress.Parse("185.199.110.133"), "github.com" });
        Console.WriteLine("[github.com @185.199.110.133] result=" + r1 + " (expect 2 Wrong)");
        if (r1 != 2) failed++;

        int r2 = Call(new object[] { IPAddress.Parse("20.205.243.166"), "github.com" });
        Console.WriteLine("[github.com @20.205.243.166] result=" + r2 + " (expect 0 Good)");
        if (r2 != 0) failed++;

        int r3 = Call(new object[] { IPAddress.Parse("185.199.108.154"), "docs.github.com" });
        Console.WriteLine("[docs.github.com @185.199.108.154] result=" + r3 + " (expect 0 Good)");
        if (r3 != 0) failed++;

        int r4 = Call(new object[] { IPAddress.Parse("20.205.243.166"), "api.github.com" });
        Console.WriteLine("[api.github.com @20.205.243.166] result=" + r4 + " (expect 2 Wrong)");
        if (r4 != 2) failed++;

        int r5 = Call(new object[] { IPAddress.Parse("20.205.243.168"), "api.github.com" });
        Console.WriteLine("[api.github.com @20.205.243.168] result=" + r5 + " (expect 0 Good)");
        if (r5 != 0) failed++;

        Console.WriteLine(failed == 0 ? "PROBE TEST PASS" : "PROBE TEST FAILED=" + failed);
        return failed;
    }
}
