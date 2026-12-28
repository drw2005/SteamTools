using System;
using System.Collections.Generic;
using System.Drawing;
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
            Application.Run(new MainForm());
        }
    }

    sealed class MainForm : Form
    {
        readonly GitHubProxy proxy;
        Label lblStatus;
        Label lblHint;
        Button btnStart;
        Button btnStop;
        TextBox txtLog;
        NotifyIcon tray;
        bool running;
        bool busy;
        bool exiting;
        bool trayTipShown;
        bool hiding;
        static readonly object logFileLock = new object();
        static string logFilePath;

        public MainForm()
        {
            proxy = new GitHubProxy(Log);

            Text = "GitHub 加速（便携版）";
            ClientSize = new Size(636, 404);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei", 9F);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            lblStatus = new Label();
            lblStatus.SetBounds(16, 14, 600, 30);
            lblStatus.Font = new Font("Microsoft YaHei", 12F, FontStyle.Bold);
            lblStatus.Text = "状态：未启动";
            lblStatus.ForeColor = Color.Firebrick;

            btnStart = new Button();
            btnStart.SetBounds(16, 54, 130, 36);
            btnStart.Text = "启动加速";
            btnStart.Click += delegate { StartAccel(); };

            btnStop = new Button();
            btnStop.SetBounds(156, 54, 130, 36);
            btnStop.Text = "停止加速";
            btnStop.Enabled = false;
            btnStop.Click += delegate { StopAccel(true); };

            lblHint = new Label();
            lblHint.SetBounds(300, 58, 330, 30);
            lblHint.Text = "仅加速 GitHub（" + Program.Domains.Length + " 个域名），不改系统代理";
            lblHint.ForeColor = Color.DimGray;

            txtLog = new TextBox();
            txtLog.SetBounds(16, 104, 604, 284);
            txtLog.Multiline = true;
            txtLog.ReadOnly = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.BackColor = Color.White;
            txtLog.Font = new Font("Consolas", 9F);
            txtLog.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;

            Controls.Add(lblStatus);
            Controls.Add(btnStart);
            Controls.Add(btnStop);
            Controls.Add(lblHint);
            Controls.Add(txtLog);

            // 托盘图标
            tray = new NotifyIcon();
            try { tray.Icon = Icon; } catch { tray.Icon = SystemIcons.Shield; }
            tray.Text = "GitHub 加速";
            ContextMenuStrip menu = new ContextMenuStrip();
            ToolStripMenuItem miShow = new ToolStripMenuItem("显示窗口");
            miShow.Click += delegate { ShowWindow(); };
            ToolStripMenuItem miExit = new ToolStripMenuItem("退出");
            miExit.Click += delegate { exiting = true; Close(); };
            menu.Items.Add(miShow);
            menu.Items.Add(miExit);
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { ShowWindow(); };
            tray.Visible = true;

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
                Log("就绪。点击「启动加速」后，会写入 hosts 并启动本地 443/80 转发。");
                Log("日志同时写入：" + LogFilePath());
                Log("关闭或最小化窗口会缩到右下角托盘，加速继续运行；真正退出请用托盘图标右键菜单的「退出」。");
                if (HostsManager.HasBlock())
                {
                    Log("检测到 hosts 中残留上次的加速条目，启动时会自动覆盖清理。");
                }
            };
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
                tray.ShowBalloonTip(2000, "GitHub 加速", "已最小化到右下角托盘，加速仍在运行。右键托盘图标可退出。", ToolTipIcon.Info);
            }
            catch { }
        }

        void StartAccel()
        {
            if (busy || running) return;
            busy = true;
            btnStart.Enabled = false;
            try
            {
                Log("正在启动本地反代...");
                List<IPAddress> bindIps = new List<IPAddress>();
                for (int i = 0; i < Program.Domains.Length; i++)
                    bindIps.Add(IPAddress.Parse(HostsManager.LoopbackIp(i)));
                proxy.Start(bindIps);
                HostsManager.Apply(Program.Domains, Log);
                running = true;
                lblStatus.Text = "状态：加速中";
                lblStatus.ForeColor = Color.ForestGreen;
                btnStop.Enabled = true;
                Log("加速已开启。若浏览器开启「安全 DNS / DoH」可能绕过 hosts，请关闭后重试。");
                try { tray.ShowBalloonTip(1500, "GitHub 加速", "加速已开启", ToolTipIcon.Info); } catch { }
            }
            catch (Exception ex)
            {
                Log("启动失败：" + ex.Message);
                try { proxy.Stop(); } catch { }
                try { HostsManager.RemoveBlock(null); } catch { }
                running = false;
                lblStatus.Text = "状态：未启动";
                lblStatus.ForeColor = Color.Firebrick;
                btnStart.Enabled = true;
                MessageBox.Show(this, "启动失败：\r\n" + ex.Message + "\r\n\r\n请确认已以管理员身份运行，且 443 端口未被其他程序占用。", "GitHub 加速", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                busy = false;
            }
        }

        void StopAccel(bool updateUi)
        {
            try { HostsManager.RemoveBlock(Log); } catch (Exception ex) { Log("恢复 hosts 失败：" + ex.Message); }
            try { proxy.Stop(); } catch { }
            running = false;
            if (updateUi)
            {
                lblStatus.Text = "状态：未启动";
                lblStatus.ForeColor = Color.Firebrick;
                btnStart.Enabled = true;
                btnStop.Enabled = false;
                Log("加速已停止，hosts 已恢复。");
            }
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
                        // 超过 512KB 滚动一次，避免日志无限增长
                        FileInfo fi = new FileInfo(p);
                        if (fi.Exists && fi.Length > 512 * 1024)
                        {
                            string old = p + ".old";
                            try { if (File.Exists(old)) File.Delete(old); } catch { }
                            try { File.Move(p, old); } catch { }
                        }
                        File.AppendAllText(p, line);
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
}
