using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace RemoteDesk.WinUI
{
    internal sealed class QuickLaunchItem
    {
        public string Name { get; set; } = "";
        public string Target { get; set; } = "";
    }

    internal static class QuickLaunchStore
    {
        private static string FilePath => Path.Combine(
            AppPaths.DataRoot, "quicklaunch.json");

        public static List<QuickLaunchItem> Load()
        {
            try
            {
                if (!File.Exists(FilePath))
                    return new List<QuickLaunchItem>();
                return JsonSerializer.Deserialize<List<QuickLaunchItem>>(File.ReadAllText(FilePath))
                    ?? new List<QuickLaunchItem>();
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                                          error is JsonException)
            {
                RemoteDesk.Log.Exception(error, "读取快捷启动");
                return new List<QuickLaunchItem>();
            }
        }

        public static void Save(List<QuickLaunchItem> items)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(items));
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                                          error is JsonException)
            {
                RemoteDesk.Log.Exception(error, "保存快捷启动");
            }
        }
    }
}
