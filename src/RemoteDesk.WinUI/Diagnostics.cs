using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;

namespace RemoteDesk.WinUI;

/// <summary>
/// 一键诊断包：把日志、安装清单、服务状态、系统信息打成一个 zip，方便测试机反馈问题时直接发回来。
/// </summary>
internal static class Diagnostics
{
    private const long MaxLogBytes = 32L * 1024 * 1024;

    public static string Export()
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string staging = Path.Combine(Path.GetTempPath(), "RemoteDesk-diag-" + stamp);
        Directory.CreateDirectory(staging);
        try
        {
            File.WriteAllText(Path.Combine(staging, "system.txt"), Describe(), new UTF8Encoding(false));

            string installRoot = FindInstallRoot();
            if (installRoot != null)
            {
                Copy(Path.Combine(installRoot, "installed.json"), Path.Combine(staging, "installed.json"));
                CopyLogs(Path.Combine(installRoot, "data", "logs"), Path.Combine(staging, "logs"));
                CopyLogs(Path.Combine(installRoot, "Engine", "logs"), Path.Combine(staging, "engine-logs"));
            }
            else
            {
                CopyLogs(Path.Combine(AppPaths.DataRoot, "logs"), Path.Combine(staging, "logs"));
            }

            string zipPath = UniquePath(Path.Combine(DesktopDirectory(), "RemoteDesk-diag-" + stamp + ".zip"));
            ZipFile.CreateFromDirectory(staging, zipPath, CompressionLevel.Optimal, false);
            return zipPath;
        }
        finally
        {
            try { Directory.Delete(staging, true); } catch (IOException) { }
        }
    }

    private static string Describe()
    {
        var text = new StringBuilder();
        text.AppendLine("RemoteDesk " + UpdateService.CurrentVersion);
        text.AppendLine("导出时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        text.AppendLine("安装目录：" + (FindInstallRoot() ?? "(未找到)"));
        text.AppendLine("数据目录：" + AppPaths.DataRoot);
        text.AppendLine("程序位置：" + AppContext.BaseDirectory);
        text.AppendLine("操作系统：" + Environment.OSVersion.VersionString + " (" + Environment.OSVersion.Version + ")");
        text.AppendLine("运行时：" + Environment.Version + " / " + System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);
        text.AppendLine("架构：" + System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture);
        text.AppendLine("更新源：" + (string.IsNullOrWhiteSpace(SettingsStore.UpdateManifestUrl) ? UpdateService.DefaultSource : SettingsStore.UpdateManifestUrl));
        text.AppendLine();

        string crossDesk = TryCrossDeskPath();
        text.AppendLine("CrossDesk：" + (crossDesk ?? "(未检测到)"));
        if (crossDesk != null)
        {
            try { text.AppendLine("  版本：" + FileVersionInfo.GetVersionInfo(crossDesk).ProductVersion); }
            catch (Exception) { }
        }
        text.AppendLine();
        text.AppendLine("服务状态：");
        foreach (string name in new[] { "RemoteDeskEngine", "CrossDeskService" })
        {
            string output = Query(name);
            text.AppendLine(output.Trim().Length == 0 ? "  " + name + ": (无输出)" : "  " + output.Trim().Replace("\n", "\n  "));
        }
        return text.ToString();
    }

    private static string FindInstallRoot()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"Software\RemoteDesk");
            if (key?.GetValue("InstallDir") is string dir && Directory.Exists(dir)) return dir;
        }
        catch (Exception) { }

        string parent = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
        return File.Exists(Path.Combine(parent, "installed.json")) ? parent : null;
    }

    private static string TryCrossDeskPath()
    {
        string[] candidates =
        {
            Path.Combine(AppContext.BaseDirectory, "..", "CrossDesk", "CrossDesk.exe"),
            @"D:\0_APP\CrossDesk\CrossDesk.exe",
        };
        foreach (string candidate in candidates)
        {
            string full = Path.GetFullPath(candidate);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    private static string Query(string service)
    {
        try
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"), "query \"" + service + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(info);
            if (process == null) return string.Empty;
            string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit(5000);
            return output;
        }
        catch (Exception error)
        {
            return "(查询失败：" + error.Message + ")";
        }
    }

    private static void CopyLogs(string source, string destination)
    {
        if (!Directory.Exists(source)) return;
        Directory.CreateDirectory(destination);
        long budget = MaxLogBytes;
        foreach (string file in Directory.GetFiles(source, "*.log").OrderByDescending(File.GetLastWriteTimeUtc).Take(20))
        {
            long size = new FileInfo(file).Length;
            if (size > budget) continue;
            budget -= size;
            try { File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true); } catch (IOException) { }
        }
    }

    private static void Copy(string source, string destination)
    {
        try { if (File.Exists(source)) File.Copy(source, destination, true); }
        catch (IOException) { }
    }

    private static string DesktopDirectory()
    {
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (Directory.Exists(desktop)) return desktop;
        return AppPaths.DataRoot;
    }

    private static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path) ?? "";
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = 2; i < 1000; i++)
        {
            string candidate = Path.Combine(dir, name + "-" + i + ext);
            if (!File.Exists(candidate)) return candidate;
        }
        return path;
    }
}