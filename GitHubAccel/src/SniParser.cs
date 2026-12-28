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

        /// <summary>
        /// 把 ClientHello 的 ALPN 改写成只含 http/1.1（去掉 h2）。
        /// 原因：Fastly 给 raw.githubusercontent / githubassets 等域名使用的证书，SAN 同时包含
        /// *.github.com 与 github.com。Chromium 系浏览器启用 HTTP/2 时，会把 github.com 的请求
        /// 「连接合并」复用到已打开的 Fastly 连接上（所有域名经 hosts 都指向 127.0.0.1，IP 也相同）；
        /// 本代理按 SNI 直通到固定目标，被复用的 github.com 请求就落到 Fastly，返回 500 Domain Not Found。
        /// 强制 HTTP/1.1 后浏览器不再跨域名复用 TLS 连接，github.com 会单独建连并走正确目标。
        /// 无需改写时返回原数组（outLen = len）。
        /// </summary>
        public static byte[] ForceHttp11(byte[] buf, int len, out int outLen)
        {
            outLen = len;
            if (buf == null || len < 9 || buf[0] != 0x16) return buf;
            int recLen = (buf[3] << 8) | buf[4];
            int recEnd = 5 + recLen;
            if (recLen < 4 || recEnd > len) return buf;

            if (buf[5] != 0x01) return buf;
            int hsLen = (buf[6] << 16) | (buf[7] << 8) | buf[8];
            int hsEnd = 9 + hsLen;
            if (hsEnd > recEnd) return buf; // 跨记录等异常情况不改写

            // client_version(2) + random(32)
            int pos = 9 + 34;
            if (pos >= hsEnd) return buf;
            // session_id
            pos += 1 + buf[pos];
            if (pos + 2 > hsEnd) return buf;
            // cipher_suites
            pos += 2 + ((buf[pos] << 8) | buf[pos + 1]);
            if (pos + 1 > hsEnd) return buf;
            // compression_methods
            pos += 1 + buf[pos];
            if (pos + 2 > hsEnd) return buf;

            // extensions
            int extTotalPos = pos;
            int extTotal = (buf[pos] << 8) | buf[pos + 1];
            pos += 2;
            int extEnd = pos + extTotal;
            if (extEnd > hsEnd) extEnd = hsEnd;

            while (pos + 4 <= extEnd)
            {
                int extType = (buf[pos] << 8) | buf[pos + 1];
                int extLen = (buf[pos + 2] << 8) | buf[pos + 3];
                int dataPos = pos + 4;
                if (dataPos + extLen > extEnd) return buf;

                if (extType == 0x0010) // ALPN
                {
                    if (extLen < 2) return buf;
                    int listPos = dataPos + 2;
                    int listEnd = dataPos + extLen;
                    bool hasOther = false;
                    while (listPos < listEnd)
                    {
                        int plen = buf[listPos];
                        if (listPos + 1 + plen > listEnd) break;
                        bool isHttp11 = plen == 8
                            && buf[listPos + 1] == (byte)'h' && buf[listPos + 2] == (byte)'t'
                            && buf[listPos + 3] == (byte)'t' && buf[listPos + 4] == (byte)'p'
                            && buf[listPos + 5] == (byte)'/' && buf[listPos + 6] == (byte)'1'
                            && buf[listPos + 7] == (byte)'.' && buf[listPos + 8] == (byte)'1';
                        if (!isHttp11) hasOther = true;
                        listPos += 1 + plen;
                    }
                    if (!hasOther) return buf; // 只有 http/1.1 或为空，不用改

                    // 重建 ALPN 数据：listLen=9，条目 http/1.1
                    int newExtDataLen = 2 + 1 + 8;
                    int delta = newExtDataLen - extLen; // 通常为负
                    byte[] nb = new byte[len + delta];
                    Buffer.BlockCopy(buf, 0, nb, 0, pos);

                    // 新扩展头 + 新数据
                    nb[pos] = 0x00; nb[pos + 1] = 0x10;
                    nb[pos + 2] = (byte)(newExtDataLen >> 8);
                    nb[pos + 3] = (byte)newExtDataLen;
                    nb[pos + 4] = 0x00; nb[pos + 5] = 9;
                    nb[pos + 6] = 8;
                    nb[pos + 7] = (byte)'h'; nb[pos + 8] = (byte)'t'; nb[pos + 9] = (byte)'t';
                    nb[pos + 10] = (byte)'p'; nb[pos + 11] = (byte)'/'; nb[pos + 12] = (byte)'1';
                    nb[pos + 13] = (byte)'.'; nb[pos + 14] = (byte)'1';

                    int restStart = dataPos + extLen;
                    int restLen = len - restStart;
                    Buffer.BlockCopy(buf, restStart, nb, pos + 4 + newExtDataLen, restLen);

                    int newRecLen = recLen + delta;
                    nb[3] = (byte)(newRecLen >> 8); nb[4] = (byte)newRecLen;
                    int newHsLen = hsLen + delta;
                    nb[6] = (byte)(newHsLen >> 16); nb[7] = (byte)(newHsLen >> 8); nb[8] = (byte)newHsLen;
                    int newExtTotal = extTotal + delta;
                    nb[extTotalPos] = (byte)(newExtTotal >> 8);
                    nb[extTotalPos + 1] = (byte)newExtTotal;
                    outLen = nb.Length;
                    return nb;
                }
                pos = dataPos + extLen;
            }
            return buf;
        }
    }
}
