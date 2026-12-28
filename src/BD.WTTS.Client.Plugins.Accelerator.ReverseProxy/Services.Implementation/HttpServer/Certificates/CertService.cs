// https://github.com/dotnetcore/FastGithub/blob/2.1.4/FastGithub.HttpServer/CertService.cs

// ReSharper disable once CheckNamespace
using BD.Common.Columns;
using System.Numerics;

namespace BD.WTTS.Services.Implementation;

/// <summary>
/// 证书服务
/// </summary>
sealed class CertService : IDisposable
{
    readonly object caLock = new();
    readonly MemoryCache serverCertCache = new(new MemoryCacheOptions { SizeLimit = 256 });
    readonly IReverseProxyConfig reverseProxyConfig;
    private X509Certificate2? caCert;
    private bool disposed;

    /// <summary>本机 HTTP 监听端口上托管的 CRL 路径。</summary>
    public const string CrlPath = "/SteamTools.crl";

    /// <summary>端证书里 CRL 分发点指向的地址（本机 HTTP 监听端口，80 被占用时会自动换端口）。</summary>
    public static string CrlUrl => "http://127.0.0.1:" + BD.WTTS.Models.Abstractions.IReverseProxyConfig.HttpPort + CrlPath;

    /// <summary>当前根证书签名的空 CRL（DER），由 HTTP 中间件在 80 端口返回。</summary>
    internal static volatile byte[]? CrlDer;

    ReverseProxyServiceImpl ReverseProxyService => reverseProxyConfig.Service;

    public CertService(IReverseProxyConfig reverseProxyConfig)
    {
        this.reverseProxyConfig = reverseProxyConfig;
    }

    /// <summary>
    /// 设置 SSL 验证
    /// </summary>
    /// <param name="value">是否验证</param>
    /// <returns></returns>
    public static bool GitConfigSslverify(bool value)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "git",
                Arguments = $"config --global http.sslverify {value.ToLowerString()}",
                UseShellExecute = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public X509Certificate2 GetOrCreateServerCert(string? domain)
    {
        var host = string.IsNullOrWhiteSpace(domain) ? "localhost" : domain.ToLowerInvariant();
        Lazy<X509Certificate2> pending;
        lock (caLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!serverCertCache.TryGetValue(host, out Lazy<X509Certificate2>? cached) || cached == null)
            {
                if (caCert is null || !CertificateValidation.IsTimeValid(caCert))
                {
                    caCert?.Dispose();
                    caCert = ReverseProxyService.CertificateManager.LoadSigningCertificate()
                        ?? throw new InvalidOperationException("The accelerator root certificate has not been generated.");
                }
                EnsureCrl(caCert);
                // 同一主机只签发一次。昂贵的 RSA 密钥生成在锁外完成，其他主机可同时握手。
                var signingCa = caCert;
                var now = DateTimeOffset.UtcNow;
                var expiry = new DateTimeOffset(signingCa.NotAfter.ToUniversalTime());
                var notAfter = now.AddDays(CertificateConstants.CertificateValidDays);
                cached = new Lazy<X509Certificate2>(() => CreateServerCert(signingCa, host, now.AddDays(-1), notAfter));
                serverCertCache.Set(host, cached, new MemoryCacheEntryOptions
                {
                    Size = 1,
                    SlidingExpiration = TimeSpan.FromMinutes(30),
                    AbsoluteExpiration = expiry < notAfter ? expiry : notAfter,
                });
            }
            pending = cached;
        }
        try
        {
            return pending.Value;
        }
        catch
        {
            lock (caLock)
                if (!disposed && serverCertCache.TryGetValue(host, out var current) && ReferenceEquals(current, pending))
                    serverCertCache.Remove(host);
            throw;
        }
    }

    static X509Certificate2 CreateServerCert(X509Certificate2 signingCa, string host, DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        var dnBuilder = new X500DistinguishedNameBuilder();
        dnBuilder.AddCommonName(host);
        var subjectName = dnBuilder.Build();

        using var serverCert = CertGenerator.CreateEndCertificate(
            signingCa, subjectName, GetDomains(), notBefore, notAfter, crlDistributionPoint: CrlUrl);

        // Linux can keep the leaf key entirely in memory; Windows SChannel and Apple Security need PKCS#12 re-import.
        var flags = OperatingSystem.IsLinux()
            ? X509KeyStorageFlags.EphemeralKeySet
            : X509KeyStorageFlags.DefaultKeySet;
        return LoadPkcs12AndZero(serverCert, flags);
    }

    static X509Certificate2 LoadPkcs12AndZero(X509Certificate2 certificate, X509KeyStorageFlags flags)
    {
        var pfx = certificate.Export(X509ContentType.Pfx);
        try
        {
            return X509CertificateLoader.LoadPkcs12(pfx, null, flags);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
    }

    static void EnsureCrl(X509Certificate2 signingCa)
    {
        if (CrlDer != null)
            return;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var nextUpdate = new DateTimeOffset(signingCa.NotAfter.ToUniversalTime(), TimeSpan.Zero);
            if (nextUpdate <= now)
                nextUpdate = now.AddDays(1);
            CrlDer = CertGenerator.CreateCrl(signingCa, now.AddHours(-1), nextUpdate, BigInteger.One);
        }
        catch
        {
            // 生成 CRL 失败不影响反向代理主流程，只是 schannel 客户端会无法校验吊销。
        }
    }

    /// <summary>
    /// 获取域名
    /// </summary>
    /// <returns></returns>
    static IEnumerable<string> GetDomains()
    {
        yield return Environment.MachineName;
        yield return IPAddress.Loopback.ToString();
        yield return IPAddress.IPv6Loopback.ToString();
    }

    public void Dispose()
    {
        lock (caLock)
        {
            if (disposed)
                return;
            disposed = true;
            // 淘汰时握手可能仍在使用证书，不能在淘汰回调中释放它。服务停止后释放剩余缓存。
            foreach (var key in serverCertCache.Keys)
                if (serverCertCache.TryGetValue(key, out Lazy<X509Certificate2>? item) && item?.IsValueCreated == true)
                    item.Value.Dispose();
            serverCertCache.Dispose();
            caCert?.Dispose();
            caCert = null;
        }
    }
}
