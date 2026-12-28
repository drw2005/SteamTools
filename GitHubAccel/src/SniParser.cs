using System;
using System.Text;

namespace GitHubAccel
{
    /// <summary>
    /// 从 TLS ClientHello 中解析 SNI 主机名（不终止 TLS，仅做 TCP 直通）。
    /// </summary>
    public static class SniParser
    {
        /// <summary>
        /// 尝试解析 SNI。
        /// 返回 true 表示解析结束（host 可能为 null，表示没有 SNI 或不是 ClientHello）。
        /// 返回 false 表示数据还不完整，needed 为当前记录需要的总字节数。
        /// </summary>
        public static bool TryParse(byte[] buf, int len, out string host, out int needed)
        {
            host = null;
            needed = 5;
            if (buf == null || len < 5) return false;

            // TLS record: type(1) version(2) length(2)
            if (buf[0] != 0x16) { return true; }
            int recLen = (buf[3] << 8) | buf[4];
            if (recLen < 4 || recLen > 16384) { return true; }
            needed = 5 + recLen;
            if (len < needed) return false;

            int pos = 5;
            int end = needed;

            // Handshake: type(1) length(3)
            if (buf[pos] != 0x01) { return true; }
            int hsLen = (buf[pos + 1] << 16) | (buf[pos + 2] << 8) | buf[pos + 3];
            int hsEnd = pos + 4 + hsLen;
            if (hsEnd > end) { return true; } // ClientHello 跨多条记录，放弃解析
            pos += 4;

            // client_version(2) + random(32)
            if (pos + 34 > hsEnd) { return true; }
            pos += 34;

            // session_id
            if (pos >= hsEnd) { return true; }
            int sidLen = buf[pos];
            pos += 1 + sidLen;
            if (pos + 2 > hsEnd) { return true; }

            // cipher_suites
            int csLen = (buf[pos] << 8) | buf[pos + 1];
            pos += 2 + csLen;
            if (pos + 1 > hsEnd) { return true; }

            // compression_methods
            int compLen = buf[pos];
            pos += 1 + compLen;
            if (pos + 2 > hsEnd) { return true; }

            // extensions
            int extTotal = (buf[pos] << 8) | buf[pos + 1];
            pos += 2;
            int extEnd = Math.Min(pos + extTotal, hsEnd);

            while (pos + 4 <= extEnd)
            {
                int extType = (buf[pos] << 8) | buf[pos + 1];
                int extLen = (buf[pos + 2] << 8) | buf[pos + 3];
                pos += 4;
                if (pos + extLen > extEnd) break;

                if (extType == 0x0000) // server_name
                {
                    int p = pos;
                    if (p + 2 > pos + extLen) break;
                    int listLen = (buf[p] << 8) | buf[p + 1];
                    p += 2;
                    int listEnd = Math.Min(p + listLen, pos + extLen);
                    while (p + 3 <= listEnd)
                    {
                        int nameType = buf[p];
                        int nameLen = (buf[p + 1] << 8) | buf[p + 2];
                        p += 3;
                        if (p + nameLen > listEnd) break;
                        if (nameType == 0 && nameLen > 0)
                        {
                            host = Encoding.ASCII.GetString(buf, p, nameLen).Trim().ToLowerInvariant();
                            return true;
                        }
                        p += nameLen;
                    }
                    return true;
                }
                pos += extLen;
            }
            return true; // 没有 SNI
        }
    }
}
