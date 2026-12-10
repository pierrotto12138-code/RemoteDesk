using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace RemoteDesk
{
    internal enum CrossDeskServiceState
    {
        Unknown = 0,
        Stopped = 1,
        Starting = 2,
        Stopping = 3,
        Running = 4,
        Resuming = 5,
        Pausing = 6,
        Paused = 7,
        Registered,
        Missing
    }

    public sealed class HostSnapshot
    {
        public string ExecutablePath { get; set; }
        public string Version { get; set; }
        public string ClientStatus { get; set; }
        public bool ClientRunning { get; set; }
        public bool CustomPathMissing { get; set; }
        internal CrossDeskServiceState ServiceState { get; set; }
        internal int? ServiceStartMode { get; set; }

        public string ServiceStatus
        {
            get
            {
                switch (ServiceState)
                {
                    case CrossDeskServiceState.Stopped: return "已停止";
                    case CrossDeskServiceState.Starting: return "正在启动";
                    case CrossDeskServiceState.Stopping: return "正在停止";
                    case CrossDeskServiceState.Running: return "运行中";
                    case CrossDeskServiceState.Resuming: return "正在继续";
                    case CrossDeskServiceState.Pausing: return "正在暂停";
                    case CrossDeskServiceState.Paused: return "已暂停";
                    case CrossDeskServiceState.Registered: return "已注册 · 运行状态未知";
                    case CrossDeskServiceState.Missing: return "未注册";
                    default: return "状态未知";
                }
            }
        }

        public string ServiceStartup
        {
            get
            {
                if (ServiceState == CrossDeskServiceState.Missing)
                    return "未注册";

                switch (ServiceStartMode)
                {
                    case 2: return "自动启动";
                    case 3: return "按需启动";
                    case 4: return "禁用";
                    default: return "未知";
                }
            }
        }

        public string LockScreenNote
        {
            get
            {
                switch (ServiceState)
                {
                    case CrossDeskServiceState.Running:
                        return "服务正在运行。锁屏后用手机重新连接，验证登录界面的画面和输入。";
                    case CrossDeskServiceState.Missing:
                        return "服务未注册。请在 CrossDesk 设置中检查锁屏控制服务。";
                    case CrossDeskServiceState.Stopped:
                    case CrossDeskServiceState.Paused:
                        return "打开 CrossDesk 后刷新，确认服务正在运行，再用手机测试锁屏重连。";
                    default:
                        return "请在 CrossDesk 中确认锁屏控制服务正在运行，再用手机测试锁屏重连。";
                }
            }
        }

        public string PreSignInNote =>
            "Windows 服务启动类型 · " + ServiceStartup + "。在 Windows 安装版 CrossDesk 中确认已启用开机自启，再实测重启后未登录能否连接。";

        public string ToDiagnosticText()
        {
            return string.Join(Environment.NewLine,
                "RemoteDesk 0.1.0",
                "Windows · " + Environment.OSVersion.Version,
                "CrossDesk · " + (ExecutablePath == null ? "未找到" : (Version ?? "版本未知")),
                "手动指定的路径 · " + (CustomPathMissing ? "无效，已尝试自动检测" : "无异常"),
                "当前 Windows 会话 · " + ClientStatus,
                "CrossDeskService · " + ServiceStatus,
                "Windows 服务启动类型 · " + ServiceStartup,
                "锁屏重连 · " + LockScreenNote,
                "手机端连接 · 待实测");
        }
    }

    public sealed class ServiceCommandResult
    {
        public bool Success { get; set; }
        public string Message { get; set; }
    }

    public sealed class CrossDeskHost
    {
        private const string AppSettings = @"Software\RemoteDesk";
        private const string LegacyAppSettings = @"Software\DeskDock";
        private const string ServiceName = "CrossDeskService";
        private const string Services = @"SYSTEM\CurrentControlSet\Services\";
        private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        private const string ExecutableName = "CrossDesk.exe";

        /// <summary>
        /// 本程序自带的 CrossDesk：安装版在 &lt;安装目录&gt;\CrossDesk，便携版在 &lt;exe 目录&gt;\CrossDesk。
        /// 找不到就返回 null，交给后面的注册表/默认路径兜底。
        /// </summary>
        private static string BundledExecutable()
        {
            try
            {
                string baseDirectory = AppContext.BaseDirectory;
                if (string.IsNullOrEmpty(baseDirectory)) return null;
                baseDirectory = baseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                string parent = Path.GetDirectoryName(baseDirectory);
                if (!string.IsNullOrEmpty(parent) && File.Exists(Path.Combine(parent, "installed.json")))
                    return Path.Combine(parent, "CrossDesk", ExecutableName);

                string sibling = Path.Combine(baseDirectory, "CrossDesk", ExecutableName);
                return File.Exists(sibling) ? sibling : null;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (SecurityException) { return null; }
        }
        private static readonly Regex ServiceExecutable = new Regex(
            @"^\s*""?(?<path>[^""]*?[\\/]crossdesk_service\.exe)(?=""|\s|$)", RegexOptions.IgnoreCase);

        public HostSnapshot Inspect()
        {
            var registration = ReadServiceRegistration();
            string customPath = ReadCustomPath();
            string executable = ValidExecutable(customPath);
            bool customPathMissing = customPath != null && executable == null;
            if (executable == null)
            {
                // 优先用随本程序一起安装的那份 CrossDesk（"全在一个文件夹"）
                executable = ValidExecutable(BundledExecutable())
                    ?? GetInstalledPath(RegistryHive.CurrentUser, RegistryView.Default)
                    ?? GetInstalledPath(RegistryHive.LocalMachine, RegistryView.Registry64)
                    ?? GetInstalledPath(RegistryHive.LocalMachine, RegistryView.Registry32)
                    ?? registration.ClientPath
                    ?? ValidExecutable(Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CrossDesk", ExecutableName))
                    ?? ValidExecutable(Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "CrossDesk", ExecutableName));
            }

            string version = null;
            if (executable != null)
            {
                try
                {
                    version = FileVersionInfo.GetVersionInfo(executable).ProductVersion;
                }
                catch (Win32Exception) { }
                catch (IOException) { }
            }

            using (Process client = FindClient())
            {
                return new HostSnapshot
                {
                    ExecutablePath = executable,
                    Version = string.IsNullOrWhiteSpace(version) ? null : version,
                    CustomPathMissing = customPathMissing,
                    ClientRunning = client != null,
                    ClientStatus = client == null ? "当前会话未检测到" : "当前会话运行中",
                    ServiceState = ReadServiceState(registration.Exists),
                    ServiceStartMode = registration.StartMode
                };
            }
        }

        public void SetCustomPath(string path)
        {
            string executable = ValidExecutable(path);
            if (executable == null)
                throw new ArgumentException("请选择现有的 CrossDesk.exe。", nameof(path));

            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(AppSettings))
                key.SetValue("CrossDeskPath", executable);
        }

        public void ResetCustomPath()
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(AppSettings, true))
                key?.DeleteValue("CrossDeskPath", false);
            using (RegistryKey legacy = Registry.CurrentUser.OpenSubKey(LegacyAppSettings, true))
                legacy?.DeleteValue("CrossDeskPath", false);
        }

        public string OpenClient(string executable)
        {
            using (Process client = FindClient())
            {
                if (client != null)
                {
                    IntPtr window = GetMainWindow(client);
                    if (window == IntPtr.Zero)
                        return "CrossDesk 已在运行，请从 Windows 托盘打开。";
                    if (IsIconic(window))
                        ShowWindowAsync(window, 9);
                    return SetForegroundWindow(window)
                        ? "已打开 CrossDesk。"
                        : "CrossDesk 已在运行，请从任务栏或托盘打开。";
                }
            }

            executable = ValidExecutable(executable);
            if (executable == null)
                return "未找到 CrossDesk.exe，请安装 CrossDesk 或手动选择路径。";

            using (Process process = Process.Start(new ProcessStartInfo(executable)
            {
                WorkingDirectory = Path.GetDirectoryName(executable),
                UseShellExecute = true
            }))
            {
                return "已请求启动 CrossDesk。";
            }
        }

        public ServiceCommandResult StartService()
        {
            return RunServiceCommand(true);
        }

        public ServiceCommandResult StopService()
        {
            return RunServiceCommand(false);
        }

        private static ServiceCommandResult RunServiceCommand(bool start)
        {
            const int timeoutMilliseconds = 10000;
            string arguments = (start ? "start " : "stop ") + ServiceName;
            string command = "sc " + arguments;
            var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"), arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            try
            {
                using (Process process = Process.Start(startInfo))
                {
                    if (process == null)
                    {
                        Log.Error(command + " -> sc.exe 未启动");
                        return new ServiceCommandResult { Message = "无法启动 sc.exe。" };
                    }

                    if (!process.WaitForExit(timeoutMilliseconds))
                    {
                        Log.Error(command + " -> timeout");
                        try
                        {
                            process.Kill();
                        }
                        catch (InvalidOperationException)
                        {
                            // The process exited after the timeout.
                        }
                        catch (Win32Exception error)
                        {
                            Log.Exception(error, command + " timeout cleanup");
                        }

                        return new ServiceCommandResult { Message = "服务命令超时。请查看刷新后的服务状态。" };
                    }

                    int exitCode = process.ExitCode;
                    string stdout = process.StandardOutput.ReadToEnd();
                    string stderr = process.StandardError.ReadToEnd();
                    ServiceCommandResult result = GetServiceCommandResult(start, exitCode,
                        string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
                    string logMessage = command + " -> " + exitCode;
                    if (result.Success)
                        Log.Info(logMessage);
                    else
                        Log.Error(logMessage);
                    return result;
                }
            }
            catch (Win32Exception error) when (error.NativeErrorCode == 5)
            {
                Log.Error(command + " -> 5 (sc.exe 启动被拒绝)");
                return GetServiceCommandResult(start, 5, null);
            }
            catch (Exception error) when (error is Win32Exception || error is IOException
                || error is InvalidOperationException || error is UnauthorizedAccessException || error is SecurityException)
            {
                Log.Exception(error, command);
                return new ServiceCommandResult { Message = "无法执行 CrossDesk 服务命令，请查看日志。" };
            }
        }

        private static ServiceCommandResult GetServiceCommandResult(bool start, int exitCode, string output)
        {
            switch (exitCode)
            {
                case 0:
                    return new ServiceCommandResult
                    {
                        Success = true,
                        Message = start ? "已提交启动服务请求。" : "已提交停止服务请求。"
                    };
                case 5:
                    return new ServiceCommandResult { Message = "需要以管理员身份运行 RemoteDesk。" };
                case 1060:
                    return new ServiceCommandResult { Message = "CrossDesk 服务未注册。" };
                case 1056:
                    return new ServiceCommandResult { Success = true, Message = "服务已经在运行。" };
                case 1062:
                    return new ServiceCommandResult { Success = true, Message = "服务已经停止。" };
                default:
                    const int summaryLimit = 180;
                    string summary = Regex.Replace((output ?? string.Empty).Trim(), @"\s+", " ");
                    if (summary.Length > summaryLimit)
                        summary = summary.Substring(0, summaryLimit) + "…";
                    if (summary.Length == 0)
                        summary = "无输出";
                    return new ServiceCommandResult { Message = "sc.exe 返回 " + exitCode + "：" + summary };
            }
        }

        private static Process FindClient()
        {
            int sessionId;
            using (Process process = Process.GetCurrentProcess())
                sessionId = process.SessionId;

            Process result = null;
            foreach (Process candidate in Process.GetProcessesByName("CrossDesk"))
            {
                try
                {
                    if (result == null && candidate.SessionId == sessionId && !candidate.HasExited)
                    {
                        result = candidate;
                        continue;
                    }
                }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
                candidate.Dispose();
            }
            return result;
        }

        private static IntPtr GetMainWindow(Process client)
        {
            try { return client.MainWindowHandle; }
            catch (InvalidOperationException) { return IntPtr.Zero; }
            catch (Win32Exception) { return IntPtr.Zero; }
        }

        private static string ReadCustomPath()
        {
            string path = ReadPath(AppSettings);
            if (path != null)
                return path;

            // Migrate the old DeskDock setting once, keeping the legacy key as a fallback.
            string legacyPath = ReadPath(LegacyAppSettings);
            if (legacyPath == null)
                return null;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(AppSettings))
                    key.SetValue("CrossDeskPath", legacyPath);
            }
            catch (SecurityException) { }
            catch (UnauthorizedAccessException) { }
            return legacyPath;
        }

        private static string ReadPath(string settings)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(settings))
                    return key?.GetValue("CrossDeskPath") as string;
            }
            catch (SecurityException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private static string? ValidExecutable(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length < 3 || path[1] != ':'
                || (path[2] != Path.DirectorySeparatorChar && path[2] != Path.AltDirectorySeparatorChar))
                return null;
            try
            {
                return string.Equals(Path.GetFileName(path), ExecutableName, StringComparison.OrdinalIgnoreCase)
                    && File.Exists(path) ? path : null;
            }
            catch (ArgumentException) { return null; }
        }

        private static string? GetInstalledPath(RegistryHive hive, RegistryView view)
        {
            try
            {
                using (RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view))
                using (RegistryKey apps = baseKey.OpenSubKey(Uninstall))
                {
                    if (apps == null)
                        return null;

                    foreach (string keyName in apps.GetSubKeyNames().OrderByDescending(
                        name => name.IndexOf("CrossDesk", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        using (RegistryKey? item = apps.OpenSubKey(keyName))
                        {
                            string? displayName = item?.GetValue("DisplayName") as string;
                            if (!string.Equals(displayName, "CrossDesk", StringComparison.OrdinalIgnoreCase))
                                continue;

                            string? location = item?.GetValue("InstallLocation") as string;
                            if (string.IsNullOrWhiteSpace(location))
                                continue;
                            string? path = ValidExecutable(Path.Combine(location.Trim('"'), ExecutableName));
                            if (path != null)
                                return path;
                        }
                    }
                }
            }
            catch (SecurityException) { }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
            catch (ArgumentException) { }
            return null;
        }

        private static (bool Exists, int? StartMode, string? ClientPath) ReadServiceRegistration()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(Services + ServiceName))
                {
                    if (key == null)
                        return (false, null, null);

                    int? startMode = key.GetValue("Start") is int start ? start : null;
                    string? imagePath = key.GetValue("ImagePath") as string;
                    Match service = ServiceExecutable.Match(imagePath ?? string.Empty);
                    string? directory = service.Success ? Path.GetDirectoryName(service.Groups["path"].Value) : null;
                    string? client = directory == null ? null : ValidExecutable(Path.Combine(directory, ExecutableName));
                    return (true, startMode, client);
                }
            }
            catch (SecurityException) { }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
            catch (ArgumentException) { }
            return (false, null, null);
        }

        private static CrossDeskServiceState ReadServiceState(bool registered)
        {
            const uint ScManagerConnect = 0x0001;
            const uint ServiceQueryStatus = 0x0004;
            const int ErrorServiceDoesNotExist = 1060;
            using (ServiceHandle manager = OpenSCManager(null, null, ScManagerConnect))
            {
                if (!manager.IsInvalid)
                {
                    using (ServiceHandle service = OpenService(manager, ServiceName, ServiceQueryStatus))
                    {
                        if (service.IsInvalid)
                        {
                            if (Marshal.GetLastWin32Error() == ErrorServiceDoesNotExist)
                                return CrossDeskServiceState.Missing;
                        }
                        else if (QueryServiceStatus(service, out ServiceState status)
                            && status.CurrentState >= (uint)CrossDeskServiceState.Stopped
                            && status.CurrentState <= (uint)CrossDeskServiceState.Paused)
                        {
                            return (CrossDeskServiceState)status.CurrentState;
                        }
                    }
                }
            }

            return registered ? CrossDeskServiceState.Registered : CrossDeskServiceState.Unknown;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ServiceState
        {
            public uint Type;
            public uint CurrentState;
            public uint ControlsAccepted;
            public uint Win32ExitCode;
            public uint ServiceSpecificExitCode;
            public uint CheckPoint;
            public uint WaitHint;
        }

        private sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            private ServiceHandle() : base(true) { }
            protected override bool ReleaseHandle() => CloseServiceHandle(handle);
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ServiceHandle OpenSCManager(string machineName, string databaseName, uint access);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ServiceHandle OpenService(ServiceHandle manager, string serviceName, uint access);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryServiceStatus(ServiceHandle service, out ServiceState state);

        [DllImport("advapi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseServiceHandle(IntPtr handle);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsIconic(IntPtr window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindowAsync(IntPtr window, int command);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr window);
    }
}



