using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace RemoteDesk.Setup
{
    internal static class Program
    {
        private const string MutexName = @"Global\RemoteDesk.Setup.SingleInstance";
        private const int AttachParentProcess = -1;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(int processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileEx(string existing, string replacement, int flags);

        private const int MoveFileDelayUntilReboot = 0x4;

        [STAThread]
        private static int Main(string[] args)
        {
            bool quiet = args.Any(a => a.Equals("--quiet", StringComparison.OrdinalIgnoreCase));
            bool uninstall = args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase));
            string validateTarget = ValueOf(args, "--validate");

            if (!string.IsNullOrEmpty(validateTarget)) return RunValidation(validateTarget);

            string deltaPath = ValueOf(args, "--apply-delta");
            if (!string.IsNullOrEmpty(deltaPath)) return RunApplyDelta(deltaPath);

            // 卸载程序被复制到安装目录里运行，先把自己挪到临时目录，才能删掉安装目录中那份
            if (uninstall && TryRelocate(args)) return 0;

            bool created;
            using (Mutex mutex = new Mutex(true, MutexName, out created))
            {
                if (!created)
                {
                    if (!quiet) MessageBox.Show("安装程序已经在运行。", Product.Name, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 0;
                }

                if (quiet)
                {
                    int code = RunHeadless(uninstall, args);
                    GC.KeepAlive(mutex);
                    return code;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (SetupForm form = new SetupForm(uninstall, args))
                {
                    Application.Run(form);
                    GC.KeepAlive(mutex);
                    return form.ExitCode;
                }
            }
        }

        internal static string ValueOf(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }

        private static int RunValidation(string target)
        {
            AttachConsole(AttachParentProcess);
            try
            {
                PathGuard.Validate(target);
                Console.WriteLine("OK   " + PathGuard.Normalize(target));
                return 0;
            }
            catch (IOException error)
            {
                Console.WriteLine("FAIL " + target);
                Console.WriteLine("     " + error.Message.Replace("\r\n", "\n     "));
                return 1;
            }
            catch (Exception error)
            {
                Console.WriteLine("FAIL " + target);
                Console.WriteLine("     " + error.Message);
                return 1;
            }
        }

        /// <summary>应用差量包。由应用在下载完更新后调用，静默执行，退出码 0/1。</summary>
        private static int RunApplyDelta(string archive)
        {
            string logPath = Path.Combine(Product.LogDirectory,
                "update-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".log");
            using (Log log = new Log(logPath, null))
            {
                try
                {
                    // 等调用方（应用/安装器）先退出，避免文件占用
                    System.Threading.Thread.Sleep(1200);
                    new SetupEngine(log).ApplyDelta(archive);
                    return 0;
                }
                catch (Exception error)
                {
                    log.Write("更新失败：" + error.Message);
                    return 1;
                }
            }
        }

        private static int RunHeadless(bool uninstall, string[] args)
        {
            string logPath = Path.Combine(Product.LogDirectory,
                (uninstall ? "uninstall-" : "install-") + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".log");
            using (Log log = new Log(logPath, null))
            {
                try
                {
                    SetupEngine engine = new SetupEngine(log);
                    if (uninstall) engine.Uninstall(true, ValueOf(args, "--dir"));
                    else engine.Install(ValueOf(args, "--dir") ?? Product.DefaultRoot, !args.Any(a => a.Equals("--no-services", StringComparison.OrdinalIgnoreCase)));
                    return 0;
                }
                catch (Exception error)
                {
                    log.Write("失败：" + error.Message);
                    return 1;
                }
            }
        }

        private static bool TryRelocate(string[] args)
        {
            string self = Assembly.GetExecutingAssembly().Location;
            string directory = Path.GetDirectoryName(self);
            if (string.IsNullOrEmpty(directory)) return false;
            if (!File.Exists(Path.Combine(directory, Product.ManifestFileName))) return false;

            string temporary = Path.Combine(Path.GetTempPath(), "RemoteDesk-uninstall-" + Guid.NewGuid().ToString("N") + ".exe");
            try
            {
                File.Copy(self, temporary, true);
                StringBuilder command = new StringBuilder();
                foreach (string arg in args) command.Append(Quote(arg)).Append(' ');
                Process.Start(new ProcessStartInfo(temporary, command.ToString().Trim()) { UseShellExecute = false });
                return true;
            }
            catch (Exception)
            {
                return false; // 挪不动就原地跑，只是可能留下一个卸载程序副本
            }
        }

        internal static string Quote(string value)
        {
            return value.IndexOf(' ') >= 0 ? "\"" + value + "\"" : value;
        }

        internal static void ScheduleDelete(string path)
        {
            try { MoveFileEx(path, null, MoveFileDelayUntilReboot); } catch (Exception) { }
        }
    }

    internal sealed class SetupForm : Form
    {
        private readonly bool uninstall;
        private readonly string[] args;

        private readonly TextBox pathBox = new TextBox();
        private readonly Button browseButton = new Button();
        private readonly Label pathHint = new Label();
        private readonly ProgressBar progress = new ProgressBar();
        private readonly TextBox logBox = new TextBox();
        private readonly Button primaryButton = new Button();
        private readonly Button closeButton = new Button();

        private readonly Font boldFont = new Font("Microsoft YaHei UI", 15F, FontStyle.Bold);
        private readonly Font plainFont = new Font("Microsoft YaHei UI", 9F);
        private readonly Font hintFont = new Font("Microsoft YaHei UI", 8.5F);

        private bool working;
        private bool finished;

        internal int ExitCode { get; private set; }

        internal SetupForm(bool uninstall, string[] args)
        {
            this.uninstall = uninstall;
            this.args = args;

            Text = Product.Name + (uninstall ? " 卸载" : " 安装");
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ClientSize = new Size(720, 540);
            Font = plainFont;
            BackColor = Color.FromArgb(248, 249, 251);

            Label title = new Label
            {
                Text = uninstall ? "卸载 " + Product.Name : "安装 " + Product.Name,
                Font = boldFont,
                AutoSize = true,
                Location = new Point(24, 20),
                ForeColor = Color.FromArgb(24, 28, 36),
            };
            Controls.Add(title);

            Label pathLabel = new Label { Text = uninstall ? "安装位置" : "安装到", AutoSize = true, Location = new Point(24, 74) };
            Controls.Add(pathLabel);

            pathBox.Location = new Point(100, 69);
            pathBox.Width = 476;
            pathBox.AutoSize = false;
            pathBox.Height = 27;
            string dirArgument = Program.ValueOf(args, "--dir");
if (!string.IsNullOrEmpty(dirArgument))
{
    string trimmed = dirArgument.TrimEnd('\\');
    pathBox.Text = string.Equals(Path.GetFileName(trimmed), Product.RootFolderName, StringComparison.OrdinalIgnoreCase)
        ? (Path.GetDirectoryName(trimmed) ?? trimmed)
        : trimmed;
}
else
{
    pathBox.Text = uninstall ? Product.DefaultRoot : (Path.GetDirectoryName(Product.DefaultRoot) ?? Product.DefaultRoot);
}
            pathBox.TextChanged += (s, e) => ValidatePath();
            pathBox.ReadOnly = uninstall;
            Controls.Add(pathBox);

            browseButton.Text = "浏览";
            browseButton.Location = new Point(588, 69);
            browseButton.Size = new Size(100, 27);
            browseButton.FlatStyle = FlatStyle.System;   // 用系统风格绘制，文字不会被边框挤
            browseButton.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular);
            browseButton.Enabled = !uninstall;
            browseButton.Click += BrowseButton_Click;
            Controls.Add(browseButton);

            pathHint.Location = new Point(102, 101);
            pathHint.AutoSize = false;
            pathHint.Size = new Size(586, 18);
            pathHint.AutoEllipsis = true;
            pathHint.Font = hintFont;
            pathHint.ForeColor = Color.FromArgb(110, 118, 132);
            Controls.Add(pathHint);



            progress.Location = new Point(24, 130);
            progress.Size = new Size(664, 6);
            progress.Style = ProgressBarStyle.Blocks;
            progress.Visible = false;
            Controls.Add(progress);

            logBox.Location = new Point(24, 140);
            logBox.Size = new Size(664, 336);
            logBox.Multiline = true;
            logBox.ReadOnly = true;
            logBox.ScrollBars = ScrollBars.Vertical;
            logBox.BackColor = Color.White;
            logBox.Font = new Font("Consolas", 8.5F);
            logBox.WordWrap = false;
            Controls.Add(logBox);

            primaryButton.Text = uninstall ? "卸载" : "安装";
            primaryButton.Location = new Point(494, 488);
            primaryButton.Size = new Size(96, 32);
            primaryButton.Click += PrimaryButton_Click;
            Controls.Add(primaryButton);

            closeButton.Text = uninstall ? "取消" : "关闭";
            closeButton.Location = new Point(598, 488);
            closeButton.Size = new Size(90, 32);
            closeButton.Click += (s, e) => Close();
            Controls.Add(closeButton);

            FormClosing += (s, e) => { if (working) e.Cancel = true; };

            StyleButton(primaryButton, true);
            StyleButton(closeButton, false);

            if (uninstall) LoadInstalledRoot();
            ValidatePath();
        }

        private static void StyleButton(Button button, bool primary)
        {
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.BorderColor = primary ? Color.FromArgb(37, 99, 235) : Color.FromArgb(206, 212, 222);
            button.BackColor = primary ? Color.FromArgb(37, 99, 235) : Color.White;
            button.ForeColor = primary ? Color.White : Color.FromArgb(30, 36, 46);
            button.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular);
        }

        private void LoadInstalledRoot()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"Software\RemoteDesk"))
                {
                    object value = key == null ? null : key.GetValue("InstallDir");
                    if (value != null && !string.IsNullOrWhiteSpace(value.ToString())) pathBox.Text = value.ToString();
                }
            }
            catch (Exception) { }
        }

        private void BrowseButton_Click(object sender, EventArgs e)
        {
            using (FolderBrowserDialog dialog = new FolderBrowserDialog())
            {
                dialog.Description = "选择安装位置，程序会在其中创建 " + Product.RootFolderName + " 文件夹";
                dialog.ShowNewFolderButton = true;
                try { if (Directory.Exists(pathBox.Text)) dialog.SelectedPath = pathBox.Text; } catch (Exception) { }
                if (dialog.ShowDialog(this) == DialogResult.OK) pathBox.Text = dialog.SelectedPath;
            }
        }

        /// <summary>界面上填的是"父目录"，实际装到它下面的 RemoteDesk 文件夹里。</summary>
        private bool TryResolveTarget(out string target, out string error)
        {
            target = null;
            error = null;
            try
            {
                string parent = PathGuard.Normalize(pathBox.Text);
                string combined = string.Equals(Path.GetFileName(parent), Product.RootFolderName, StringComparison.OrdinalIgnoreCase)
                    ? parent
                    : Path.Combine(parent, Product.RootFolderName);
                PathGuard.Validate(combined);
                target = combined;
                return true;
            }
            catch (Exception exception)
            {
                error = exception.Message;
                return false;
            }
        }

        private void ValidatePath()
        {
            if (working) return;
            if (uninstall) { pathHint.Text = string.Empty; primaryButton.Enabled = true; return; }
            string target;
            string error;
            if (TryResolveTarget(out target, out error))
            {
                pathHint.ForeColor = Color.FromArgb(22, 128, 84);
                pathHint.Text = "→ " + target;
                primaryButton.Enabled = true;
            }
            else
            {
                pathHint.ForeColor = Color.FromArgb(186, 48, 48);
                pathHint.Text = FirstLine(error);
                primaryButton.Enabled = false;
            }
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            string[] lines = text.Replace("\r\n", "\n").Split('\n');
            return lines[0];
        }

        private void PrimaryButton_Click(object sender, EventArgs e)
        {
            if (finished) { Close(); return; }
            if (working) return;

            if (uninstall)
            {
                DialogResult confirm = MessageBox.Show(this,
                    "确定要卸载 " + Product.Name + " 吗？\r\n\r\n位置：" + pathBox.Text + "\r\n\r\n程序、数据、日志和服务会一起删除。",
                    "确认卸载", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
                if (confirm != DialogResult.OK) return;
            }

            working = true;
            primaryButton.Enabled = browseButton.Enabled = pathBox.Enabled = false;
            closeButton.Enabled = false;
            progress.Visible = true;
            progress.Style = ProgressBarStyle.Marquee;
            progress.MarqueeAnimationSpeed = 30;

            string root;
            if (uninstall)
            {
                root = pathBox.Text.Trim();
            }
            else
            {
                string resolveError;
                if (!TryResolveTarget(out root, out resolveError))
                {
                    MessageBox.Show(this, resolveError, "安装位置无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }
            bool services = !args.Any(a => a.Equals("--no-services", StringComparison.OrdinalIgnoreCase));
            string logPath = Path.Combine(Product.LogDirectory,
                (uninstall ? "uninstall-" : "install-") + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".log");

            Thread worker = new Thread(delegate ()
            {
                string failure = null;
                try
                {
                    using (Log log = new Log(logPath, AppendLog))
                    {
                        log.Write(Product.Name + " " + (uninstall ? "卸载" : "安装") + " v" + Product.Version);
                        log.Write("日志文件：" + logPath);
                        SetupEngine engine = new SetupEngine(log);
                        if (uninstall) engine.Uninstall(true, root);
                        else engine.Install(root, services);
                    }
                }
                catch (Exception error)
                {
                    failure = error.Message;
                    AppendLog("!! " + error.Message);
                }
                finally
                {
                    BeginInvoke((MethodInvoker)delegate { CompleteWork(failure); });
                }
            });
            worker.IsBackground = true;
            worker.Start();
        }

        private void CompleteWork(string failure)
        {
            working = false;
            finished = true;
            progress.Style = ProgressBarStyle.Blocks;
            progress.Value = failure == null ? 100 : 0;
            closeButton.Enabled = true;
            closeButton.Text = "关闭";

            if (failure == null)
            {
                primaryButton.Text = uninstall ? "已卸载" : "完成";
                primaryButton.Enabled = true;
                if (uninstall) Program.ScheduleDelete(Application.ExecutablePath);
            }
            else
            {
                primaryButton.Text = "关闭";
                primaryButton.Enabled = true;
                MessageBox.Show(this, failure, uninstall ? "卸载失败" : "安装失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void AppendLog(string line)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke((MethodInvoker)delegate { AppendLog(line); }); } catch (Exception) { }
                return;
            }
            logBox.AppendText(line + Environment.NewLine);
            logBox.SelectionStart = logBox.TextLength;
            logBox.ScrollToCaret();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                boldFont.Dispose();
                plainFont.Dispose();
                hintFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}