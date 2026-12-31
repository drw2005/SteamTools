GitHub 加速（便携版）v1.05 — 使用说明
==========================================

【它是什么】
一个专门加速 GitHub 的小工具，免安装、解压即用。
只做一件事：让 github.com / raw.githubusercontent.com / codeload.github.com 等 GitHub 域名在当前网络下更稳定、更快地连接。

【支持系统】
- Windows 7 SP1 x64 及以上（Win8 / Win10 / Win11 的 64 位系统均可）
- 需要 .NET Framework 4.0 或更高版本（Win8/10/11 自带；Win7 一般已装 4.x，推荐 4.8）
- 其中「图片/资源域名本地证书通道」需要 .NET Framework 4.5 及以上（Win7 装 4.8 即可）；低于 4.5 时其它加速照常工作，只有图片域名自动退回透传（raw 等图片可能无法显示）
- 仅 64 位系统可用

【怎么用】
1. 解压到任意目录（不需要安装）。
2. 右键 GitHubAccel.exe →「以管理员身份运行」（程序也会自动请求管理员权限）。
3. 点顶部蓝色大按钮「启动加速」（Fluent 强调按钮样式：圆角 5px、左侧白色闪电图标、白色粗体文字；上浅下深蓝渐变 + 顶部柔和高光 + 1px 深蓝边 + 底部投影，悬停整体提亮，按下变深并下沉 1px）。启动后按钮变成白色「停止加速」（左侧方块图标、深色文字），左上角显示「● 加速中」并在其右侧显示运行计时，即可正常使用浏览器、git clone/pull、下载 Release 等。主按钮右侧用竖线分隔，依次排着「查看 hosts」「打开日志」两个透明文字按钮（两个链接之间也有一条竖线，悬停显示浅灰圆角底）。
4. 主界面有两个标签页：
   - 「GitHub 加速」：显示当前状态摘要（加速域名数、hosts 是否写入、本地反代 443/80 是否监听）、加速域名清单（每个域名对应的本机回环 IP）和运行日志。
   - 「网络检测」：点「开始检测」逐项检查 hosts 是否写入、本机 443/80 端口、github.com 的 DNS 是否指向本机、以及 github.com / api.github.com / raw.githubusercontent.com / codeload.github.com / gist.github.com / ghcr.io / github.githubassets.com 的 HTTPS 是否可用（每项显示 ✔ 正常 / ✘ 失败 与耗时）。
5. 点窗口最小化或关闭按钮(×)会缩到右下角系统托盘，加速继续运行；双击托盘图标（或右键选「显示窗口」）恢复窗口。
6. 托盘图标右键菜单可直接「启动加速 / 停止加速」、「卸载根证书」或「退出」；退出时自动停止转发并恢复 hosts。
7. 首次点「启动加速」时程序会自动把本地根证书「GitHubAccel Local CA」加入「本机 → 受信任的根证书颁发机构」（程序以管理员身份运行，静默完成、不弹确认框）；若本机存储装不进去，会再尝试「当前用户 → 受信任的根证书颁发机构」（此时若系统弹出安全确认框，点「是」即可）。它只用于 *.githubusercontent.com 图片/资源域名的本地证书通道（见下文）。若安装失败或未被信任，本次图片域名会自动退回透传，同时程序目录会生成 GitHubAccel-LocalCA.cer 可手动导入。停止加速和退出都不删除该根证书，想移除随时用托盘菜单的「卸载根证书」，或右键以管理员身份运行程序目录里的「卸载根证书.bat」。

【加速了哪些域名】
github.com、www.github.com、api.github.com、gist.github.com、codeload.github.com、uploads.github.com、
raw.githubusercontent.com、gist.githubusercontent.com、objects.githubusercontent.com、
release-assets.githubusercontent.com、github.githubassets.com、avatars.githubusercontent.com、
camo.githubusercontent.com、user-images.githubusercontent.com、media.githubusercontent.com、
private-user-images.githubusercontent.com、pkg-containers.githubusercontent.com、docs.github.com、
support.github.com、githubstatus.com、ghcr.io、github.dev、alive.github.com
（共 23 个，不修改系统代理，不影响其他网站）

