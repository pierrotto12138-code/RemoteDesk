using System;
using System.Diagnostics;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace RemoteDesk
{
    internal static class SettingsStore
    {
        private const string AppSettings = @"Software\RemoteDesk";
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValue = "RemoteDesk";

        public static bool StartMinimized
        {
            get { return ReadBool("StartMinimized"); }
            set { WriteBool("StartMinimized", value); }
        }

        public static bool LaunchAtStartup
        {
            get
            {
                try
                {
                    using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey))
                        return key != null && key.GetValue(RunValue) != null;
                }
                catch (SecurityException) { return false; }
                catch (UnauthorizedAccessException) { return false; }
            }
            set
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value)
                    {
                        string executable = Process.GetCurrentProcess().MainModule.FileName;
                        key.SetValue(RunValue, "\"" + executable + "\" --minimized");
                    }
                    else
                    {
                        key.DeleteValue(RunValue, false);
                    }
                }
            }
        }

        public static string LogDirectory
        {
            get { return AppPaths.LogDirectory; }
        }

        public static string DataDirectory
        {
            get { return AppPaths.DataRoot; }
        }

        public static string UpdateManifestUrl
        {
            get { return ReadString("UpdateManifestUrl") ?? ""; }
            set { WriteString("UpdateManifestUrl", (value ?? "").Trim()); }
        }

        /// <summary>更新渠道：dev / stable，只接受同名渠道的清单。</summary>
        public static string UpdateChannel
        {
            get
            {
                string value = ReadString("UpdateChannel");
                return string.IsNullOrWhiteSpace(value) ? "dev" : value.Trim().ToLowerInvariant();
            }
            set { WriteString("UpdateChannel", string.IsNullOrWhiteSpace(value) ? "dev" : value.Trim().ToLowerInvariant()); }
        }

        /// <summary>已经下载好、等着安装的更新包（zip=差量，exe=全量）。</summary>
        public static string PendingUpdatePath
        {
            get { return ReadString("PendingUpdatePath") ?? ""; }
            set { WriteString("PendingUpdatePath", value ?? ""); }
        }

        public static string PendingUpdateVersion
        {
            get { return ReadString("PendingUpdateVersion") ?? ""; }
            set { WriteString("PendingUpdateVersion", value ?? ""); }
        }

        public static string PendingUpdateNotes
        {
            get { return ReadString("PendingUpdateNotes") ?? ""; }
            set { WriteString("PendingUpdateNotes", value ?? ""); }
        }
        public static string DeviceName
        {
            get
            {
                string name = ReadString("DeviceName");
                return string.IsNullOrWhiteSpace(name) ? Environment.MachineName : name;
            }
            set
            {
                WriteString("DeviceName", (value ?? "").Trim());
            }
        }

        private static string ReadString(string name)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(AppSettings))
                    return key == null ? null : Convert.ToString(key.GetValue(name, ""));
            }
            catch (SecurityException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private static void WriteString(string name, string value)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(AppSettings))
                key.SetValue(name, value ?? "", RegistryValueKind.String);
        }

        private static bool ReadBool(string name)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(AppSettings))
                    return key != null && Convert.ToInt32(key.GetValue(name, 0)) != 0;
            }
            catch (SecurityException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (FormatException) { return false; }
            catch (InvalidCastException) { return false; }
        }

        private static void WriteBool(string name, bool value)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(AppSettings))
                key.SetValue(name, value ? 1 : 0, RegistryValueKind.DWord);
        }
    }
}

