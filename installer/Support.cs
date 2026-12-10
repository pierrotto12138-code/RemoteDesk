using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using Microsoft.Win32;

namespace RemoteDesk.Setup
{
    internal static class Product
    {
        internal const string Name = "RemoteDesk";
        internal const string RootFolderName = "RemoteDesk";
        internal const string ManifestFileName = "installed.json";
        internal const string UninstallerFileName = "RemoteDesk-Uninstall.exe";
        internal const string UpdaterFileName = "RemoteDesk-Update.exe";
        internal const string MarkerFileName = "installed-by-remotedesk.txt";
        internal const string MarkerText = "RemoteDesk";
        internal const string IconFileName = "app-icon.ico";
        internal const int ManifestSchema = 2;

        /// <summary>数据目录：日志与运行期数据，卸载时保留。</summary>
        internal static string DataRoot
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), RootFolderName); }
        }

        internal static string LogDirectory
        {
            get { return Path.Combine(DataRoot, "logs"); }
        }

        internal static string DefaultRoot
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), RootFolderName); }
        }

        internal static string Version
        {
            get
            {
                Version v = typeof(Product).Assembly.GetName().Version;
                if (v == null) return "0.0.0";
                return string.Format(CultureInfo.InvariantCulture, "{0}.{1}.{2}", v.Major, v.Minor, v.Build);
            }
        }
    }

    /// <summary>安装位置校验：这里是唯一允许把程序写到磁盘的地方，所有入口都必须过这一关。</summary>
    internal static class PathGuard
    {
        // 盘根下这些名字会与 "C:\Program Files" 的前缀冲突（未加引号的命令行会被解析到这里）
        private static readonly string[] PrefixShadow =
        {
            "program", "programs", "program file", "program files", "progra", "progr", "pro"
        };

        internal static string Normalize(string target)
        {
            if (target == null) throw new IOException("请填写安装位置。");
            string trimmed = target.Trim().Trim('"');
            if (trimmed.Length == 0) throw new IOException("请填写安装位置。");
            if (trimmed.StartsWith(@"\\", StringComparison.Ordinal)) throw new IOException("不支持网络路径：" + trimmed);
            if (!Path.IsPathRooted(trimmed)) throw new IOException("请填写完整的本地路径：" + trimmed);
            return PathGuard.TrimEnd(Path.GetFullPath(trimmed));
        }

        internal static void Validate(string target)
        {
            string full = Normalize(target);
            string root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) throw new IOException("路径无效：" + target);

            if (string.Equals(full, PathGuard.TrimEnd(root), StringComparison.OrdinalIgnoreCase))
                throw new IOException("请选择专用文件夹，不要直接使用磁盘根目录。");

            string leaf = Path.GetFileName(full);
            string parent = Path.GetDirectoryName(full) ?? string.Empty;
            bool directlyUnderRoot = string.Equals(
                PathGuard.TrimEnd(parent),
                PathGuard.TrimEnd(root),
                StringComparison.OrdinalIgnoreCase);

            if (directlyUnderRoot && PrefixShadow.Any(n => string.Equals(leaf, n, StringComparison.OrdinalIgnoreCase)))
                throw new IOException(string.Format(CultureInfo.CurrentCulture,
                    "不能安装到 {0}。\r\n\r\n" +
                    "这个名字与 C:\\Program Files 的前缀冲突：Windows 每次登录都会弹出「文件名警告」，" +
                    "而且任何未加引号的 C:\\Program Files\\… 命令都会先命中这个目录。\r\n\r\n" +
                    "请改用 {1} 或 D:\\Apps\\RemoteDesk 这类独立目录。", full, Product.DefaultRoot));

            // 祖先目录同样不能踩这个坑：装到 C:\Program\RemoteDesk 一样会把 C:\Program 造出来
            // 例外：真正的 %ProgramFiles% / %ProgramFiles(x86)% 本身是合法目录
            string realProgramFiles = PathGuard.TrimEnd(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
            string realProgramFilesX86 = PathGuard.TrimEnd(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
            for (string current = full; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                string above = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(above)) break;
                if (!string.Equals(PathGuard.TrimEnd(above), PathGuard.TrimEnd(root), StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(PathGuard.TrimEnd(current), realProgramFiles, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(PathGuard.TrimEnd(current), realProgramFilesX86, StringComparison.OrdinalIgnoreCase)) continue;
                string segment = Path.GetFileName(current);
                if (!PrefixShadow.Any(n => string.Equals(segment, n, StringComparison.OrdinalIgnoreCase))) continue;
                throw new IOException(string.Format(CultureInfo.CurrentCulture,
                    "路径里不能包含 {0} 这样的目录。\r\n\r\n" +
                    "它与 C:\\Program Files 的前缀冲突，会在盘根留下同名的文件夹，Windows 每次登录都会弹「文件名警告」，" +
                    "未加引号的 C:\\Program Files\\… 命令也会先命中它。\r\n\r\n" +
                    "请换一个上层目录，例如 {1}。", current, Product.DefaultRoot));
            }

            foreach (string forbidden in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                         Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                         Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                         Environment.GetFolderPath(Environment.SpecialFolder.System),
                     })
            {
                string f = PathGuard.TrimEnd(forbidden ?? string.Empty);
                if (f.Length == 0) continue;
                if (string.Equals(full, f, StringComparison.OrdinalIgnoreCase) ||
                    full.StartsWith(f + "\\", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("不能安装到系统目录：" + full);
            }

            if (File.Exists(full)) throw new IOException("该位置是一个文件，不是文件夹：" + full);

            AssertPlain(full);
        }

        /// <summary>路径及其全部祖先都不能是重解析点，否则删除/替换会穿过链接。</summary>
        internal static void AssertPlain(string path)
        {
            string current = Path.GetFullPath(path);
            while (!string.IsNullOrEmpty(current))
            {
                if (Directory.Exists(current) || File.Exists(current))
                {
                    FileAttributes attributes = File.GetAttributes(current);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("路径包含链接/重解析点，出于安全考虑已停止：" + current);
                }
                string parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase)) break;
                current = parent;
            }
        }

        /// <summary>去掉结尾的分隔符（.NET Framework 没有 Path.TrimEndingDirectorySeparator）。</summary>
        internal static string TrimEnd(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            string trimmed = path.TrimEnd('\\', '/');
            return trimmed.Length == 0 ? path : trimmed;
        }

        /// <summary>取相对路径（.NET Framework 没有 Path.GetRelativePath）。</summary>
        internal static string RelativePath(string baseDirectory, string fullPath)
        {
            string prefix = TrimEnd(Path.GetFullPath(baseDirectory)) + "\\";
            string full = Path.GetFullPath(fullPath);
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new IOException("路径不在预期目录内：" + fullPath);
            return full.Substring(prefix.Length);
        }

        /// <summary>确保 child 位于 parent 之内（防止清单被篡改后越界删除）。</summary>
        internal static string CombineInside(string parent, string relative)
        {
            if (relative == null) throw new IOException("安装清单包含空路径。");
            if (Path.IsPathRooted(relative)) throw new IOException("安装清单包含绝对路径：" + relative);
            string p = Path.GetFullPath(parent);
            string prefix = PathGuard.TrimEnd(p) + "\\";
            string full = Path.GetFullPath(Path.Combine(p, relative));
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new IOException("安装清单路径越界：" + relative);
            return full;
        }
    }

    [DataContract]
    internal sealed class InstalledService
    {
        [DataMember(Name = "name", Order = 0)]
        public string Name { get; set; }

        [DataMember(Name = "image", Order = 1)]
        public string Image { get; set; }
    }

    [DataContract]
    internal sealed class InstalledManifest
    {
        [DataMember(Name = "schema", Order = 0)]
        public int Schema { get; set; }

        [DataMember(Name = "product", Order = 1)]
        public string ProductName { get; set; }

        [DataMember(Name = "version", Order = 2)]
        public string Version { get; set; }

        [DataMember(Name = "root", Order = 3)]
        public string Root { get; set; }

        [DataMember(Name = "appDir", Order = 4)]
        public string AppDir { get; set; }

        [DataMember(Name = "files", Order = 5)]
        public string[] Files { get; set; }

        [DataMember(Name = "fileHashes", Order = 6)]
        public Dictionary<string, string> FileHashes { get; set; }

        [DataMember(Name = "services", Order = 7)]
        public InstalledService[] Services { get; set; }

        [DataMember(Name = "installedAt", Order = 8)]
        public string InstalledAt { get; set; }

        internal static InstalledManifest Load(string path)
        {
            if (!File.Exists(path)) return null;
            try
            {
                using (FileStream stream = File.OpenRead(path))
                {
                    DataContractJsonSerializerSettings settings = new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true };
                    DataContractJsonSerializer serializer = new DataContractJsonSerializer(typeof(InstalledManifest), settings);
                    InstalledManifest manifest = serializer.ReadObject(stream) as InstalledManifest;
                    if (manifest == null) throw new IOException("安装清单为空。");
                    if (manifest.Schema < 1 || manifest.Schema > Product.ManifestSchema)
                        throw new IOException("安装清单版本不受支持（schema=" + manifest.Schema.ToString(CultureInfo.InvariantCulture) + "）。");
                    return manifest;
                }
            }
            catch (SerializationException error)
            {
                throw new IOException("安装清单已损坏：" + error.Message, error);
            }
        }

        internal void Save(string path)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            using (FileStream stream = File.Create(path))
            {
                DataContractJsonSerializerSettings settings = new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true };
                DataContractJsonSerializer serializer = new DataContractJsonSerializer(typeof(InstalledManifest), settings);
                serializer.WriteObject(stream, this);
            }
        }
    }

    /// <summary>差量更新包里的 delta.json：从哪个版本到哪个版本、改了哪些文件、删了哪些文件。</summary>
    [DataContract]
    internal sealed class DeltaManifest
    {
        [DataMember(Name = "from", Order = 0)]
        public string From { get; set; }

        [DataMember(Name = "to", Order = 1)]
        public string To { get; set; }

        /// <summary>需要写入的文件：相对路径 → 新文件 SHA256。</summary>
        [DataMember(Name = "changed", Order = 2)]
        public Dictionary<string, string> Changed { get; set; }

        [DataMember(Name = "removed", Order = 3)]
        public string[] Removed { get; set; }

        /// <summary>更新后的完整文件清单，用来重写 installed.json。</summary>
        [DataMember(Name = "all", Order = 4)]
        public Dictionary<string, string> All { get; set; }

        internal static DeltaManifest Load(string path)
        {
            if (!File.Exists(path)) throw new IOException("更新包里缺少 delta.json。");
            try
            {
                using (FileStream stream = File.OpenRead(path))
                {
                    DataContractJsonSerializerSettings settings =
                        new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true };
                    DataContractJsonSerializer serializer = new DataContractJsonSerializer(typeof(DeltaManifest), settings);
                    DeltaManifest delta = serializer.ReadObject(stream) as DeltaManifest;
                    if (delta == null || string.IsNullOrEmpty(delta.To) || delta.All == null)
                        throw new IOException("delta.json 内容无效。");
                    if (delta.Changed == null) delta.Changed = new Dictionary<string, string>();
                    if (delta.Removed == null) delta.Removed = new string[0];
                    return delta;
                }
            }
            catch (SerializationException error)
            {
                throw new IOException("delta.json 已损坏：" + error.Message, error);
            }
        }
    }

    internal static class Hashing
    {
        internal static string File(string path)
        {
            using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
            using (FileStream stream = System.IO.File.OpenRead(path))
            {
                byte[] hash = sha.ComputeHash(stream);
                StringBuilder builder = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return builder.ToString();
            }
        }
    }

    internal sealed class ToolResult
    {
        internal int ExitCode { get; set; }
        internal string Output { get; set; }
        internal bool TimedOut { get; set; }
    }

    internal static class Tools
    {
        internal static readonly string ScExe = Path.Combine(Environment.SystemDirectory, "sc.exe");

        internal static ToolResult Run(string exe, string arguments, int timeoutSeconds, Log log)
        {
            ProcessStartInfo info = new ProcessStartInfo(exe, arguments);
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            string directory = Path.GetDirectoryName(exe);
            if (!string.IsNullOrEmpty(directory)) info.WorkingDirectory = directory;

            StringBuilder buffer = new StringBuilder();
            using (Process process = Process.Start(info))
            {
                if (process == null) throw new IOException("无法启动 " + Path.GetFileName(exe));
                DataReceivedEventHandler collect = delegate (object sender, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    lock (buffer) buffer.AppendLine(e.Data);
                };
                process.OutputDataReceived += collect;
                process.ErrorDataReceived += collect;
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                bool exited = process.WaitForExit(Math.Max(1, timeoutSeconds) * 1000);
                if (!exited)
                {
                    try { process.Kill(); } catch (Exception) { }
                    if (log != null) log.Write("  超时：" + Path.GetFileName(exe) + " " + arguments);
                    return new ToolResult { ExitCode = -1, Output = buffer.ToString(), TimedOut = true };
                }
                process.WaitForExit(); // 等待异步读取结束

                ToolResult result = new ToolResult { ExitCode = process.ExitCode, Output = buffer.ToString() };
                if (log != null)
                {
                    log.Write("  " + Path.GetFileName(exe) + " " + arguments + " → 退出码 " + result.ExitCode.ToString(CultureInfo.InvariantCulture));
                    foreach (string line in result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Take(20))
                        log.Write("    " + line.Trim());
                }
                return result;
            }
        }

        internal static ToolResult RunChecked(string exe, string arguments, int timeoutSeconds, Log log, params int[] allowed)
        {
            ToolResult result = Run(exe, arguments, timeoutSeconds, log);
            if (result.TimedOut)
                throw new TimeoutException(Path.GetFileName(exe) + " 执行超时。");
            if (allowed != null && allowed.Length > 0 && !allowed.Contains(result.ExitCode))
                throw new IOException(string.Format(CultureInfo.CurrentCulture,
                    "{0} 返回 {1}。{2}{3}", Path.GetFileName(exe), result.ExitCode, Environment.NewLine, result.Output.Trim()));
            return result;
        }
    }

    internal static class ServiceControl
    {
        internal static bool Exists(string name)
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name))
                    return key != null;
            }
            catch (Exception) { return false; }
        }

        internal static string ImagePath(string name)
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name))
                {
                    if (key == null) return null;
                    object value = key.GetValue("ImagePath");
                    return value == null ? null : value.ToString();
                }
            }
            catch (Exception) { return null; }
        }

        /// <summary>ImagePath 是否指向 expected（忽略引号、参数与大小写差异）。</summary>
        internal static bool PointsTo(string name, string expected)
        {
            string image = ImagePath(name);
            if (string.IsNullOrEmpty(image) || string.IsNullOrEmpty(expected)) return false;
            string raw = image.Trim();

            // 标准的带引号写法："C:\...\x.exe" --service
            if (raw.StartsWith("\"", StringComparison.Ordinal))
            {
                int closing = raw.IndexOf('"', 1);
                if (closing > 1) raw = raw.Substring(1, closing - 1);
                return string.Equals(raw, expected, StringComparison.OrdinalIgnoreCase);
            }
            // 未加引号：可能是整条路径，也可能后面跟了参数
            return string.Equals(raw, expected, StringComparison.OrdinalIgnoreCase) ||
                   raw.StartsWith(expected + " ", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>取出 ImagePath 里的可执行文件路径（去掉引号与参数）。</summary>
        internal static string ImageExecutable(string name)
        {
            string image = ImagePath(name);
            if (string.IsNullOrEmpty(image)) return null;
            string raw = image.Trim();
            if (raw.StartsWith("\"", StringComparison.Ordinal))
            {
                int closing = raw.IndexOf('"', 1);
                return closing > 1 ? raw.Substring(1, closing - 1) : null;
            }
            return raw;
        }

        /// <summary>服务存在，但登记的可执行文件已经不在了。</summary>
        internal static bool IsOrphaned(string name)
        {
            if (!Exists(name)) return false;
            string executable = ImageExecutable(name);
            return string.IsNullOrEmpty(executable) || !File.Exists(executable);
        }

        internal static void Stop(string name, Log log)
        {
            if (!Exists(name)) return;
            Tools.Run(Tools.ScExe, "stop \"" + name + "\"", 60, log);
            for (int i = 0; i < 60; i++)
            {
                string state = QueryState(name);
                if (state == null || string.Equals(state, "STOPPED", StringComparison.OrdinalIgnoreCase)) return;
                System.Threading.Thread.Sleep(500);
            }
            throw new TimeoutException("服务 " + name + " 未能停止。");
        }

        internal static void Delete(string name, Log log)
        {
            if (!Exists(name)) return;
            Tools.RunChecked(Tools.ScExe, "delete \"" + name + "\"", 60, log, 0);
        }

        internal static string QueryState(string name)
        {
            ToolResult result = Tools.Run(Tools.ScExe, "query \"" + name + "\"", 20, null);
            if (result.ExitCode != 0) return null;
            foreach (string line in result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = line.Trim();
                if (!trimmed.StartsWith("STATE", StringComparison.OrdinalIgnoreCase)) continue;
                string[] parts = trimmed.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string part in parts)
                {
                    if (part.Equals("RUNNING", StringComparison.OrdinalIgnoreCase)) return "RUNNING";
                    if (part.Equals("STOPPED", StringComparison.OrdinalIgnoreCase)) return "STOPPED";
                    if (part.Equals("START_PENDING", StringComparison.OrdinalIgnoreCase)) return "START_PENDING";
                    if (part.Equals("STOP_PENDING", StringComparison.OrdinalIgnoreCase)) return "STOP_PENDING";
                }
            }
            return "UNKNOWN";
        }

        internal static void WaitRunning(string name, int seconds)
        {
            for (int i = 0; i < seconds * 2; i++)
            {
                if (string.Equals(QueryState(name), "RUNNING", StringComparison.OrdinalIgnoreCase)) return;
                System.Threading.Thread.Sleep(500);
            }
            throw new TimeoutException("服务 " + name + " 未能进入运行状态。");
        }
    }

    internal sealed class Log : IDisposable
    {
        private readonly object gate = new object();
        private readonly StreamWriter writer;
        private readonly Action<string> sink;

        internal Log(string path, Action<string> sink)
        {
            this.sink = sink;
            try
            {
                string directory = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                writer = new StreamWriter(path, false, new UTF8Encoding(false));
            }
            catch (Exception)
            {
                writer = null; // 没权限写日志也不能挡住安装
            }
        }

        internal string FilePath { get; private set; }

        internal void Write(string message)
        {
            string line = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + message;
            lock (gate)
            {
                if (writer != null)
                {
                    try { writer.WriteLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "  " + message); writer.Flush(); }
                    catch (Exception) { }
                }
                if (sink != null)
                {
                    try { sink(line); } catch (Exception) { }
                }
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (writer != null) { try { writer.Dispose(); } catch (Exception) { } }
            }
        }
    }
}