【工作原理（简述）】
1. 程序把上面这些域名在 hosts 里分别指向不同的回环 IP（github.com -> 127.0.0.1、www.github.com -> 127.0.0.2 …… 依此类推，改动前会备份原 hosts 到程序目录 hosts.backup）。每个域名用独立回环 IP，是为了防止浏览器把 github.com 的请求通过 HTTP/2「连接合并」复用到 raw.githubusercontent.com 等 Fastly 连接上（浏览器只在证书覆盖且解析到同一 IP 时才合并；Fastly 的证书 SAN 同时包含 *.github.com 和 github.com，若同用 127.0.0.1 就会被合并，github.com 落到 Fastly 后返回「未知域名」）。
2. 程序在本机所有上述回环地址的 443/80 端口做 TCP 直通转发：读取 TLS 握手里的 SNI 域名，通过 4 个国内 DoH 节点（阿里 223.5.5.5 / 223.6.6.6、腾讯 DNSPod 1.12.12.12 / 120.53.53.53）并行解析，并追加按域名严格匹配的 GitHub 官方实测 IP（github.com、api.github.com、codeload.github.com、raw.githubusercontent.com 等各不相同）。解析出的候选 IP 会先做一次 HTTPS HEAD 探测：返回 Fastly「500 Domain Not Found」的节点、以及 api.github.com 上指向 Web 前端的节点一律剔除；已验证可用的节点按探测耗时从快到慢排前，没来得及测完的节点保留在后备（不再像旧版只留已验证的那几个）；每次刷新还会与上次缓存合并，旧的可用的 IP 不会因为某次只测出 1 个节点就被丢掉。另外 github.com / api / gist / codeload / uploads 这几个域名会硬性剔除 185.199.108.0/22 等 Fastly 网段。随后把浏览器发来的 TLS ClientHello 暂存下来，同时发给最多 6 个候选 IP（滑动窗口：哪个候选失败就立刻补下一个候选，整张候选表在同一轮内试完，不再只试前 6 个）：不再以「TCP 先连上」为准，而是谁先回出第一段数据（ServerHello）谁胜出，随后原样回写给浏览器继续握手；只连上 TCP 却迟迟不回 TLS 响应的 IP 会被跳过并冷却 90 秒（期间成功的 IP 立即恢复）。约 5.3 秒内全部候选都没有 TLS 响应，就重新取一轮「DoH + 种子」候选并立即再竞速一轮（重试不再同步等探测校验，校验放到后台补做并写回缓存；不会波及其他域名）。解析结果缓存 30 分钟，到期时先返回旧结果并在后台异步刷新，不会卡住请求；启动加速时还会后台预热全部 23 个域名，第一次点开页面无需现场等待 DoH 解析与探测。加速期间另外每 2 分钟检查一次解析缓存，剩余有效期不足 10 分钟就在后台重新解析，让缓存一直保持新鲜——空闲一段时间后再访问，不会撞上「缓存刚过期、旧 IP 已失效」而首访卡几秒。
3. 图片/资源一族域名（*.githubusercontent.com：raw、camo、avatars、user-images、objects、gist、media、private-user-images、release-assets、pkg-containers）在这些网络里常被阻断——带域名 SNI 直连会被重置，185.199.108~111.133 这段 Fastly IP 也经常 TCP 都连不上。所以这一族域名单独走「本地证书通道」：程序用内嵌的本地 CA（GitHubAccel Local CA）为 *.githubusercontent.com 签发证书，在本地终结 TLS 拿到明文 HTTP 请求，再以「不带域名 SNI、忽略证书名校验」的 TLS 连 Fastly 入口 IP（23.235.37.133 为主，151.101.x / 199.232.x / 146.75.x 等备用）并按 Host 头转发，最后把响应原样回写浏览器（每个连接一个请求，Connection: close）。入口选择上会优先用上次握手成功的 IP；某个候选 TCP 通但 TLS 握手超时/失败会自动换下一个，不会卡在坏节点上。首次启动加速时会把 CA 装进「本机 → 受信任的根证书颁发机构」（装不进则退回「当前用户 → 受信任的根证书颁发机构」），所以浏览器不会报证书错误；如果 CA 安装失败或未受信任，这一族域名自动退回透传。除这一族域名外，其余域名（github.com、api、codeload、githubassets 等）仍是纯透传、不解密、不碰证书。监听只绑回环地址，局域网内其它机器访问不到。注意：CA 私钥内嵌在 exe 里（本地工具常见做法），请只在信任的机器上安装该根证书，不用时用托盘「卸载根证书」移除即可。
4. 写入/移除 hosts 后会自动刷新系统 DNS 解析缓存，一般不用手动 ipconfig /flushdns。
5. 资源占用：整个程序只有一个进程，不启动任何子进程，不装服务或驱动；同一域名并发解析会自动合并为一次。空闲时内存约 30–45 MB、CPU 接近 0；连接接入用异步回调，启动时的后台预热最多临时开 4 个线程、解析完自动结束。转发每条连接使用独立线程（不占用线程池），传输结束即释放；浏览器的 HTTP/2 长连接再多也不会把线程池占满，后加载的图片等资源不会排队超时。透传连接改成「两个方向都没有数据超过 75 秒」才整体关闭（单向空闲不会把连接半关），避免浏览器复用已被网络中间设备悄悄回收的半开连接，下次请求浏览器会自动重连。加速期间每 2 分钟在内存里检查一次解析缓存，只有剩余有效期不足 10 分钟才在后台刷新（最多 2 个临时线程，刷新完自动结束；上一轮刷新没结束会跳过本次，不会堆积线程）；停止加速或退出时定时器一并释放。点「停止加速」会主动关闭已建立的连接并释放 443/80 端口；退出后不残留进程。
6. 日志会同时写入程序目录的 GitHubAccel.log（超过 512KB 自动滚动为 .old；统一用 UTF-8 带 BOM 写入，Win7 自带记事本和 Win10/11 新版记事本都能正确显示中文，不会乱码；旧版本遗留的无 BOM 日志（UTF-8 或 GBK）首次运行时会自动转换，转换不了就改名为 GitHubAccel.log.old 另起新文件）。窗口缩到托盘或打不开时可直接看日志排查，也可点主按钮右侧的「打开日志」。

