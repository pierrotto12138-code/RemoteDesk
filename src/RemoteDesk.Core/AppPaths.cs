using System;
using System.IO;

namespace RemoteDesk
{
    /// <summary>
    /// 本程序自己的运行数据（设置、日志、设备列表、快捷启动项）统一从这里取路径。
    /// 目标是"所有东西都待在安装目录里"，所以：
    ///   安装版   &lt;安装目录&gt;\app\RemoteDesk.exe  → &lt;安装目录&gt;\data
    ///   便携版   exe 旁边放一个 portable.txt      → &lt;exe 所在目录&gt;\data
    ///   都没有                                    → %LOCALAPPDATA%\RemoteDesk（兼容旧安装）
    /// 环境变量 REMOTEDESK_DATA（绝对路径）可以强制指定，便于测试或特殊部署。
    /// </summary>
    internal static class AppPaths
    {
        private const string PortableMarker = "portable.txt";
        private const string InstallManifest = "installed.json";

        public static string DataRoot
        {
            get { return Resolve(); }
        }

        public static string LogDirectory
        {
            get { return Path.Combine(DataRoot, "logs"); }
        }

        private static string Resolve()
        {
            string overridden = Environment.GetEnvironmentVariable("REMOTEDESK_DATA");
            if (!string.IsNullOrWhiteSpace(overridden) && Path.IsPathRooted(overridden))
                return overridden;

            string baseDirectory = AppContext.BaseDirectory;
            if (!string.IsNullOrEmpty(baseDirectory))
                baseDirectory = baseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (!string.IsNullOrEmpty(baseDirectory))
            {
                // 安装版：exe 在 <安装目录>\app 下，清单在上一级 → 数据落在 <安装目录>\data
                string parent = Path.GetDirectoryName(baseDirectory);
                if (!string.IsNullOrEmpty(parent) && File.Exists(Path.Combine(parent, InstallManifest)))
                    return Path.Combine(parent, "data");

                // 便携版：用户在这份解压目录里放了 portable.txt
                if (File.Exists(Path.Combine(baseDirectory, PortableMarker)))
                    return Path.Combine(baseDirectory, "data");
            }

            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteDesk");
        }
    }
}