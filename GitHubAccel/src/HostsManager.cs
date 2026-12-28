using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace GitHubAccel
{
    /// <summary>
    /// 管理 hosts 文件：写入/清理带标记的 GitHub 加速段，改动前备份原文件。
    /// </summary>
    public static class HostsManager
    {
        public const string BeginMarker = "# >>> GitHubAccel BEGIN >>>";
        public const string EndMarker = "# <<< GitHubAccel END <<<";

        static readonly object sync = new object();

        public static string HostsPath
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    @"drivers\etc\hosts");
            }
        }

        public static string BackupPath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "hosts.backup"); }
        }

        /// <summary>
        /// 第 index 个域名使用的独立回环 IP（127.0.0.1 起）。不同域名用不同回环 IP，
        /// 浏览器就不会把 github.com 的请求通过 HTTP/2 连接合并复用到 raw.githubusercontent.com
        /// 等 Fastly 连接上（连接合并要求证书覆盖且解析到同一 IP）。
        /// </summary>
        public static string LoopbackIp(int index)
        {
            return "127.0.0." + (index + 1);
        }

        /// <summary>写入加速段（会先清掉旧段）。</summary>
        public static void Apply(string[] domains, Action<string> log)
        {
            lock (sync)
            {
                string text = File.ReadAllText(HostsPath, Encoding.Default);
                try
                {
                    if (!File.Exists(BackupPath))
                        File.WriteAllText(BackupPath, text, Encoding.Default);
                }
                catch { }

                string cleaned = StripBlock(text);
                StringBuilder sb = new StringBuilder(cleaned);
                if (cleaned.Length > 0 && !cleaned.EndsWith("\n")) sb.Append("\r\n");
                sb.Append(BeginMarker).Append("\r\n");
                for (int i = 0; i < domains.Length; i++)
                {
                    sb.Append(LoopbackIp(i)).Append(' ').Append(domains[i]).Append("\r\n");
                }
                sb.Append(EndMarker).Append("\r\n");
                WriteAll(sb.ToString());
                FlushDnsCache();
                if (log != null) log("已写入 hosts（" + domains.Length + " 个域名 -> 127.0.0.1 起的独立回环 IP），已刷新系统 DNS 缓存");
            }
        }

        /// <summary>移除加速段（幂等）。</summary>
        public static bool RemoveBlock(Action<string> log)
        {
            lock (sync)
            {
                if (!File.Exists(HostsPath)) return false;
                string text = File.ReadAllText(HostsPath, Encoding.Default);
                string cleaned = StripBlock(text);
                if (cleaned == text) return false;
                WriteAll(cleaned);
                FlushDnsCache();
                if (log != null) log("已从 hosts 移除加速条目，已刷新系统 DNS 缓存");
                return true;
            }
        }

        public static bool HasBlock()
        {
            try
            {
                string text = File.ReadAllText(HostsPath, Encoding.Default);
                return text.IndexOf(BeginMarker, StringComparison.Ordinal) >= 0;
            }
            catch { return false; }
        }

        [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
        static extern int DnsFlushResolverCache();

        /// <summary>通知 Windows 刷新系统 DNS 解析缓存（等同 ipconfig /flushdns），让 hosts 改动立刻生效或失效。</summary>
        public static void FlushDnsCache()
        {
            try { DnsFlushResolverCache(); } catch { }
        }

        static void WriteAll(string content)
        {
            FileAttributes attr = File.GetAttributes(HostsPath);
            bool ro = (attr & FileAttributes.ReadOnly) != 0;
            if (ro) File.SetAttributes(HostsPath, attr & ~FileAttributes.ReadOnly);
            try
            {
                File.WriteAllText(HostsPath, content, Encoding.Default);
            }
            finally
            {
                if (ro) File.SetAttributes(HostsPath, attr);
            }
        }

        static string StripBlock(string text)
        {
            StringBuilder sb = new StringBuilder();
            using (StringReader sr = new StringReader(text))
            {
                string line;
                bool inBlock = false;
                while ((line = sr.ReadLine()) != null)
                {
                    string t = line.Trim();
                    if (t == BeginMarker) { inBlock = true; continue; }
                    if (inBlock)
                    {
                        if (t == EndMarker) inBlock = false;
                        continue;
                    }
                    sb.Append(line).Append("\r\n");
                }
            }
            return sb.ToString();
        }
    }
}