【常见问题】
1. 启动失败提示端口被占用：可能 443 被其他代理/服务占用，先关闭占用程序再试。
2. 浏览器开了「安全 DNS / DoH」：会绕过 hosts，导致加速无效，请关闭浏览器的安全 DNS 功能。
3. 某些杀软拦截 hosts 修改：请允许程序修改 hosts。
4. 程序异常退出后 hosts 里残留了条目：重新运行程序点一次「启动加速」再「停止加速」即可清理；或执行 GitHubAccel.exe --clean（需管理员）。
5. 恢复原始 hosts：程序目录下的 hosts.backup 是最开始自动备份的原文件，可手动复制回 C:\Windows\System32\drivers\etc\hosts。
6. 本机访问 GitHub 时通时不通：程序会并发尝试多个 IP 并刷新解析缓存，但如果整个网络都不通，请稍后再试。
6.1 点进某个 GitHub 项目时偶尔卡几秒、刷新后又正常：旧版在解析缓存到期时会让请求同步等待 DoH 查询和 IP 探测，且某个域名连接失败会清空所有域名的缓存。v1.03 增加了缓存定时保鲜（每 2 分钟检查、剩余不足 10 分钟后台刷新）、图片通道入口记忆与握手失败换入口。v1.04 进一步针对「TCP 能连上但 TLS 不通/卡住」的候选 IP：原来只比 TCP 谁先连上，选中的 IP 若 TLS 被重置或卡住，浏览器就会打不开且程序侧看不到任何错误；现在改为把 ClientHello 同时发给最多 6 个候选 IP，以谁先返回 ServerHello 为准，无响应的 IP 冷却 90 秒并记入日志；同时把空闲回收改为双向都空闲 75 秒才断开（避免单向超时半关连接）。v1.05 继续修「候选表缩水」：旧版探测校验只等 250ms 就把多数可用节点当未知丢掉，github.com 常只剩 1 个候选 IP，一失效就得等 2.6 秒超时再重试；现在可用节点按探测耗时排序排前、未测完的保留在后备，刷新时与旧缓存合并，重试直接竞速不再等探测、改为滑动窗口一轮试完全部候选。如果仍偶发，请看 GitHubAccel.log 里卡顿时段的「TLS 候选无响应」「TLS 上游响应慢」「重试：重新解析…」「连接失败（TLS 无响应）」「图片通道」等记录，把那段日志（含具体时间点和浏览器报错文字）发给开发者进一步定位。
7. 启动加速后浏览器里仍出现 Fastly 错误页「未知域名：github.com」：根因是浏览器把 github.com 的请求通过 HTTP/2 连接合并复用到 raw.githubusercontent.com / githubassets 等 Fastly 连接上（Fastly 证书 SAN 也覆盖 github.com）。本版本已让每个域名使用独立回环 IP，从根上避免跨域名合并；如果刚启动加速时仍遇到，是浏览器在加速前就建立好的旧连接还在被复用，退出浏览器（任务管理器里结束所有浏览器进程）重开一次即可。之后可在程序目录 GitHubAccel.log 查看解析与连接记录（含被剔除的节点）。也可在 cmd 里执行 curl -I https://github.com 验证走加速是否正常。程序每次写入/移除 hosts 都会自动刷新系统 DNS 缓存，系统层面不需要手动 ipconfig /flushdns。
8. 怎么确认加速是否生效：在程序「网络检测」标签页点「开始检测」，看 hosts、端口、DNS 和各 GitHub 域名 HTTPS 是否全部显示「✔ 正常」；也可以打开 cmd 执行 ping github.com（应显示 127.0.0.x）和 curl -I https://github.com（应返回 200/301）。
9. 根证书会不会弹框：首次「启动加速」时程序会自动把内嵌的本地根证书（GitHubAccel Local CA，只用于 *.githubusercontent.com 图片域名的本地证书转发）加入「本机 → 受信任的根证书颁发机构」，程序以管理员身份运行，静默完成不弹框；如果本机存储装不进去，会再尝试「当前用户 → 受信任的根证书颁发机构」，这时若 Windows 弹出安全确认框，点「是」继续，点「否」则图片域名退回透传。之后可在托盘右键「卸载根证书」，或右键以管理员身份运行程序目录里的「卸载根证书.bat」彻底移除（建议先退出 GitHubAccel 并关闭浏览器）。
10. 项目页里图片仍打叉：先重启一次浏览器（让它丢掉加速前的旧连接/旧证书校验缓存）再开项目页；仍不行就看程序目录 GitHubAccel.log，应有「图片域名通道已启用」以及「图片通道异常/中断」等记录。

【源码】
源码在仓库 GitHubAccel 目录（src/ 下 10 个 C# 文件：Program、HostsManager、GitHubProxy、SniParser、DohResolver、NetworkTest、MitmTunnel、CertManager、LocalCerts.g.cs、Version.g.cs，另有 assets/make_icon.py 图标生成脚本），用系统自带的 .NET Framework csc 即可编译（build.bat），无第三方依赖。
