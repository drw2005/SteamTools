GitHub 加速（便携版）— 使用说明
====================================

【它是什么】
一个专门加速 GitHub 的小工具，免安装、解压即用。
只做一件事：让 github.com / raw.githubusercontent.com / codeload.github.com 等 GitHub 域名在当前网络下更稳定、更快地连接。

【支持系统】
- Windows 7 SP1 x64 及以上（Win8 / Win10 / Win11 的 64 位系统均可）
- 需要 .NET Framework 4.0 或更高版本（Win8/10/11 自带；Win7 一般已装 4.x，推荐 4.5.2 或 4.8）
- 仅 64 位系统可用

【怎么用】
1. 解压到任意目录（不需要安装）。
2. 右键 GitHubAccel.exe →「以管理员身份运行」（程序也会自动请求管理员权限）。
3. 点击「启动加速」。状态变成「加速中」即可正常使用浏览器、git clone/pull、下载 Release 等。
4. 点窗口最小化或关闭按钮(×)会缩到右下角系统托盘，加速继续运行；双击托盘图标可恢复窗口。
5. 不用时在托盘图标上右键选「退出」（或点「停止加速」），会自动停止转发并恢复 hosts。

【加速了哪些域名】
github.com、www.github.com、api.github.com、gist.github.com、codeload.github.com、uploads.github.com、
raw.githubusercontent.com、gist.githubusercontent.com、objects.githubusercontent.com、
release-assets.githubusercontent.com、github.githubassets.com、avatars.githubusercontent.com、
camo.githubusercontent.com、user-images.githubusercontent.com、media.githubusercontent.com、
private-user-images.githubusercontent.com、pkg-containers.githubusercontent.com、docs.github.com、
support.github.com、githubstatus.com、ghcr.io、github.dev、alive.github.com
（共 23 个，不修改系统代理，不影响其他网站）

【工作原理（简述）】
1. 程序把上面这些域名在 hosts 里指向 127.0.0.1（改动前会备份原 hosts 到程序目录 hosts.backup）。
2. 程序在本机 443/80 端口做 TCP 直通转发：读取 TLS 握手里的 SNI 域名，通过 4 个国内 DoH 节点（阿里 223.5.5.5 / 223.6.6.6、腾讯 DNSPod 1.12.12.12 / 120.53.53.53）并行解析，并追加按域名严格匹配的 GitHub 官方实测 IP（github.com、api.github.com、codeload.github.com、raw.githubusercontent.com 等各不相同）。解析出的候选 IP 会先做一次 HTTPS HEAD 探测：返回 Fastly「500 Domain Not Found」的节点、以及 api.github.com 上指向 Web 前端的节点一律剔除；有已验证可用的节点时只使用它们。随后并发连接所有候选 IP，谁先连上就用谁，6 秒内全部连不上则清缓存重解析再试一轮。
3. 全程不解密 TLS、不安装根证书，所以不会有证书警告。
4. 转发时会把 TLS 握手里的 ALPN 改写为只协商 http/1.1（去掉 h2）。原因：Fastly 给 raw.githubusercontent.com / githubassets 等域名用的证书，SAN 同时包含 *.github.com 和 github.com；浏览器启用 HTTP/2 时会把 github.com 的请求「连接合并」复用到已有的 Fastly 连接上，而本代理按 SNI 直通固定目标，请求就会落到 Fastly 并返回「未知域名：github.com」。强制 HTTP/1.1 后浏览器不再跨域名复用连接，github.com 总是单独建连走正确目标。
5. 写入/移除 hosts 后会自动刷新系统 DNS 解析缓存，一般不用手动 ipconfig / flushdns。
6. 资源占用：整个程序只有一个进程，不启动任何子进程，不装服务或驱动；同一域名并发解析会自动合并为一次。空闲时内存约 30–45 MB、CPU 接近 0；多连接转发时线程数会短暂上升后回落。退出后不残留进程，443/80 端口立即释放。
7. 日志会同时写入程序目录的 GitHubAccel.log（超过 512KB 自动滚动为 .old），窗口缩到托盘或打不开时可直接看日志排查。

【常见问题】
1. 启动失败提示端口被占用：可能 443 被其他代理/服务占用，先关闭占用程序再试。
2. 浏览器开了「安全 DNS / DoH」：会绕过 hosts，导致加速无效，请关闭浏览器的安全 DNS 功能。
3. 某些杀软拦截 hosts 修改：请允许程序修改 hosts。
4. 程序异常退出后 hosts 里残留了条目：重新运行程序点一次「启动加速」再「停止加速」即可清理；或执行 GitHubAccel.exe --clean（需管理员）。
5. 恢复原始 hosts：程序目录下的 hosts.backup 是最开始自动备份的原文件，可手动复制回 C:\Windows\System32\drivers\etc\hosts。
6. 本机访问 GitHub 时通时不通：程序会并发尝试多个 IP 并刷新解析缓存，但如果整个网络都不通，请稍后再试。
7. 启动加速后浏览器里仍出现 Fastly 错误页「未知域名：github.com」：本版本已把 TLS 握手强制为 HTTP/1.1，浏览器不会再跨域名复用 Fastly 的 HTTP/2 连接，正常不会再出现。如果刚启动加速时仍遇到，是浏览器里加速前留下的旧连接还在复用，退出浏览器（任务管理器里结束所有浏览器进程）重开一次即可；之后可随时在程序目录 GitHubAccel.log 查看解析与连接记录（含被剔除的 Fastly 节点）。也可在 cmd 里执行 curl -I https://github.com 验证走加速是否正常。程序每次写入/移除 hosts 都会自动刷新系统 DNS 缓存，系统层面不需要手动 ipconfig /flushdns。

【源码】
源码在仓库 GitHubAccel 目录（src/ 下 5 个 C# 文件 + assets/make_icon.py 图标生成脚本），用系统自带的 .NET Framework csc 即可编译（build.bat），无第三方依赖。
