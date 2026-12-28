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
        static readonly Color AccentBlue = Color.FromArgb(0, 120, 212);
        static readonly Color AccentBlueHover = Color.FromArgb(16, 110, 190);
        static readonly Color StopRed = Color.FromArgb(196, 43, 28);
        static readonly Color OkGreen = Color.FromArgb(16, 124, 16);
        static readonly Color FailRed = Color.FromArgb(196, 43, 28);
        static readonly Color SubtleGray = Color.FromArgb(96, 96, 96);
        static readonly Color TopBack = Color.FromArgb(246, 248, 250);

        readonly GitHubProxy proxy;

        // 顶部状态区
        Label lblStatus;
        Label lblSub;
        SoftButton btnToggle;
        Button btnLog;
        Button btnHosts;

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

            Text = "GitHub 加速（便携版）";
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
                Log("就绪。点击右上角「启动加速」后，会写入 hosts 并启动本地 443/80 转发。");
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

            lblSub = new Label();
            lblSub.Font = new Font("Microsoft YaHei", 9F);
            lblSub.Text = "仅加速 GitHub（" + Program.Domains.Length + " 个域名），不改系统代理";
            lblSub.ForeColor = SubtleGray;
            lblSub.BackColor = Color.Transparent;

            btnToggle = new SoftButton(AccentBlue, TopBack);
            btnToggle.Text = "启动加速";
            btnToggle.Font = new Font("Microsoft YaHei", 11F, FontStyle.Bold);
            btnToggle.ForeColor = Color.White;
            btnToggle.Cursor = Cursors.Hand;
            btnToggle.Click += delegate { ToggleAccel(); };

            btnLog = new Button();
            btnLog.Text = "打开日志";
            btnLog.Font = new Font("Microsoft YaHei", 9F);
            btnLog.FlatStyle = FlatStyle.Flat;
            btnLog.FlatAppearance.BorderSize = 0;
            btnLog.FlatAppearance.MouseOverBackColor = Color.FromArgb(232, 240, 250);
            btnLog.FlatAppearance.MouseDownBackColor = Color.FromArgb(220, 234, 248);
            btnLog.BackColor = TopBack;
            btnLog.ForeColor = AccentBlue;
            btnLog.Cursor = Cursors.Hand;
            btnLog.TabStop = false;
            btnLog.Click += delegate { OpenPath(LogFilePath()); };

            btnHosts = new Button();
            btnHosts.Text = "查看 hosts";
            btnHosts.Font = new Font("Microsoft YaHei", 9F);
            btnHosts.FlatStyle = FlatStyle.Flat;
            btnHosts.FlatAppearance.BorderSize = 0;
            btnHosts.FlatAppearance.MouseOverBackColor = Color.FromArgb(232, 240, 250);
            btnHosts.FlatAppearance.MouseDownBackColor = Color.FromArgb(220, 234, 248);
            btnHosts.BackColor = TopBack;
            btnHosts.ForeColor = AccentBlue;
            btnHosts.Cursor = Cursors.Hand;
            btnHosts.TabStop = false;
            btnHosts.Click += delegate
            {
                try { Process.Start("notepad.exe", HostsManager.HostsPath); }
                catch (Exception ex) { Log("打开 hosts 失败：" + ex.Message); }
            };

            pnlTop.Controls.Add(lblStatus);
            pnlTop.Controls.Add(lblSub);
            pnlTop.Controls.Add(btnToggle);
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
            if (w <= 0) return;
            int right = w - 24;

            // 按文字实际像素宽度排布链接，避免高 DPI / 字体放大时「查看 hosts」被裁成「查看」
            Size sLog = TextRenderer.MeasureText(btnLog.Text, btnLog.Font, new Size(1000, 100),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            Size sHosts = TextRenderer.MeasureText(btnHosts.Text, btnHosts.Font, new Size(1000, 100),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            int linkH = Math.Max(22, Math.Max(sLog.Height, sHosts.Height) + 6);
            int gap = 8;
            int wLog = sLog.Width + 14;
            int wHosts = sHosts.Width + 14;
            int yLinks = 66;

            int btnW = 166, btnH = 44;
            int btnLeft = right - btnW;
            btnToggle.SetBounds(btnLeft, 18, btnW, btnH);

            int hostsLeft = right - wHosts;
            btnHosts.SetBounds(hostsLeft, yLinks, wHosts, linkH);
            btnLog.SetBounds(hostsLeft - gap - wLog, yLinks, wLog, linkH);

            // 顶部面板高度随链接文字高度自适应，保证底部留白
            int needH = Math.Max(92, yLinks + linkH + 8);
            if (pnlTop.Height != needH) pnlTop.Height = needH;

            int leftLimit = Math.Min(btnLeft, btnLog.Left) - 22;
            lblStatus.SetBounds(20, 12, Math.Max(80, leftLimit - 20), 34);
            lblSub.SetBounds(22, 50, Math.Max(80, leftLimit - 22), 22);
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
            tray.Text = "GitHub 加速";
            ContextMenuStrip menu = new ContextMenuStrip();

            ToolStripMenuItem miShow = new ToolStripMenuItem("显示窗口");
            miShow.Click += delegate { ShowWindow(); };

            miToggle = new ToolStripMenuItem("启动加速");
            miToggle.Click += delegate { ToggleAccel(); };

            ToolStripMenuItem miExit = new ToolStripMenuItem("退出");
            miExit.Click += delegate { exiting = true; Close(); };

            menu.Items.Add(miShow);
            menu.Items.Add(miToggle);
            menu.Items.Add(new ToolStripSeparator());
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
            if (running)
            {
                TimeSpan ts = DateTime.Now - startTime;
                lblSub.Text = "已运行 " + ts.ToString(@"hh\:mm\:ss") + " · 仅加速 GitHub（" + Program.Domains.Length + " 个域名），不改系统代理";
            }
            else
            {
                lblSub.Text = "仅加速 GitHub（" + Program.Domains.Length + " 个域名），不改系统代理";
            }
        }

        void UpdateUiState()
        {
            if (running)
            {
                lblStatus.Text = "● 加速中";
                lblStatus.ForeColor = OkGreen;
                btnToggle.Text = "停止加速";
                btnToggle.BaseColor = StopRed;
                miToggle.Text = "停止加速";
                Text = "GitHub 加速（便携版） - 加速中";
            }
            else
            {
                lblStatus.Text = "● 未启动";
                lblStatus.ForeColor = FailRed;
                btnToggle.Text = "启动加速";
                btnToggle.BaseColor = AccentBlue;
                miToggle.Text = "启动加速";
                Text = "GitHub 加速（便携版） - 未启动";
            }
            btnToggle.Enabled = !busy;
            try
            {
                tray.Text = running ? "GitHub 加速 - 加速中" : "GitHub 加速 - 未启动";
            }
            catch { }
            UpdateSubLabel();
            RefreshSummary();
        }

        void RefreshSummary()
        {
            bool hasBlock = false;
            try { hasBlock = HostsManager.HasBlock(); } catch { }
            lblAccelSummary.Text = "加速域名 " + Program.Domains.Length + " 个 · hosts：" + (hasBlock ? "已写入" : "未写入")
                + " · 本地反代：" + (running ? "443/80 监听中" : "未启动") + " · 不安装证书、不解密流量";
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
                List<IPAddress> bindIps = new List<IPAddress>();
                for (int i = 0; i < Program.Domains.Length; i++)
                    bindIps.Add(IPAddress.Parse(HostsManager.LoopbackIp(i)));
                proxy.Start(bindIps);
                HostsManager.Apply(Program.Domains, Log);
                // 后台预热解析全部加速域名，第一次打开页面不再现场等 DoH/探测
                try { DohResolver.Prewarm(Program.Domains); } catch { }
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

        /// <summary>旧版日志是 UTF-8 无 BOM，Win7 记事本打开会乱码；发现后改名保存，新日志统一用系统默认编码（GBK）。</summary>
        static void EnsureLogEncoding()
        {
            if (logEncodingChecked) return;
            logEncodingChecked = true;
            try
            {
                string p = LogFilePath();
                if (string.IsNullOrEmpty(p) || !File.Exists(p)) return;
                FileInfo fi = new FileInfo(p);
                if (fi.Length <= 0) return;
                byte[] head = new byte[3];
                using (FileStream fs = File.OpenRead(p))
                {
                    fs.Read(head, 0, 3);
                }
                bool hasBom = head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF;
                if (!hasBom)
                {
                    string old = p + ".utf8old";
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
                        File.AppendAllText(p, line, Encoding.Default);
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
    /// 圆角半透明主按钮：背景用带透明度的强调色叠在面板底色上（顶部略深、底部略浅），
    /// 带悬停/按下反馈，替代 WinForms 默认的纯色方块按钮。
    /// </summary>
    sealed class SoftButton : Button
    {
        Color baseColor;
        Color panelBack;
        bool hover;
        bool pressed;

        public SoftButton(Color baseColor, Color panelBack)
        {
            this.baseColor = baseColor;
            this.panelBack = panelBack;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            BackColor = panelBack;
            ForeColor = Color.White;
            Cursor = Cursors.Hand;
        }

        public Color BaseColor
        {
            get { return baseColor; }
            set { baseColor = value; Invalidate(); }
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

            Rectangle r = new Rectangle(1, 1, Width - 3, Height - 3);
            if (r.Width <= 2 || r.Height <= 2) return;

            int topAlpha, bottomAlpha;
            if (!Enabled) { topAlpha = 90; bottomAlpha = 75; }
            else if (pressed) { topAlpha = 255; bottomAlpha = 245; }
            else if (hover) { topAlpha = 242; bottomAlpha = 222; }
            else { topAlpha = 218; bottomAlpha = 196; }

            using (GraphicsPath path = RoundRect(r, 9))
            {
                using (LinearGradientBrush lb = new LinearGradientBrush(
                    r,
                    Color.FromArgb(topAlpha, baseColor),
                    Color.FromArgb(bottomAlpha, baseColor),
                    90f))
                {
                    g.FillPath(lb, path);
                }
                using (Pen border = new Pen(Color.FromArgb(Enabled ? 90 : 45, baseColor), 1f))
                {
                    g.DrawPath(border, path);
                }
            }

            Color textColor = Enabled ? Color.White : Color.FromArgb(235, 235, 235);
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, textColor,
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
