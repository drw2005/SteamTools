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
github.com、www.github.com、api.github.com、gist.github.com、codeload.github.com、
raw.githubusercontent.com、gist.githubusercontent.com、objects.githubusercontent.com、
release-assets.githubusercontent.com、github.githubassets.com、avatars.githubusercontent.com、
camo.githubusercontent.com、user-images.githubusercontent.com、media.githubusercontent.com、
private-user-images.githubusercontent.com、uploads.github.com、github.dev、github.io、www.github.io
（共 19 个，不修改系统代理，不影响其他网站）

【工作原理（简述）】
1. 程序把上面这些域名在 hosts 里指向 127.0.0.1（改动前会备份原 hosts 到程序目录 hosts.backup）。
2. 程序在本机 443/80 端口做 TCP 直通转发：读取 TLS 握手里的 SNI 域名，通过 DoH（阿里/腾讯 DNSPod/Cloudflare/Google 多源并行解析，失败回退系统 DNS）拿到 GitHub 的真实 IP，再原样转发加密流量。
3. 全程不解密 TLS、不安装根证书，所以不会有证书警告；遇到某个 IP 不通会自动换下一个并重试。

【常见问题】
1. 启动失败提示端口被占用：可能 443 被其他代理/服务占用，先关闭占用程序再试。
2. 浏览器开了「安全 DNS / DoH」：会绕过 hosts，导致加速无效，请关闭浏览器的安全 DNS 功能。
3. 某些杀软拦截 hosts 修改：请允许程序修改 hosts。
4. 程序异常退出后 hosts 里残留了条目：重新运行程序点一次「启动加速」再「停止加速」即可清理；或执行 GitHubAccel.exe --clean（需管理员）。
5. 恢复原始 hosts：程序目录下的 hosts.backup 是最开始自动备份的原文件，可手动复制回 C:\Windows\System32\drivers\etc\hosts。
6. 本机访问 GitHub 时通时不通：程序会多 IP 重试并刷新解析缓存，但如果整个网络都不通，请稍后再试。

【源码】
源码在仓库 GitHubAccel 目录（src/ 下 5 个 C# 文件 + assets/make_icon.py 图标生成脚本），用系统自带的 .NET Framework csc 即可编译（build.bat），无第三方依赖。
