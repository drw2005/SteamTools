using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

[assembly: AssemblyTitle("GitHub 加速")]
[assembly: AssemblyDescription("GitHub 专用本地加速（便携版）")]
[assembly: AssemblyProduct("GitHubAccel")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace GitHubAccel
{
    static class Program
    {
        /// <summary>需要写入 hosts 的 GitHub 相关域名。</summary>
        public static readonly string[] Domains = new string[]
        {
            "github.com",
            "www.github.com",
            "api.github.com",
            "gist.github.com",
            "codeload.github.com",
            "uploads.github.com",
            "raw.githubusercontent.com",
            "gist.githubusercontent.com",
            "objects.githubusercontent.com",
            "release-assets.githubusercontent.com",
            "github.githubassets.com",
            "avatars.githubusercontent.com",
            "camo.githubusercontent.com",
            "user-images.githubusercontent.com",
            "media.githubusercontent.com",
            "private-user-images.githubusercontent.com",
            "pkg-containers.githubusercontent.com",
            "docs.github.com",
            "support.github.com",
            "githubstatus.com",
            "ghcr.io",
            "github.dev",
            "alive.github.com"
        };

        [STAThread]
        static void Main(string[] args)
        {
            if (args != null && args.Length > 0 && string.Equals(args[0], "--clean", StringComparison.OrdinalIgnoreCase))
            {
                try { HostsManager.RemoveBlock(null); } catch { }
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // 解析/探测/转发里有阻塞等待，提高线程池最小线程数，避免浏览器并发连接把线程池占满造成整页卡顿
            try { System.Threading.ThreadPool.SetMinThreads(64, 64); } catch { }
            Application.Run(new MainForm());
        }
    }

    sealed class MainForm : Form
    {
        // 配色（参考 Win10 版 Fluent 风格）
        static readonly Color OkGreen = Color.FromArgb(16, 124, 16);
        static readonly Color FailRed = Color.FromArgb(196, 43, 28);
        static readonly Color SubtleGray = Color.FromArgb(96, 96, 96);
        static readonly Color TopBack = Color.FromArgb(246, 248, 250);

        readonly GitHubProxy proxy;

        // 顶部状态区
        Label lblStatus;
        Label lblTimer;
        Label lblSub;
        SoftButton btnToggle;
        Panel sepLinks;
        Panel sepLinks2;
        LinkText btnLog;
        LinkText btnHosts;

        // Tab 1：加速
        TabControl tabs;
        TabPage tab1;
        TabPage tab2;
        Label lblAccelSummary;
        ListView lvDomains;
        TextBox txtLog;

        // Tab 2：网络检测
        Label lblNetHint;
        Button btnNetTest;
        ListView lvNet;
        bool netTesting;

        // 托盘
        NotifyIcon tray;
        ToolStripMenuItem miToggle;

        // 状态
        bool running;
        bool busy;
        bool exiting;
        bool trayTipShown;
        bool hiding;
        DateTime startTime;
        Timer uiTimer;

        static readonly object logFileLock = new object();
        static string logFilePath;

        public MainForm()
        {
            proxy = new GitHubProxy(Log);

            Text = "GitHub 加速（便携版） v" + AppInfo.Version;
            ClientSize = new Size(760, 580);
            MinimumSize = new Size(700, 520);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei", 9F);
            BackColor = Color.White;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            BuildTopPanel();
            BuildTabs();
            BuildTray();
            FillDomains();

            // 先加 Fill 的 tabs，再加 Dock Top 的顶部面板
            Controls.Add(tabs);
            Controls.Add(pnlTop);

            uiTimer = new Timer();
            uiTimer.Interval = 1000;
            uiTimer.Tick += delegate { UpdateSubLabel(); };

            FormClosing += delegate (object sender, FormClosingEventArgs e)
            {
                // 用户点关闭按钮(×)时隐藏到托盘、保持加速；只有托盘菜单「退出」才真正退出并恢复 hosts
                if (!exiting && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    HideToTray();
                    return;
                }
                if (running) StopAccel(false);
                try { uiTimer.Stop(); uiTimer.Dispose(); } catch { }
                try { tray.Visible = false; tray.Dispose(); } catch { }
            };

            // 点最小化按钮时也隐藏到右下角托盘
            Resize += delegate
            {
                if (!exiting && !hiding && Visible && WindowState == FormWindowState.Minimized)
                {
                    HideToTray();
                }
            };

            Shown += delegate
            {
                LayoutTopPanel();
                LayoutTab1();
                LayoutTab2();
                UpdateUiState();
                Log("GitHubAccel v" + AppInfo.Version + " 就绪。点击右上角「启动加速」后，会写入 hosts 并启动本地 443/80 转发。");
                Log("日志同时写入：" + LogFilePath());
                Log("关闭或最小化窗口会缩到右下角托盘，加速继续运行；真正退出请用托盘图标右键菜单的「退出」。");
                if (HostsManager.HasBlock())
                {
                    Log("检测到 hosts 中残留上次的加速条目，启动时会自动覆盖清理。");
                }
            };
        }

        Panel pnlTop;

        void BuildTopPanel()
        {
            pnlTop = new Panel();
            pnlTop.Dock = DockStyle.Top;
            pnlTop.Height = 92;
            pnlTop.BackColor = TopBack;
            pnlTop.Paint += delegate (object sender, PaintEventArgs e)
            {
                using (Pen p = new Pen(Color.FromArgb(224, 224, 224)))
                {
                    e.Graphics.DrawLine(p, 0, pnlTop.Height - 1, pnlTop.Width, pnlTop.Height - 1);
                }
            };

            lblStatus = new Label();
            lblStatus.Font = new Font("Microsoft YaHei", 14F, FontStyle.Bold);
            lblStatus.Text = "● 未启动";
            lblStatus.ForeColor = FailRed;
            lblStatus.BackColor = Color.Transparent;
            lblStatus.AutoSize = false;

            // 运行计时：从主按钮里挪出来，放在「加速中」右侧（与状态同色的小号粗体）
            lblTimer = new Label();
            lblTimer.Font = new Font("Microsoft YaHei", 11F, FontStyle.Bold);
            lblTimer.ForeColor = OkGreen;
            lblTimer.BackColor = Color.Transparent;
            lblTimer.AutoSize = false;
            lblTimer.Text = "";
            lblTimer.Visible = false;

            lblSub = new Label();
            lblSub.Font = new Font("Microsoft YaHei", 9F);
            lblSub.Text = "仅加速 GitHub（" + Program.Domains.Length + " 个域名），不改系统代理";
            lblSub.ForeColor = SubtleGray;
            lblSub.BackColor = Color.Transparent;
            lblSub.AutoSize = false;
            lblSub.AutoEllipsis = false;

            // 主按钮：Fluent 风格两态按钮——启动为蓝色强调按钮，停止为白色中性按钮（计时已移到状态栏，不再内嵌徽章）
            btnToggle = new SoftButton(TopBack);
            btnToggle.Text = "启动加速";
            btnToggle.Font = new Font("Microsoft YaHei", 10.5F, FontStyle.Bold);
            btnToggle.Click += delegate { ToggleAccel(); };

            // 主按钮右侧的竖线分隔与两个透明文字按钮（对齐 Win10 版 ActionContent 排布）：
            // 主按钮 | 查看 hosts | 打开日志
            sepLinks = new Panel();
            sepLinks.BackColor = Color.FromArgb(209, 209, 209);
            sepLinks.TabStop = false;

            sepLinks2 = new Panel();
            sepLinks2.BackColor = Color.FromArgb(209, 209, 209);
            sepLinks2.TabStop = false;

            btnLog = new LinkText(TopBack);
            btnLog.Text = "打开日志";
            btnLog.Font = new Font("Microsoft YaHei", 9F);
            btnLog.Click += delegate { OpenPath(LogFilePath()); };

            btnHosts = new LinkText(TopBack);
            btnHosts.Text = "查看 hosts";
            btnHosts.Font = new Font("Microsoft YaHei", 9F);
            btnHosts.Click += delegate
            {
                try { Process.Start("notepad.exe", HostsManager.HostsPath); }
                catch (Exception ex) { Log("打开 hosts 失败：" + ex.Message); }
            };

            pnlTop.Controls.Add(lblStatus);
            pnlTop.Controls.Add(lblTimer);
            pnlTop.Controls.Add(lblSub);
            pnlTop.Controls.Add(btnToggle);
            pnlTop.Controls.Add(sepLinks);
            pnlTop.Controls.Add(sepLinks2);
            pnlTop.Controls.Add(btnLog);
            pnlTop.Controls.Add(btnHosts);

            // 不用 Anchor：控件在父容器还没完成布局（Width=0/默认值）时就设 Anchor，
            // WinForms 会按当时的父宽度算锚定偏移，父容器变宽后按钮被推到窗口右侧外面看不见。
            // 改为在 Resize 时按实际宽度重新摆放。
            pnlTop.Resize += delegate { LayoutTopPanel(); };
            LayoutTopPanel();
        }

        void LayoutTopPanel()
        {
            int w = pnlTop.ClientSize.Width;
            int h = pnlTop.ClientSize.Height;
            if (w <= 0 || h <= 0) return;
            int right = w - 12; // 整体再向右挪一点（原 w - 24，右侧留白偏多）

            // 按文字实际像素宽度排布（系统开了 125%/150% 缩放时字体像素会变大，不能写死宽度）：
            // 主按钮 | 查看 hosts | 打开日志
            TextFormatFlags nf = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
            Size sLog = TextRenderer.MeasureText(btnLog.Text, btnLog.Font, new Size(1000, 100), nf);
            Size sHosts = TextRenderer.MeasureText(btnHosts.Text, btnHosts.Font, new Size(1000, 100), nf);

            int btnH = 44;
            int btnW = btnToggle.PreferredWidth;
            int linkH = Math.Max(32, Math.Max(sLog.Height, sHosts.Height) + 12);
            int wLog = sLog.Width + 16;
            int wHosts = sHosts.Width + 16;
            int gap = 8;
            int sepW = 1;

            int total = btnW + gap + sepW + gap + wHosts + gap + sepW + gap + wLog;
            int x = right - total;

            btnToggle.SetBounds(x, (h - btnH) / 2, btnW, btnH);
            x += btnW + gap;
            sepLinks.SetBounds(x, (h - 18) / 2, sepW, 18);
            x += sepW + gap;
            btnHosts.SetBounds(x, (h - linkH) / 2, wHosts, linkH);
            x += wHosts + gap;
            sepLinks2.SetBounds(x, (h - 18) / 2, sepW, 18);
            x += sepW + gap;
            btnLog.SetBounds(x, (h - linkH) / 2, wLog, linkH);

            // 左侧状态区：右边界不能压到主按钮（留 16px），状态、计时、副标题都在这个范围内排
            int avail = Math.Max(80, btnToggle.Left - 16 - 22);

            Size sStatus = TextRenderer.MeasureText(lblStatus.Text, lblStatus.Font, new Size(1000, 100), nf);
            Size sTimer = TextRenderer.MeasureText("00:00:00", lblTimer.Font, new Size(1000, 100), nf);
            lblStatus.SetBounds(20, 12, sStatus.Width + 10, 34);
            lblTimer.SetBounds(20 + sStatus.Width + 16, 17, sTimer.Width + 8, 26);

            // 副标题：完整文案在可用宽度内放得下就显示完整版；放不下（如高 DPI 缩放）自动换精简版，
            // 不再出现标签宽度不够把「不改系统代理」裁掉半句的问题。
            string subFull = "仅加速 GitHub（" + Program.Domains.Length + " 个域名），不改系统代理";
            string subShort = "GitHub " + Program.Domains.Length + " 个域名，不改系统代理";
            int needFull = TextRenderer.MeasureText(subFull, lblSub.Font, new Size(1000, 100), nf).Width + 8;
            string subText = needFull <= avail ? subFull : subShort;
            if (lblSub.Text != subText) lblSub.Text = subText;
            lblSub.SetBounds(22, 50, avail, 22);
        }

        void BuildTabs()
        {
            tabs = new TabControl();
            tabs.Dock = DockStyle.Fill;
            tabs.Font = new Font("Microsoft YaHei", 9F);
            tabs.Padding = new Point(14, 6);

            // ---------- Tab 1: GitHub 加速 ----------
            tab1 = new TabPage("GitHub 加速");
            tab1.BackColor = Color.White;

            lblAccelSummary = new Label();
            lblAccelSummary.ForeColor = SubtleGray;
            lblAccelSummary.Text = "";

            lvDomains = new ListView();
            lvDomains.View = View.Details;
            lvDomains.FullRowSelect = true;
            lvDomains.GridLines = true;
            lvDomains.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            lvDomains.MultiSelect = false;
            lvDomains.HideSelection = true;
            lvDomains.Columns.Add("加速域名", 320);
            lvDomains.Columns.Add("本机指向", 220);
            lvDomains.Columns.Add("说明", 170);

            Label lblLogTitle = new Label();
            lblLogTitle.SetBounds(14, 194, 200, 18);
            lblLogTitle.Text = "运行日志";
            lblLogTitle.ForeColor = SubtleGray;

            txtLog = new TextBox();
            txtLog.Multiline = true;
            txtLog.ReadOnly = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.WordWrap = false;
            txtLog.BackColor = Color.White;
            txtLog.Font = new Font("Consolas", 8.5F);

            tab1.Controls.Add(lblAccelSummary);
            tab1.Controls.Add(lvDomains);
            tab1.Controls.Add(lblLogTitle);
            tab1.Controls.Add(txtLog);
            tab1.Resize += delegate { LayoutTab1(); };

            // ---------- Tab 2: 网络检测 ----------
            tab2 = new TabPage("网络检测");
            tab2.BackColor = Color.White;

            lblNetHint = new Label();
            lblNetHint.ForeColor = SubtleGray;
            lblNetHint.Text = "先点右上角「启动加速」，再点右侧「开始检测」。";

            btnNetTest = new Button();
            btnNetTest.Text = "开始检测";
            btnNetTest.Font = new Font("Microsoft YaHei", 9F);
            btnNetTest.FlatStyle = FlatStyle.Flat;
            btnNetTest.FlatAppearance.BorderColor = Color.FromArgb(200, 200, 200);
            btnNetTest.FlatAppearance.MouseOverBackColor = Color.FromArgb(240, 246, 252);
            btnNetTest.BackColor = Color.White;
            btnNetTest.Cursor = Cursors.Hand;
            btnNetTest.Click += delegate { RunNetworkTest(); };

            lvNet = new ListView();
            lvNet.View = View.Details;
            lvNet.FullRowSelect = true;
            lvNet.GridLines = true;
            lvNet.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            lvNet.MultiSelect = false;
            lvNet.HideSelection = true;
            lvNet.Columns.Add("检测项", 200);
            lvNet.Columns.Add("结果", 80);
            lvNet.Columns.Add("耗时", 80);
            lvNet.Columns.Add("说明", 350);

            tab2.Controls.Add(lblNetHint);
            tab2.Controls.Add(btnNetTest);
            tab2.Controls.Add(lvNet);
            tab2.Resize += delegate { LayoutTab2(); };

            tabs.TabPages.Add(tab1);
            tabs.TabPages.Add(tab2);
            tabs.Resize += delegate { LayoutTab1(); LayoutTab2(); };
        }

        void LayoutTab1()
        {
            int w = tab1.ClientSize.Width, h = tab1.ClientSize.Height;
            if (w <= 0 || h <= 0) return;
            lblAccelSummary.SetBounds(14, 10, Math.Max(80, w - 28), 20);
            lvDomains.SetBounds(14, 36, Math.Max(200, w - 28), 150);
            txtLog.SetBounds(14, 214, Math.Max(200, w - 28), Math.Max(60, h - 214 - 12));
        }

        void LayoutTab2()
        {
            int w = tab2.ClientSize.Width, h = tab2.ClientSize.Height;
            if (w <= 0 || h <= 0) return;
            Size bs = TextRenderer.MeasureText("重新检测", btnNetTest.Font, new Size(1000, 100),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            int bw = Math.Max(96, bs.Width + 26);
            int bh = Math.Max(30, bs.Height + 12);
            lblNetHint.SetBounds(14, 13, Math.Max(80, w - bw - 40), 20);
            btnNetTest.SetBounds(Math.Max(14 + 120, w - bw - 12), 6, bw, bh);
            int listTop = Math.Max(44, 6 + bh + 8);
            lvNet.SetBounds(14, listTop, Math.Max(200, w - 28), Math.Max(80, h - listTop - 10));
        }

        void BuildTray()
        {
            tray = new NotifyIcon();
            try { tray.Icon = Icon; } catch { tray.Icon = SystemIcons.Shield; }
            tray.Text = "GitHub 加速 v" + AppInfo.Version;
            ContextMenuStrip menu = new ContextMenuStrip();

            ToolStripMenuItem miShow = new ToolStripMenuItem("显示窗口");
            miShow.Click += delegate { ShowWindow(); };

            miToggle = new ToolStripMenuItem("启动加速");
            miToggle.Click += delegate { ToggleAccel(); };

            ToolStripMenuItem miRemoveCert = new ToolStripMenuItem("卸载根证书");
            miRemoveCert.Click += delegate
            {
                bool ok = CertManager.UninstallCa(Log);
                if (ok)
                {
                    // 证书已卸载，浏览器不再信任本地证书；同步关闭图片域名本地终结通道，
                    // 避免继续用它握手失败刷屏日志（图片域名退回透传；重新启动加速会重新装回证书并启用）
                    try { proxy.SetMitmCertificate(null); } catch { }
                    if (running) Log("根证书已卸载：图片域名通道已关闭（*.githubusercontent.com 退回透传）。重新启动加速会自动重新安装证书并恢复图片通道。");
                }
                try { tray.ShowBalloonTip(2000, "GitHub 加速", ok ? "已卸载本地根证书（图片通道已关闭）" : "根证书未卸载，详见日志", ToolTipIcon.Info); } catch { }
            };

            ToolStripMenuItem miExit = new ToolStripMenuItem("退出");
            miExit.Click += delegate { exiting = true; Close(); };

            menu.Items.Add(miShow);
            menu.Items.Add(miToggle);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(miRemoveCert);
            menu.Items.Add(miExit);
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { ShowWindow(); };
            tray.Visible = true;
        }

        void FillDomains()
        {
            lvDomains.BeginUpdate();
            lvDomains.Items.Clear();
            for (int i = 0; i < Program.Domains.Length; i++)
            {
                ListViewItem item = new ListViewItem(Program.Domains[i]);
                item.SubItems.Add(HostsManager.LoopbackIp(i));
                item.SubItems.Add(i == 0 ? "主站" : (Program.Domains[i] == "api.github.com" ? "API" : ""));
                lvDomains.Items.Add(item);
            }
            lvDomains.EndUpdate();
        }

        void UpdateSubLabel()
        {
            // 运行计时显示在「加速中」右侧的小标签里（不再放在主按钮内嵌徽章）
            if (running)
            {
                TimeSpan ts = DateTime.Now - startTime;
                lblTimer.Text = ts.ToString(@"hh\:mm\:ss");
                lblTimer.Visible = true;
            }
            else
            {
                lblTimer.Text = "";
                lblTimer.Visible = false;
            }
        }

        void UpdateUiState()
        {
            if (running)
            {
                lblStatus.Text = "● 加速中";
                lblStatus.ForeColor = OkGreen;
                btnToggle.Text = "停止加速";
                btnToggle.Accent = false;
                btnToggle.StopIcon = true;
                miToggle.Text = "停止加速";
                Text = "GitHub 加速（便携版） v" + AppInfo.Version + " - 加速中";
            }
            else
            {
                lblStatus.Text = "● 未启动";
                lblStatus.ForeColor = FailRed;
                btnToggle.Text = "启动加速";
                btnToggle.Accent = true;
                btnToggle.StopIcon = false;
                miToggle.Text = "启动加速";
                Text = "GitHub 加速（便携版） v" + AppInfo.Version + " - 未启动";
            }
            btnToggle.Enabled = !busy;
            try
            {
                tray.Text = running ? "GitHub 加速 - 加速中" : "GitHub 加速 - 未启动";
            }
            catch { }
            UpdateSubLabel();
            LayoutTopPanel();
            RefreshSummary();
        }

        void RefreshSummary()
        {
            bool hasBlock = false;
            try { hasBlock = HostsManager.HasBlock(); } catch { }
            lblAccelSummary.Text = "加速域名 " + Program.Domains.Length + " 个 · hosts：" + (hasBlock ? "已写入" : "未写入")
                + " · 本地反代：" + (running ? "443/80 监听中" : "未启动") + " · 图片域名走本地证书，其余透传";
        }

        void ToggleAccel()
        {
            if (busy) return;
            if (running) StopAccel(true);
            else StartAccel();
        }

        void ShowWindow()
        {
            if (exiting) return;
            // 先 Show 再恢复 Normal：如果窗体是在最小化状态下被隐藏的，
            // 只改 WindowState 再 Show 不可靠，Win7 下会按"最小化"恢复，只出现任务栏按钮、窗口不弹出。
            Show();
            if (WindowState != FormWindowState.Normal)
                WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
            // 从托盘恢复时前台窗口权限受限，短暂置顶一次确保窗口真正弹到最前
            try { TopMost = true; TopMost = false; } catch { }
        }

        void HideToTray()
        {
            if (hiding || exiting) return;
            hiding = true;
            try
            {
                // 隐藏前把最小化状态复位，不要带着 Minimized 状态进托盘
                if (WindowState == FormWindowState.Minimized)
                    WindowState = FormWindowState.Normal;
                Hide();
            }
            finally
            {
                hiding = false;
            }
            if (trayTipShown) return;
            trayTipShown = true;
            try
            {
                tray.ShowBalloonTip(2000, "GitHub 加速", "已最小化到右下角托盘，加速仍在运行。右键托盘图标可停止加速或退出。", ToolTipIcon.Info);
            }
            catch { }
        }

        void StartAccel()
        {
            if (busy || running) return;
            busy = true;
            UpdateUiState();
            try
            {
                Log("正在启动本地反代...");
                // 图片/资源域名（*.githubusercontent.com）的本地 TLS 终结：
                // 需要 .NET 4.5+ 与受信任的本地根证书；条件不满足时自动退回透传，不影响其它域名。
                try
                {
                    proxy.SetMitmCertificate(null);
                    if (!CertManager.Net45OrLater)
                    {
                        Log("提示：当前 .NET Framework 为 " + CertManager.NetVersionText + "（低于 4.5），图片域名继续透传，raw 等图片可能无法加载；安装 .NET 4.5+ 后自动启用。");
                    }
                    else if (CertManager.EnsureCaInstalled(Log))
                    {
                        proxy.SetMitmCertificate(CertManager.GetServerCert());
                        Log("图片域名通道已启用：*.githubusercontent.com 在本地解密后经 Fastly 入口转发（其余域名仍透传、不解密）。");
                    }
                    else
                    {
                        Log("提示：本地根证书未受信任，图片域名暂时沿用透传模式（raw 等图片可能无法加载）。");
                    }
                }
                catch (Exception ex)
                {
                    proxy.SetMitmCertificate(null);
                    Log("初始化图片通道失败（继续透传）：" + ex.Message);
                }
                List<IPAddress> bindIps = new List<IPAddress>();
                for (int i = 0; i < Program.Domains.Length; i++)
                    bindIps.Add(IPAddress.Parse(HostsManager.LoopbackIp(i)));
                proxy.Start(bindIps, Program.Domains);
                HostsManager.Apply(Program.Domains, Log);
                // 后台预热解析全部加速域名，第一次打开页面不再现场等 DoH/探测
                try { DohResolver.Prewarm(Program.Domains); } catch { }
                // 定时让解析缓存保持新鲜：空闲一段时间后再访问也是直接命中新鲜 IP，
                // 不会撞上缓存刚过期、旧 IP 已失效导致首访卡几秒
                try { DohResolver.StartKeepFresh(Program.Domains, 120000); } catch { }
                running = true;
                busy = false;
                startTime = DateTime.Now;
                UpdateUiState();
                uiTimer.Start();
                Log("加速已开启。若浏览器开启「安全 DNS / DoH」可能绕过 hosts，请关闭后重试。");
                try { tray.ShowBalloonTip(1500, "GitHub 加速", "加速已开启", ToolTipIcon.Info); } catch { }
            }
            catch (Exception ex)
            {
                Log("启动失败：" + ex.Message);
                try { proxy.Stop(); } catch { }
                try { HostsManager.RemoveBlock(null); } catch { }
                running = false;
                busy = false;
                UpdateUiState();
                MessageBox.Show(this, "启动失败：\r\n" + ex.Message + "\r\n\r\n请确认已以管理员身份运行，且 443 端口未被其他程序占用。", "GitHub 加速", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        void StopAccel(bool updateUi)
        {
            try { DohResolver.StopKeepFresh(); } catch { }
            try { HostsManager.RemoveBlock(Log); } catch (Exception ex) { Log("恢复 hosts 失败：" + ex.Message); }
            try { proxy.Stop(); } catch { }
            running = false;
            if (updateUi)
            {
                uiTimer.Stop();
                UpdateUiState();
                Log("加速已停止，hosts 已恢复。");
            }
        }

        void RunNetworkTest()
        {
            if (netTesting) return;
            netTesting = true;
            btnNetTest.Enabled = false;
            btnNetTest.Text = "检测中...";
            lvNet.Items.Clear();
            NetworkTest.Run(delegate (string name, bool ok, long ms, string detail)
            {
                if (IsDisposed || !IsHandleCreated) return;
                try
                {
                    BeginInvoke(new Action<string, bool, long, string>(AddNetResult), name, ok, ms, detail);
                }
                catch { }
            });
        }

        void AddNetResult(string name, bool ok, long ms, string detail)
        {
            try
            {
                ListViewItem item = new ListViewItem(name);
                item.UseItemStyleForSubItems = false;
                item.SubItems.Add(ok ? "✔ 正常" : "✘ 失败");
                item.SubItems[1].ForeColor = ok ? OkGreen : FailRed;
                item.SubItems.Add(ms > 0 ? (ms + " ms") : "-");
                item.SubItems.Add(detail ?? "");
                lvNet.Items.Add(item);
                item.EnsureVisible();

                // 全部检测项到齐后恢复按钮
                if (lvNet.Items.Count >= 3 + 1 + NetworkTest.TestHosts.Length)
                {
                    netTesting = false;
                    btnNetTest.Enabled = true;
                    btnNetTest.Text = "重新检测";
                }
            }
            catch { }
        }

        static void OpenPath(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return;
                if (!File.Exists(path)) File.AppendAllText(path, "");
                Process.Start("notepad.exe", path);
            }
            catch { }
        }

        static string LogFilePath()
        {
            if (logFilePath != null) return logFilePath;
            try
            {
                string p = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "GitHubAccel.log");
                File.AppendAllText(p, "");
                logFilePath = p;
            }
            catch
            {
                try { logFilePath = Path.Combine(Path.GetTempPath(), "GitHubAccel.log"); }
                catch { logFilePath = ""; }
            }
            return logFilePath;
        }

        static bool logEncodingChecked;
        static readonly byte[] LogBom = new byte[] { 0xEF, 0xBB, 0xBF };
        static readonly Encoding LogUtf8NoBom = new UTF8Encoding(false, false);
        static readonly Encoding LogUtf8Strict = new UTF8Encoding(false, true);
        static readonly Encoding LogGbk = Encoding.GetEncoding(936);

        /// <summary>日志统一为 UTF-8 带 BOM：Win7 自带记事本和 Win10/11 的新版记事本都能正确识别中文，不会乱码。
        /// 旧版本留下的无 BOM 日志（之前是 UTF-8 或 GBK）首次运行时自动转换；实在识别不了就改名另起新文件。</summary>
        static void EnsureLogEncoding()
        {
            if (logEncodingChecked) return;
            logEncodingChecked = true;
            try
            {
                string p = LogFilePath();
                if (string.IsNullOrEmpty(p) || !File.Exists(p)) return;
                byte[] bytes;
                using (FileStream fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    int len = (int)Math.Min(fs.Length, 4 * 1024 * 1024);
                    if (len <= 0) return;
                    bytes = new byte[len];
                    int n = 0;
                    while (n < len)
                    {
                        int r = fs.Read(bytes, n, len - n);
                        if (r <= 0) break;
                        n += r;
                    }
                    if (n <= 0) return;
                    if (n != len) { byte[] tmp = new byte[n]; Buffer.BlockCopy(bytes, 0, tmp, 0, n); bytes = tmp; }
                }
                if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return; // 已是 UTF-8 BOM

                string text = null;
                try { text = LogUtf8Strict.GetString(bytes); }
                catch { }
                if (text == null)
                {
                    try { text = LogGbk.GetString(bytes); }
                    catch { }
                }
                if (text == null)
                {
                    string bad = p + ".old";
                    try { if (File.Exists(bad)) File.Delete(bad); } catch { }
                    try { File.Move(p, bad); } catch { }
                    return;
                }
                text = text.TrimStart('\uFEFF');
                byte[] body = LogUtf8NoBom.GetBytes(text);
                bool ok = false;
                try
                {
                    using (FileStream fs = new FileStream(p, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                    {
                        fs.Write(LogBom, 0, LogBom.Length);
                        fs.Write(body, 0, body.Length);
                    }
                    ok = true;
                }
                catch { }
                if (!ok)
                {
                    // 文件被别的程序占着改不了：改名另起，避免新旧编码混在一个文件里
                    string old = p + ".old";
                    try { if (File.Exists(old)) File.Delete(old); } catch { }
                    try { File.Move(p, old); } catch { }
                }
            }
            catch { }
        }

        static void AppendToLogFile(string line)
        {
            try
            {
                string p = LogFilePath();
                if (string.IsNullOrEmpty(p)) return;
                lock (logFileLock)
                {
                    try
                    {
                        EnsureLogEncoding();
                        // 超过 512KB 滚动一次，避免日志无限增长
                        FileInfo fi = new FileInfo(p);
                        if (fi.Exists && fi.Length > 512 * 1024)
                        {
                            string old = p + ".old";
                            try { if (File.Exists(old)) File.Delete(old); } catch { }
                            try { File.Move(p, old); } catch { }
                        }
                        byte[] body = LogUtf8NoBom.GetBytes(line);
                        using (FileStream fs = new FileStream(p, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                        {
                            if (fs.Length == 0) fs.Write(LogBom, 0, LogBom.Length);
                            fs.Write(body, 0, body.Length);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        void Log(string msg)
        {
            // 同时写一份到程序目录的 GitHubAccel.log，窗口缩到托盘或显示异常时也能查看
            AppendToLogFile("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + msg + "\r\n");
            LogUi(msg);
        }

        void LogUi(string msg)
        {
            if (txtLog == null) return;
            try
            {
                if (InvokeRequired) { BeginInvoke(new Action<string>(LogUi), msg); return; }
                string line = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + msg + "\r\n";
                if (txtLog.TextLength > 40000) txtLog.Text = "";
                txtLog.AppendText(line);
            }
            catch { }
        }
    }

    /// <summary>
    /// 主操作按钮：Fluent 风格两态按钮。
    /// 启动加速 = 蓝色强调实心按钮（上浅下深蓝渐变 + 顶部柔和高光 + 1px 深蓝边 + 底部投影 + 白色图标/文字）；
    /// 停止加速 = 白色中性按钮（白到极浅灰渐变 + 浅灰边 + 轻投影 + 深色图标/文字）。
    /// 圆角 5px；悬停整体提亮，按下变深并下沉 1px（无高光无投影）。边框一律用外/内圆角奇偶填充留 1px 环
    /// （不用 Pen 描边，避免圆角处出现方形深色边线）。
    /// </summary>
    sealed class SoftButton : Control
    {
        // 蓝色强调（启动加速）
        static readonly Color AccentFore = Color.White;
        static readonly Color AccentBorder = Color.FromArgb(12, 92, 170);
        static readonly Color AccentTop = Color.FromArgb(40, 130, 217);
        static readonly Color AccentBottom = Color.FromArgb(13, 101, 185);
        static readonly Color AccentHoverBorder = Color.FromArgb(10, 84, 156);
        static readonly Color AccentHoverTop = Color.FromArgb(58, 145, 230);
        static readonly Color AccentHoverBottom = Color.FromArgb(18, 112, 201);
        static readonly Color AccentPressedBorder = Color.FromArgb(8, 74, 138);
        static readonly Color AccentPressedTop = Color.FromArgb(10, 80, 150);
        static readonly Color AccentPressedBottom = Color.FromArgb(14, 96, 172);
        static readonly Color AccentDisabledBorder = Color.FromArgb(196, 204, 214);
        static readonly Color AccentDisabledTop = Color.FromArgb(232, 236, 242);
        static readonly Color AccentDisabledBottom = Color.FromArgb(220, 226, 234);
        static readonly Color AccentDisabledFore = Color.FromArgb(146, 154, 164);

        // 白色中性（停止加速）
        static readonly Color NeutralFore = Color.FromArgb(26, 26, 26);
        static readonly Color NeutralBorder = Color.FromArgb(201, 206, 214);
        static readonly Color NeutralTop = Color.White;
        static readonly Color NeutralBottom = Color.FromArgb(245, 247, 250);
        static readonly Color NeutralHoverBorder = Color.FromArgb(184, 191, 200);
        static readonly Color NeutralHoverTop = Color.FromArgb(252, 253, 254);
        static readonly Color NeutralHoverBottom = Color.FromArgb(238, 242, 247);
        static readonly Color NeutralPressedBorder = Color.FromArgb(176, 183, 193);
        static readonly Color NeutralPressedTop = Color.FromArgb(229, 235, 242);
        static readonly Color NeutralPressedBottom = Color.FromArgb(240, 244, 248);
        static readonly Color NeutralDisabledBorder = Color.FromArgb(224, 224, 224);
        static readonly Color NeutralDisabledTop = Color.FromArgb(250, 250, 250);
        static readonly Color NeutralDisabledBottom = Color.FromArgb(245, 245, 245);
        static readonly Color NeutralDisabledFore = Color.FromArgb(160, 160, 160);

        readonly Color panelBack;
        bool hover;
        bool pressed;
        bool accent = true;
        bool stopIcon;

        public SoftButton(Color panelBack)
        {
            this.panelBack = panelBack;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = panelBack;
            Cursor = Cursors.Hand;
            TabStop = true;
        }

        /// <summary>true=蓝色强调按钮（启动加速）；false=白色中性按钮（停止加速）。</summary>
        public bool Accent
        {
            get { return accent; }
            set { accent = value; Invalidate(); }
        }

        /// <summary>true 画停止方块图标，false 画闪电（加速）图标。</summary>
        public bool StopIcon
        {
            get { return stopIcon; }
            set { stopIcon = value; Invalidate(); }
        }

        /// <summary>按图标与文字实际像素宽度算出的首选宽度（最小 148）。</summary>
        public int PreferredWidth
        {
            get
            {
                Size t = TextRenderer.MeasureText(Text, Font, new Size(1000, 100),
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                int w = 18 * 2 + 16 + 8 + t.Width;
                return Math.Max(148, w);
            }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            hover = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            hover = false;
            pressed = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                pressed = true;
                Invalidate();
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            // 点击由 Control 自带的 StandardClick 行为触发（鼠标在按钮内抬起左键会 Raise Click），
            // 这里只负责复位按下状态的绘制；不要手动再调 OnClick，否则会触发两次导致“启动后立刻停止”。
            pressed = false;
            Invalidate();
            base.OnMouseUp(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space)
            {
                OnClick(EventArgs.Empty);
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            Invalidate();
            base.OnEnabledChanged(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (SolidBrush bg = new SolidBrush(panelBack))
                g.FillRectangle(bg, ClientRectangle);

            if (Width <= 4 || Height <= 6) return;

            bool disabled = !Enabled;
            const int shadowH = 3;                      // 按钮面下方留给投影的高度
            int faceH = Height - shadowH;               // 按钮面高度（控件整体高度不变）
            int dy = pressed && !disabled ? 1 : 0;      // 按下时按钮面与图文整体下沉 1px
            int cy = dy + faceH / 2;                    // 图标与文字在按钮面内垂直居中
            Rectangle r = new Rectangle(0, dy, Width - 1, faceH - 1 - dy);

            PaintFace(g, r, faceH, disabled, accent);

            Color fore = accent
                ? (disabled ? AccentDisabledFore : AccentFore)
                : (disabled ? NeutralDisabledFore : NeutralFore);

            const int iconSize = 16;
            const int gapIcon = 8;
            Size ts = TextRenderer.MeasureText(Text, Font, new Size(1000, 100),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);

            int total = iconSize + gapIcon + ts.Width;
            int x = (Width - total) / 2;

            DrawIcon(g, new Rectangle(x, cy - iconSize / 2, iconSize, iconSize), fore);
            x += iconSize + gapIcon;

            TextRenderer.DrawText(g, Text, Font, new Point(x, cy - ts.Height / 2), fore,
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        }

        /// <summary>
        /// 画按钮面：蓝色强调 / 白色中性共用一套结构——底部柔和投影、1px 圆角边框环、垂直渐变面、
        /// 顶部柔和高光（白色渐隐）、顶边 1px 高光线。按下时去掉投影与高光并改为上深下浅（配合下沉 1px）。
        /// </summary>
        void PaintFace(Graphics g, Rectangle r, int faceH, bool disabled, bool accentFace)
        {
            if (r.Width <= 8 || r.Height <= 8) return;
            const int outerR = 5, innerR = 4;
            Rectangle ri = new Rectangle(1, r.Y + 1, r.Width - 2, r.Height - 2);

            Color cTop, cBot, cBorder;
            if (accentFace)
            {
                if (disabled) { cTop = AccentDisabledTop; cBot = AccentDisabledBottom; cBorder = AccentDisabledBorder; }
                else if (pressed) { cTop = AccentPressedTop; cBot = AccentPressedBottom; cBorder = AccentPressedBorder; }
                else if (hover) { cTop = AccentHoverTop; cBot = AccentHoverBottom; cBorder = AccentHoverBorder; }
                else { cTop = AccentTop; cBot = AccentBottom; cBorder = AccentBorder; }
            }
            else
            {
                if (disabled) { cTop = NeutralDisabledTop; cBot = NeutralDisabledBottom; cBorder = NeutralDisabledBorder; }
                else if (pressed) { cTop = NeutralPressedTop; cBot = NeutralPressedBottom; cBorder = NeutralPressedBorder; }
                else if (hover) { cTop = NeutralHoverTop; cBot = NeutralHoverBottom; cBorder = NeutralHoverBorder; }
                else { cTop = NeutralTop; cBot = NeutralBottom; cBorder = NeutralBorder; }
            }

            if (!pressed && !disabled)
                PaintShadow(g, faceH, accentFace ? 18 : 12, accentFace ? 20 : 14, accentFace ? 15 : 10);

            // 1px 圆角边框环（外圆角 r 减内圆角 ri，奇偶填充只留环本身，不会压暗按钮面）
            FillRing(g, r, outerR, ri, innerR, cBorder);

            using (GraphicsPath inner = RoundRect(ri, innerR))
            {
                Rectangle br = new Rectangle(ri.X, ri.Y, ri.Width + 1, ri.Height + 1);
                using (LinearGradientBrush lg = new LinearGradientBrush(br, cTop, cBot, LinearGradientMode.Vertical))
                    g.FillPath(lg, inner);

                // 顶部内高光：从顶边往下渐隐（按下或禁用不画）
                if (!pressed && !disabled)
                {
                    int sheen = accentFace ? (hover ? 80 : 60) : (hover ? 120 : 96);
                    using (LinearGradientBrush sg = new LinearGradientBrush(br,
                        Color.White, Color.FromArgb(0, 255, 255, 255), LinearGradientMode.Vertical))
                    {
                        ColorBlend cb = new ColorBlend(3);
                        cb.Colors = new Color[]
                        {
                            Color.FromArgb(sheen, 255, 255, 255),
                            Color.FromArgb(sheen / 2, 255, 255, 255),
                            Color.FromArgb(0, 255, 255, 255),
                        };
                        cb.Positions = new float[] { 0f, 0.42f, 1f };
                        sg.InterpolationColors = cb;
                        g.FillPath(sg, inner);
                    }
                }
            }

            // 顶边 1px 高光线（两端避开圆角），是"凸起"最直接的一笔
            if (!disabled)
            {
                int hlA = pressed ? 28 : (accentFace ? 105 : 220);
                using (Pen hl = new Pen(Color.FromArgb(hlA, 255, 255, 255), 1f))
                    g.DrawLine(hl, r.X + 7, r.Y + 1.5f, r.Right - 7, r.Y + 1.5f);
            }
        }

        /// <summary>
        /// 按钮面下方的柔和投影：紧贴下沿最深、往下变窄变淡，让按钮看起来浮在面板上。
        /// 只在按钮下沿以下的区域绘制，避免与按钮面叠出接缝；按下或禁用时不画。
        /// </summary>
        void PaintShadow(Graphics g, int faceH, int a1, int a2, int a3)
        {
            if (pressed || !Enabled || Width < 40) return;
            Region old = g.Clip.Clone();
            g.SetClip(new Rectangle(0, faceH, Width, Height - faceH), CombineMode.Intersect);
            try
            {
                using (GraphicsPath p1 = RoundRect(new Rectangle(1, faceH - 2, Width - 3, 4), 3))
                using (SolidBrush b1 = new SolidBrush(Color.FromArgb(a1, 0, 0, 0)))
                    g.FillPath(b1, p1);
                using (GraphicsPath p2 = RoundRect(new Rectangle(4, faceH - 2, Width - 9, 5), 3))
                using (SolidBrush b2 = new SolidBrush(Color.FromArgb(a2, 0, 0, 0)))
                    g.FillPath(b2, p2);
                using (GraphicsPath p3 = RoundRect(new Rectangle(10, faceH - 2, Width - 21, 4), 2))
                using (SolidBrush b3 = new SolidBrush(Color.FromArgb(a3, 0, 0, 0)))
                    g.FillPath(b3, p3);
            }
            finally
            {
                g.Clip = old;
                old.Dispose();
            }
        }

        /// <summary>用“外圆角矩形 + 内圆角矩形”的奇偶填充只画两者之间 1px 宽的环，作为圆角边框。</summary>
        static void FillRing(Graphics g, Rectangle outer, int outerR, Rectangle inner, int innerR, Color color)
        {
            using (GraphicsPath ring = new GraphicsPath(FillMode.Alternate))
            {
                using (GraphicsPath po = RoundRect(outer, outerR)) ring.AddPath(po, false);
                using (GraphicsPath pi = RoundRect(inner, innerR)) ring.AddPath(pi, false);
                using (SolidBrush b = new SolidBrush(color)) g.FillPath(b, ring);
            }
        }

        void DrawIcon(Graphics g, Rectangle r, Color color)
        {
            if (stopIcon)
            {
                // 圆角方块（对应 Win10 版 StopFilled）
                Rectangle s = new Rectangle(r.X + 2, r.Y + 2, r.Width - 4, r.Height - 4);
                using (GraphicsPath p = RoundRect(s, 2))
                using (SolidBrush b = new SolidBrush(color))
                    g.FillPath(b, p);
            }
            else
            {
                // 闪电（加速图标），在 16x16 网格内按比例缩放
                float k = r.Width / 16f;
                PointF[] pts = new PointF[]
                {
                    new PointF(r.X + 9.5f * k, r.Y + 0.5f * k),
                    new PointF(r.X + 3.0f * k, r.Y + 9.0f * k),
                    new PointF(r.X + 7.2f * k, r.Y + 9.0f * k),
                    new PointF(r.X + 6.0f * k, r.Y + 15.5f * k),
                    new PointF(r.X + 13.0f * k, r.Y + 6.8f * k),
                    new PointF(r.X + 8.6f * k, r.Y + 6.8f * k),
                };
                using (SolidBrush b = new SolidBrush(color))
                    g.FillPolygon(b, pts);
            }
        }

        static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            GraphicsPath p = new GraphicsPath();
            int d = radius * 2;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            if (d <= 0) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    /// <summary>
    /// 透明文字按钮（对应 Win10 版 TransparentButton）：默认无底色，悬停/按下显示浅灰圆角底。
    /// 继承 Control 而非 Button，避免 Button 主题在控件边缘留下额外的焦点/边框像素。
    /// </summary>
    sealed class LinkText : Control
    {
        readonly Color panelBack;
        bool hover;
        bool pressed;

        public LinkText(Color panelBack)
        {
            this.panelBack = panelBack;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.StandardClick, true);
            BackColor = panelBack;
            ForeColor = Color.FromArgb(26, 26, 26);
            Cursor = Cursors.Hand;
            TabStop = false;
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            hover = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            hover = false;
            pressed = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                pressed = true;
                Invalidate();
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            pressed = false;
            Invalidate();
            base.OnMouseUp(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (SolidBrush bg = new SolidBrush(panelBack))
                g.FillRectangle(bg, ClientRectangle);

            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            if (r.Width > 2 && r.Height > 2 && (hover || pressed))
            {
                Color fill = pressed ? Color.FromArgb(228, 228, 228) : Color.FromArgb(237, 237, 237);
                using (GraphicsPath p = RoundRect(r, 4))
                using (SolidBrush b = new SolidBrush(fill))
                    g.FillPath(b, p);
            }

            TextRenderer.DrawText(g, Text, Font, ClientRectangle, ForeColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }

        static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            GraphicsPath p = new GraphicsPath();
            int d = radius * 2;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            if (d <= 0) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }
}
