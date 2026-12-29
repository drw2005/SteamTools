using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Win32;

namespace GitHubAccel
{
    /// <summary>
    /// 本地证书管理：内嵌的 GitHubAccel Local CA（只用于 *.githubusercontent.com 的本地 TLS 终结）。
    /// 首次启动加速时把 CA 装进「当前用户 → 受信任的根证书颁发机构」（Windows 会弹一次确认框），
    /// 停止加速/退出不删除证书（否则每次都要弹框），托盘菜单「卸载根证书」可随时移除。
    /// </summary>
    static class CertManager
    {
        public static string CaThumbprint
        {
            get
            {
                using (X509Certificate2 ca = GetCaCert()) return ca.Thumbprint;
            }
        }

        /// <summary>本机 .NET Framework 是否 >= 4.5（SslStream 服务端 TLS 1.2 需要 4.5+）。</summary>
        public static bool Net45OrLater
        {
            get
            {
                try
                {
                    object v = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full", "Release", null);
                    if (v is int) return ((int)v) >= 378389;
                }
                catch { }
                try { return Environment.Version >= new Version(4, 0, 30319, 42000); }
                catch { return false; }
            }
        }

        public static string NetVersionText
        {
            get
            {
                try
                {
                    object v = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full", "Release", null);
                    if (v is int)
                    {
                        int r = (int)v;
                        if (r >= 533320) return "4.8.1";
                        if (r >= 528040) return "4.8";
                        if (r >= 461808) return "4.7.2";
                        if (r >= 460798) return "4.7";
                        if (r >= 394802) return "4.6.2";
                        if (r >= 394254) return "4.6.1";
                        if (r >= 393295) return "4.6";
                        if (r >= 379893) return "4.5.2";
                        if (r >= 378675) return "4.5.1";
                        if (r >= 378389) return "4.5";
                    }
                }
                catch { }
                return "4.0 或更低";
            }
        }

        public static X509Certificate2 GetCaCert()
        {
            return new X509Certificate2(Convert.FromBase64String(LocalCerts.CaCertDerBase64));
        }

        public static X509Certificate2 GetServerCert()
        {
            return new X509Certificate2(Convert.FromBase64String(LocalCerts.LeafPfxBase64), LocalCerts.LeafPfxPassword);
        }

        static bool HasThumbprint(X509Store store, string thumbprint)
        {
            foreach (X509Certificate2 c in store.Certificates)
            {
                if (string.Equals(c.Thumbprint, thumbprint, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        static bool StoreHasThumbprint(StoreLocation location, string thumbprint)
        {
            try
            {
                using (X509Store store = new X509Store(StoreName.Root, location))
                {
                    store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                    return HasThumbprint(store, thumbprint);
                }
            }
            catch { return false; }
        }

        public static bool IsCaInstalled()
        {
            string tp;
            try { tp = CaThumbprint; } catch { return false; }
            return StoreHasThumbprint(StoreLocation.LocalMachine, tp)
                || StoreHasThumbprint(StoreLocation.CurrentUser, tp);
        }

        static bool TryInstallTo(StoreLocation location, X509Certificate2 ca, out string error)
        {
            error = null;
            try
            {
                using (X509Store store = new X509Store(StoreName.Root, location))
                {
                    store.Open(OpenFlags.ReadWrite);
                    store.Add(ca);
                }
                return true;
            }
            catch (Exception ex)
            {
                error = (ex.Message ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
                return false;
            }
        }

        /// <summary>
        /// 确认 CA 已受信任；没有就安装进受信任的根证书颁发机构。
        /// 优先装到「本机」存储：程序以管理员身份运行，管理员写本机根存储是静默的，
        /// 不经过「当前用户根存储」的安全确认框流程（Win7 上该流程依赖系统服务，
        /// 服务被精简/禁用时会报「RPC 服务器不可用」）。本机装失败再退回当前用户存储。
        /// 返回是否安装成功。失败时也会把 CA 证书写到 exe 目录，方便手动双击导入。
        /// </summary>
        public static bool EnsureCaInstalled(Action<string> log)
        {
            if (IsCaInstalled()) return true;
            string errLocalMachine = null;
            string errCurrentUser = null;
            using (X509Certificate2 ca = GetCaCert())
            {
                bool okLm = TryInstallTo(StoreLocation.LocalMachine, ca, out errLocalMachine);
                if (okLm && IsCaInstalled())
                {
                    if (log != null) log("已把本地根证书（GitHubAccel Local CA）加入「本机 → 受信任的根证书颁发机构」");
                    return true;
                }
                bool okCu = TryInstallTo(StoreLocation.CurrentUser, ca, out errCurrentUser);
                if (okCu && IsCaInstalled())
                {
                    if (log != null) log("已把本地根证书（GitHubAccel Local CA）加入「当前用户 → 受信任的根证书颁发机构」");
                    return true;
                }
            }
            bool firstError = true;
            if (!string.IsNullOrEmpty(errLocalMachine))
            {
                if (log != null) log("安装根证书到本机存储时出错：" + errLocalMachine);
                firstError = false;
            }
            if (!string.IsNullOrEmpty(errCurrentUser))
            {
                if (log != null) log("安装根证书到当前用户存储时出错：" + errCurrentUser);
                firstError = false;
            }
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "GitHubAccel-LocalCA.cer");
                File.WriteAllBytes(path, Convert.FromBase64String(LocalCerts.CaCertDerBase64));
                if (log != null) log("未能自动安装根证书（" + (firstError ? "未知原因" : "可能点了「否」或被策略拦截") + "）。可双击 " + path + " 手动导入到「受信任的根证书颁发机构」（选「本机」或「当前用户」均可），然后重新启动加速。");
            }
            catch { }
            return false;
        }

        /// <summary>卸载根证书（当前用户 + 本机两个存储都尝试移除）。返回是否已不存在。</summary>
        public static bool UninstallCa(Action<string> log)
        {
            string tp = CaThumbprint;
            bool removed = false;
            for (int i = 0; i < 2; i++)
            {
                StoreLocation loc = i == 0 ? StoreLocation.CurrentUser : StoreLocation.LocalMachine;
                try
                {
                    using (X509Store store = new X509Store(StoreName.Root, loc))
                    {
                        store.Open(OpenFlags.ReadWrite);
                        for (int j = store.Certificates.Count - 1; j >= 0; j--)
                        {
                            X509Certificate2 c = store.Certificates[j];
                            if (string.Equals(c.Thumbprint, tp, StringComparison.OrdinalIgnoreCase))
                            {
                                store.Remove(c);
                                removed = true;
                            }
                        }
                    }
                }
                catch { }
            }
            bool still = IsCaInstalled();
            if (log != null)
            {
                if (!still) log(removed ? "已卸载本地根证书（GitHubAccel Local CA）" : "本地根证书未安装，无需卸载");
                else log("未能完全卸载根证书（可能权限不足），请手动在证书管理器中删除「GitHubAccel Local CA」");
            }
            return !still;
        }
    }
}
