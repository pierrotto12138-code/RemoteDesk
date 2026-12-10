using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Principal;
using Microsoft.Win32;

namespace RemoteDesk.Setup
{
    internal static class Paths2
    {
        internal static string App(string root) { return Path.Combine(root, "app"); }
        internal static string Engine(string root) { return Path.Combine(root, "Engine"); }
        internal static string CrossDesk(string root) { return Path.Combine(root, "CrossDesk"); }
        internal static string Manifest(string root) { return Path.Combine(root, Product.ManifestFileName); }
        internal static string Uninstaller(string root) { return Path.Combine(root, Product.UninstallerFileName); }
        internal static string Updater(string root) { return Path.Combine(root, Product.UpdaterFileName); }
    }

    internal sealed class SetupEngine
    {
        private const string EngineService = "RemoteDeskEngine";
        private const string CrossDeskService = "CrossDeskService";

        private readonly Log log;
        private readonly List<Action> undo = new List<Action>();

        internal SetupEngine(Log log)
        {
            this.log = log;
        }

        // ───────────────────────────── 安装 ─────────────────────────────

        internal void Install(string requestedRoot, bool installServices)
        {
            EnsureElevated();

            string root = PathGuard.Normalize(requestedRoot);
            PathGuard.Validate(root);                       // ← 唯一防线，任何入口都必须过

            string appDir = Paths2.App(root);
            log.Write("安装位置：" + root);
            log.Write("应用版本：" + Product.Version);

            InstalledManifest previous = InstalledManifest.Load(Paths2.Manifest(root));
            bool upgrade = previous != null;
            log.Write(upgrade ? "检测到既有安装（" + previous.Version + "），按升级处理。" : "全新安装。");

            CheckFreeSpace(root);
            bool rootExisted = Directory.Exists(root);
            Directory.CreateDirectory(root);
            if (!rootExisted)
            {
                undo.Add(delegate
                {
                    try
                    {
                        if (Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any())
                            Directory.Delete(root);
                    }
                    catch (Exception) { }
                });
            }
            PathGuard.AssertPlain(root);
            EnsureDataDirectory(root);

            string legacyData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteDesk");
            if (Directory.Exists(legacyData))
                log.Write("提示：发现旧版数据目录 " + legacyData + "（当前版本已改用安装目录下的 data，可手动删除）。");

            string stage = Path.Combine(root, ".stage-" + Guid.NewGuid().ToString("N"));
            try
            {
                log.Write("解压安装数据…");
                ExtractPayload(stage);
                string stagedApp = Path.Combine(stage, "app");
                string stagedCross = Path.Combine(stage, "crossdesk");
                if (!Directory.Exists(stagedApp)) throw new IOException("安装包缺少 app 目录。");
                RequireFile(Path.Combine(stagedApp, "RemoteDesk.exe"), "主程序");

                StopProcessesUnder(appDir);
                StopServiceIfOurs(EngineService, Path.Combine(Paths2.Engine(root), "RemoteDeskEngine.exe"), installServices);
                StopServiceIfOurs(CrossDeskService, Path.Combine(Paths2.CrossDesk(root), "crossdesk_service.exe"), installServices);

                log.Write("部署主程序…");
                Dictionary<string, string> fileHashes = DeployApp(stagedApp, root);

                log.Write("安装 VC++ 运行库（如随包分发）…");
                EnsureVcRuntime(stage);

                List<InstalledService> owned = new List<InstalledService>();
                if (installServices)
                {
                    InstalledService engine = EnsureEngineService(root, stagedApp);
                    if (engine != null) owned.Add(engine);
                    InstalledService cross = EnsureCrossDeskService(root, stagedCross);
                    if (cross != null) owned.Add(cross);
                }
                else
                {
                    log.Write("已跳过后台服务。");
                }

                InstallUninstaller(root);
                WriteShortcuts(root, appDir);
                WriteRegistry(root, appDir);
                WriteManifest(root, appDir, fileHashes, owned);

                Prune(root);
                log.Write("安装完成：" + root);
            }
            catch (Exception)
            {
                TryDeleteDirectory(stage);   // 先清掉暂存，回滚才能把根目录彻底收干净
                Rollback();
                throw;
            }
            finally
            {
                TryDeleteDirectory(stage);
                RemoveStale(root);
            }
        }

        /// <summary>
        /// 应用自己的数据（设置、日志、设备列表）全部落在 &lt;安装目录&gt;\data。
        /// 装到 Program Files 时普通用户没有写权限，这里单独给 Users 组开 Modify 权限
        /// （只给 data 这一个子目录，二进制目录保持只读）。
        /// </summary>
        private void EnsureDataDirectory(string root)
        {
            string data = Path.Combine(root, "data");
            Directory.CreateDirectory(data);
            undo.Add(delegate
            {
                try { if (Directory.Exists(data) && !Directory.EnumerateFileSystemEntries(data).Any()) Directory.Delete(data); }
                catch (Exception) { }
            });

            string icacls = Path.Combine(Environment.SystemDirectory, "icacls.exe");
            if (!File.Exists(icacls)) { log.Write("警告：找不到 icacls，data 目录可能无法写入。"); return; }
            ToolResult result = Tools.Run(icacls, "\"" + data + "\" /grant *S-1-5-32-545:(OI)(CI)M /T /Q", 120, log);
            if (result.ExitCode != 0) log.Write("警告：设置 data 目录权限失败（" + result.ExitCode + "）。");
        }

        private void EnsureElevated()
        {
            WindowsPrincipal principal = new WindowsPrincipal(WindowsIdentity.GetCurrent());
            if (!principal.IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("需要管理员权限，请从安装包重新启动并同意 UAC 提示。");
        }

        private void CheckFreeSpace(string root)
        {
            long needed = 0;
            using (Stream payload = OpenResource("payload.zip"))
            {
                if (payload == null) throw new IOException("安装包缺少 payload.zip，请使用完整安装包。");
                needed = payload.Length;
            }
            string driveRoot = Path.GetPathRoot(root);
            if (string.IsNullOrEmpty(driveRoot)) return;
            DriveInfo drive = new DriveInfo(driveRoot);
            long required = (long)(needed * 2.4);
            if (drive.AvailableFreeSpace < required)
                throw new IOException(string.Format(CultureInfo.CurrentCulture,
                    "磁盘空间不足：{0} 需要约 {1} MB，当前可用 {2} MB。",
                    driveRoot, required / 1024 / 1024, drive.AvailableFreeSpace / 1024 / 1024));
        }

        private static Stream OpenResource(string name)
        {
            return Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        }

        private void ExtractPayload(string stage)
        {
            Directory.CreateDirectory(stage);
            // .NET Framework 的 ZipFile 只有 (string, string) 重载，先把内嵌资源落盘
            string archive = Path.Combine(Path.GetTempPath(), "RemoteDesk-payload-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                using (Stream payload = OpenResource("payload.zip"))
                {
                    if (payload == null) throw new IOException("安装包缺少 payload.zip，请使用完整安装包。");
                    using (FileStream output = File.Create(archive))
                        payload.CopyTo(output);
                }
                ZipFile.ExtractToDirectory(archive, stage);
            }
            finally
            {
                TryDeleteFile(archive);
            }
        }

        private void EnsureVcRuntime(string stage)
        {
            string redist = Path.Combine(stage, "vc_redist.x64.exe");
            if (!File.Exists(redist)) { log.Write("未随包分发 VC++ 运行库，跳过。"); return; }
            Tools.Run(redist, "/install /quiet /norestart", 600, log);
        }

        private Dictionary<string, string> DeployApp(string stagedApp, string root)
        {
            string appDir = Paths2.App(root);
            string fresh = Path.Combine(root, ".app-" + Guid.NewGuid().ToString("N"));
            CopyTree(stagedApp, fresh);
            Dictionary<string, string> hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.GetFiles(fresh, "*", SearchOption.AllDirectories))
            {
                string relative = PathGuard.RelativePath(fresh, file);
                hashes[relative] = Hashing.File(file);
            }

            if (Directory.Exists(appDir))
            {
                string retired = Path.Combine(root, ".previous-" + Guid.NewGuid().ToString("N"));
                Directory.Move(appDir, retired);
                undo.Add(delegate
                {
                    if (Directory.Exists(appDir)) TryDeleteDirectory(appDir);
                    if (Directory.Exists(retired)) Directory.Move(retired, appDir);
                });
                log.Write("上一版已保存为 " + Path.GetFileName(retired));
            }
            Directory.Move(fresh, appDir);
            undo.Add(delegate { TryDeleteDirectory(appDir); });
            return hashes;
        }

        private InstalledService EnsureEngineService(string root, string stagedApp)
        {
            string directory = Paths2.Engine(root);
            string image = Path.Combine(directory, "RemoteDeskEngine.exe");

            if (ServiceControl.Exists(EngineService) && !ServiceControl.PointsTo(EngineService, image))
            {
                // 只有“登记的程序已经不在了”才接管；指向别处且文件还在 → 那是别人装的服务，不碰
                if (!ServiceControl.IsOrphaned(EngineService))
                {
                    log.Write("已存在外部 " + EngineService + " 服务（" + ServiceControl.ImagePath(EngineService) + "），保持原样。");
                    return null;
                }
                log.Write("发现失效的 " + EngineService + " 服务（" + (ServiceControl.ImageExecutable(EngineService) ?? "无路径") + "），接管重装。");
                ServiceControl.Stop(EngineService, log);
                ServiceControl.Delete(EngineService, log);
            }
            else if (ServiceControl.Exists(EngineService))
            {
                ServiceControl.Stop(EngineService, log); // 升级：先停再换文件
            }

            Directory.CreateDirectory(directory);
            string source = Path.Combine(stagedApp, "RemoteDeskEngine.exe");
            RequireFile(source, "RemoteDeskEngine.exe");
            File.Copy(source, image, true);
            undo.Add(delegate { TryDeleteDirectory(directory); });

            if (!ServiceControl.Exists(EngineService))
            {
                Tools.RunChecked(image, "--install", 120, log, 0);
                if (!ServiceControl.Exists(EngineService)) throw new IOException("引擎服务注册失败。");
                undo.Add(delegate { ServiceControl.Delete(EngineService, null); });
            }
            Tools.Run(image, "--start", 90, log);
            ServiceControl.WaitRunning(EngineService, 30);
            File.WriteAllText(Path.Combine(directory, Product.MarkerFileName), Product.MarkerText);
            log.Write("引擎服务就绪。");
            return new InstalledService { Name = EngineService, Image = image };
        }

        private InstalledService EnsureCrossDeskService(string root, string stagedCross)
        {
            string directory = Paths2.CrossDesk(root);
            string image = Path.Combine(directory, "crossdesk_service.exe");
            if (ServiceControl.Exists(CrossDeskService) && !ServiceControl.PointsTo(CrossDeskService, image))
            {
                if (!ServiceControl.IsOrphaned(CrossDeskService))
                {
                    log.Write("已存在外部 " + CrossDeskService + " 服务（" + ServiceControl.ImagePath(CrossDeskService) + "），沿用它，不再安装 CrossDesk。");
                    return null;
                }
                log.Write("发现失效的 " + CrossDeskService + " 服务（" + (ServiceControl.ImageExecutable(CrossDeskService) ?? "无路径") + "），接管重装。");
                ServiceControl.Stop(CrossDeskService, log);
                ServiceControl.Delete(CrossDeskService, log);
            }
            else if (ServiceControl.Exists(CrossDeskService))
            {
                ServiceControl.Stop(CrossDeskService, log);
            }
            if (!Directory.Exists(stagedCross)) { log.Write("安装包未包含 CrossDesk，跳过。"); return null; }

            if (Directory.Exists(directory))
            {
                string retired = directory + ".old-" + Guid.NewGuid().ToString("N");
                Directory.Move(directory, retired);
                undo.Add(delegate { if (Directory.Exists(retired) && !Directory.Exists(directory)) Directory.Move(retired, directory); });
                TryDeleteDirectory(retired);
            }
            Directory.Move(stagedCross, directory);
            undo.Add(delegate { TryDeleteDirectory(directory); });

            RequireFile(image, "crossdesk_service.exe");
            if (!ServiceControl.Exists(CrossDeskService))
            {
                Tools.RunChecked(image, "--install", 120, log, 0);
                if (!ServiceControl.Exists(CrossDeskService)) throw new IOException("CrossDesk 服务注册失败。");
                undo.Add(delegate { ServiceControl.Delete(CrossDeskService, null); });
            }
            Tools.Run(image, "--start", 90, log);
            ServiceControl.WaitRunning(CrossDeskService, 30);
            File.WriteAllText(Path.Combine(directory, Product.MarkerFileName), Product.MarkerText);

            string host = Path.Combine(directory, "CrossDesk.exe");
            if (File.Exists(host)) Tools.Run(host, "--unattended-enable", 90, log);
            log.Write("CrossDesk 服务就绪。");
            return new InstalledService { Name = CrossDeskService, Image = image };
        }

        private void InstallUninstaller(string root)
        {
            byte[] bytes;
            using (Stream resource = OpenResource("uninstaller.exe"))
            {
                if (resource == null) { log.Write("警告：安装包未包含维护程序，卸载与增量更新功能不可用。"); return; }
                using (MemoryStream buffer = new MemoryStream())
                {
                    resource.CopyTo(buffer);
                    bytes = buffer.ToArray();
                }
            }
            File.WriteAllBytes(Paths2.Uninstaller(root), bytes);
            File.WriteAllBytes(Paths2.Updater(root), bytes);
            undo.Add(delegate { TryDeleteFile(Paths2.Uninstaller(root)); TryDeleteFile(Paths2.Updater(root)); });
            log.Write("卸载/更新程序已就位。");
        }

        private void WriteShortcuts(string root, string appDir)
        {
            string exe = Path.Combine(appDir, "RemoteDesk.exe");
            if (!File.Exists(exe)) return;
            string startMenu = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            foreach (string folder in new[] { startMenu, desktop })
            {
                try
                {
                    string link = Path.Combine(folder, Product.Name + ".lnk");
                    Shortcut.Create(link, exe, appDir, "统一启动器");
                    undo.Add(delegate { TryDeleteFile(link); });
                }
                catch (Exception error) { log.Write("创建快捷方式失败（" + folder + "）：" + error.Message); }
            }
        }

        private void WriteRegistry(string root, string appDir)
        {
            using (RegistryKey key = Registry.LocalMachine.CreateSubKey(@"Software\RemoteDesk"))
            {
                key.SetValue("InstallDir", root);
                key.SetValue("Version", Product.Version);
            }
            undo.Add(delegate
            {
                try { Registry.LocalMachine.DeleteSubKeyTree(@"Software\RemoteDesk", false); } catch (Exception) { }
            });

            string uninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\RemoteDesk";
            string uninstaller = Paths2.Uninstaller(root);
            long sizeKb = 0;
            try
            {
                sizeKb = Directory.GetFiles(appDir, "*", SearchOption.AllDirectories)
                    .Sum(f => new FileInfo(f).Length) / 1024;
            }
            catch (Exception) { }

            using (RegistryKey key = Registry.LocalMachine.CreateSubKey(uninstallKey))
            {
                key.SetValue("DisplayName", Product.Name);
                key.SetValue("DisplayVersion", Product.Version);
                key.SetValue("Publisher", Product.Name);
                key.SetValue("InstallLocation", root);
                key.SetValue("DisplayIcon", Path.Combine(appDir, "RemoteDesk.exe"));
                key.SetValue("UninstallString", "\"" + uninstaller + "\" --uninstall");
                key.SetValue("QuietUninstallString", "\"" + uninstaller + "\" --uninstall --quiet");
                key.SetValue("EstimatedSize", (int)Math.Min(sizeKb, int.MaxValue), RegistryValueKind.DWord);
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
            undo.Add(delegate
            {
                try { Registry.LocalMachine.DeleteSubKeyTree(uninstallKey, false); } catch (Exception) { }
            });

            // 历史版本只写过 HKCU，清掉避免控制面板出现两条记录
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(
                    @"Software\Microsoft\Windows\CurrentVersion\Uninstall\RemoteDesk", false);
            }
            catch (Exception) { }
        }

        private void WriteManifest(string root, string appDir, Dictionary<string, string> hashes, List<InstalledService> services)
        {
            string[] files = hashes.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray();
            InstalledManifest manifest = new InstalledManifest
            {
                Schema = Product.ManifestSchema,
                ProductName = Product.Name,
                Version = Product.Version,
                Root = root,
                AppDir = appDir,
                Files = files,
                FileHashes = hashes,
                Services = services.ToArray(),
                InstalledAt = DateTime.Now.ToString("o", CultureInfo.InvariantCulture),
            };
            string path = Paths2.Manifest(root);
            string temporary = path + ".tmp";
            manifest.Save(temporary);
            if (File.Exists(path)) File.Delete(path);
            File.Move(temporary, path);
        }

        /// <summary>只保留最近一份 .previous-*，并清掉中断留下的 .app-*。</summary>
        private void Prune(string root)
        {
            try
            {
                foreach (string stale in Directory.GetDirectories(root, ".app-*"))
                    TryDeleteDirectory(stale);

                string[] previous = Directory.GetDirectories(root, ".previous-*")
                    .OrderByDescending(Directory.GetLastWriteTimeUtc)
                    .ToArray();
                foreach (string stale in previous.Skip(1))
                {
                    TryDeleteDirectory(stale);
                    log.Write("已清理旧版本备份：" + Path.GetFileName(stale));
                }
            }
            catch (Exception error)
            {
                log.Write("清理暂存失败（忽略）：" + error.Message);
            }
        }

        private void RemoveStale(string root)
        {
            try
            {
                foreach (string stale in Directory.GetDirectories(root, ".stage-*"))
                    TryDeleteDirectory(stale);
            }
            catch (Exception) { }
        }

        private void StopServiceIfOurs(string name, string image, bool announce)
        {
            if (!ServiceControl.Exists(name)) return;
            if (!ServiceControl.PointsTo(name, image))
            {
                if (announce) log.Write("服务 " + name + " 不属于本安装，保持原样。");
                return;
            }
            log.Write("停止服务 " + name + "…");
            ServiceControl.Stop(name, log);
        }

        private void StopProcessesUnder(string directory)
        {
            if (!Directory.Exists(directory)) return;
            string prefix = PathGuard.TrimEnd(directory) + "\\";
            foreach (Process process in Process.GetProcesses())
            {
                try
                {
                    string path = process.MainModule == null ? null : process.MainModule.FileName;
                    if (path == null || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    log.Write("结束占用进程：" + process.ProcessName + " (" + process.Id.ToString(CultureInfo.InvariantCulture) + ")");
                    process.Kill();
                    process.WaitForExit(5000);
                }
                catch (Exception) { }
                finally { try { process.Dispose(); } catch (Exception) { } }
            }
        }

        private void Rollback()
        {
            if (undo.Count == 0) return;
            log.Write("安装失败，开始回滚…");
            for (int i = undo.Count - 1; i >= 0; i--)
            {
                try { undo[i](); }
                catch (Exception error) { log.Write("回滚步骤失败（忽略）：" + error.Message); }
            }
            undo.Clear();
            log.Write("回滚完成。");
        }

        // ───────────────────────────── 卸载 ─────────────────────────────

        internal void Uninstall(bool removeData, string overrideRoot)
        {
            EnsureElevated();

            InstalledManifest manifest = null;
            string root = string.IsNullOrEmpty(overrideRoot) ? ResolveInstalledRoot() : PathGuard.Normalize(overrideRoot);
            PathGuard.Validate(root);
            string manifestPath = Paths2.Manifest(root);
            if (File.Exists(manifestPath)) manifest = InstalledManifest.Load(manifestPath);
            if (manifest != null) root = PathGuard.Normalize(manifest.Root);

            log.Write("安装位置：" + root);
            if (manifest == null) log.Write("警告：缺少安装清单，按旧版布局尽力清理。");

            string appDir = manifest != null ? PathGuard.Normalize(manifest.AppDir) : Paths2.App(root);
            if (!appDir.StartsWith(PathGuard.TrimEnd(root) + "\\", StringComparison.OrdinalIgnoreCase))
                throw new IOException("安装清单中的 app 目录不在安装位置内，已停止卸载。");

            StopProcessesUnder(appDir);

            if (manifest != null && manifest.Services != null)
            {
                foreach (InstalledService service in manifest.Services)
                {
                    if (service == null || string.IsNullOrEmpty(service.Name)) continue;
                    if (!ServiceControl.Exists(service.Name)) continue;
                    if (!ServiceControl.PointsTo(service.Name, service.Image))
                    {
                        log.Write("服务 " + service.Name + " 指向别处，跳过（不删除别人的服务）。");
                        continue;
                    }
                    log.Write("注销服务 " + service.Name + "…");
                    ServiceControl.Stop(service.Name, log);
                    ServiceControl.Delete(service.Name, log);
                }
            }

            if (manifest != null && manifest.Files != null)
            {
                foreach (string relative in manifest.Files)
                {
                    string file = PathGuard.CombineInside(appDir, relative);
                    if (File.Exists(file)) File.Delete(file);
                }
                DeleteEmptyDirectories(appDir, true);
            }
            else
            {
                // 旧版布局兜底：只删我们自己的三个子目录
                TryDeleteDirectory(Paths2.App(root));
                TryDeleteDirectory(Paths2.CrossDesk(root));
                TryDeleteDirectory(Paths2.Engine(root));
            }

            RemoveOwnedDirectory(Paths2.Engine(root), "RemoteDeskEngine.exe");
            RemoveOwnedDirectory(Paths2.CrossDesk(root), "crossdesk_service.exe");

            TryDeleteFile(Paths2.Uninstaller(root));
            TryDeleteFile(Paths2.Updater(root));
            TryDeleteFile(Paths2.Manifest(root));
            TryDeleteDirectory(Path.Combine(root, "data"));
            // 旧版引擎把日志写在 ProgramData，顺手清掉
            TryDeleteDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RemoteDeskEngine"));
            RemoveShortcuts();
            RemoveRegistry();
            RemoveBackups(root);

            if (Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any())
                TryDeleteDirectory(root);

            if (removeData) TryDeleteDirectory(Product.DataRoot);

            log.Write("卸载完成。");
        }

        private string ResolveInstalledRoot()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"Software\RemoteDesk"))
                {
                    if (key != null)
                    {
                        object value = key.GetValue("InstallDir");
                        if (value != null && !string.IsNullOrWhiteSpace(value.ToString()))
                        {
                            string recorded = PathGuard.Normalize(value.ToString());
                            PathGuard.Validate(recorded);
                            return recorded;
                        }
                    }
                }
            }
            catch (IOException) { throw; }
            catch (Exception) { }

            // 注册表被清掉了也别慌：卸载程序自己就躺在安装目录里，以自身位置为准
            string selfDirectory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            if (!string.IsNullOrEmpty(selfDirectory) && File.Exists(Path.Combine(selfDirectory, Product.ManifestFileName)))
                return PathGuard.Normalize(selfDirectory);

            string fallback = Product.DefaultRoot;
            if (File.Exists(Paths2.Manifest(fallback))) return fallback;
            throw new IOException("找不到 RemoteDesk 的安装记录。可以用 --dir 指定安装位置后再卸载。");
        }

        private void RemoveOwnedDirectory(string directory, string binary)
        {
            if (!Directory.Exists(directory)) return;
            string marker = Path.Combine(directory, Product.MarkerFileName);
            if (!File.Exists(marker)) { log.Write("目录 " + directory + " 无归属标记，保留。"); return; }

            // 只要服务还登记着，就不动它的地盘：删了目录会留下指向空气的服务
            foreach (string name in new[] { EngineService, CrossDeskService })
            {
                if (!ServiceControl.Exists(name)) continue;
                if (ServiceControl.PointsTo(name, Path.Combine(directory, binary)))
                {
                    log.Write("服务 " + name + " 仍指向 " + directory + "，保留该目录。");
                    return;
                }
            }
            if (ServiceControl.Exists(EngineService) || ServiceControl.Exists(CrossDeskService))
            {
                if (ServiceControl.ImagePath(EngineService) != null &&
                    ServiceControl.ImagePath(EngineService).IndexOf(directory, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    log.Write("检测到 " + EngineService + " 仍引用 " + directory + "，保留该目录。");
                    return;
                }
            }

            TryDeleteDirectory(directory);
            log.Write("已删除 " + directory);
        }

        private void RemoveShortcuts()
        {
            foreach (string folder in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                         Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                         Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                     })
            {
                string link = Path.Combine(folder, Product.Name + ".lnk");
                TryDeleteFile(link);
            }
        }

        private void RemoveRegistry()
        {
            foreach (string key in new[]
                     {
                         @"Software\Microsoft\Windows\CurrentVersion\Uninstall\RemoteDesk",
                         @"Software\RemoteDesk",
                     })
            {
                try { Registry.LocalMachine.DeleteSubKeyTree(key, false); }
                catch (Exception error) { log.Write("清理注册表失败 " + key + "：" + error.Message); }
            }
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(
                    @"Software\Microsoft\Windows\CurrentVersion\Uninstall\RemoteDesk", false);
            }
            catch (Exception) { }
        }

        private void RemoveBackups(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (string pattern in new[] { ".previous-*", ".stage-*", ".app-*" })
            {
                try
                {
                    foreach (string stale in Directory.GetDirectories(root, pattern))
                        TryDeleteDirectory(stale);
                }
                catch (Exception) { }
            }
        }

        // ───────────────────────────── 增量更新 ─────────────────────────────

        /// <summary>应用差量包：只替换变化的文件，失败则整体回滚。</summary>
        internal void ApplyDelta(string archivePath)
        {
            EnsureElevated();
            if (!File.Exists(archivePath)) throw new IOException("找不到更新包：" + archivePath);

            string root = ResolveInstalledRoot();
            PathGuard.Validate(root);
            InstalledManifest manifest = InstalledManifest.Load(Paths2.Manifest(root));
            if (manifest == null) throw new IOException("缺少安装清单，无法增量更新，请改用完整安装包。");

            string appDir = PathGuard.Normalize(manifest.AppDir);
            string work = Path.Combine(root, ".delta-" + Guid.NewGuid().ToString("N"));
            string rollback = Path.Combine(root, ".rollback-" + Guid.NewGuid().ToString("N"));
            DeltaManifest delta = null;
            bool applied = false;

            log.Write("增量更新开始：当前 " + (manifest.Version ?? "?") + "，目录 " + root);
            try
            {
                Directory.CreateDirectory(work);
                ZipFile.ExtractToDirectory(archivePath, work);
                delta = DeltaManifest.Load(Path.Combine(work, "delta.json"));
                if (!string.IsNullOrEmpty(manifest.Version) && !string.Equals(manifest.Version, delta.From, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("更新包针对 " + delta.From + "，当前安装是 " + manifest.Version + "，请改用完整安装包。");

                log.Write("目标版本 " + delta.To + "：变更 " + delta.Changed.Count + " 个文件，删除 " + delta.Removed.Length + " 个");
                string payloadRoot = Path.Combine(work, "payload");
                foreach (KeyValuePair<string, string> pair in delta.Changed)
                {
                    string source = PathGuard.CombineInside(payloadRoot, pair.Key);
                    if (!File.Exists(source)) throw new IOException("更新包缺少文件：" + pair.Key);
                    if (!string.Equals(Hashing.File(source), pair.Value, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("更新包文件校验失败：" + pair.Key);
                }

                StopProcessesUnder(appDir);
                List<InstalledService> services = manifest.Services == null
                    ? new List<InstalledService>()
                    : manifest.Services.Where(s => s != null).ToList();
                foreach (InstalledService service in services)
                {
                    if (ServiceControl.Exists(service.Name) && ServiceControl.PointsTo(service.Name, service.Image))
                        ServiceControl.Stop(service.Name, log);
                }

                Directory.CreateDirectory(rollback);
                foreach (KeyValuePair<string, string> pair in delta.Changed)
                {
                    string target = PathGuard.CombineInside(appDir, pair.Key);
                    if (File.Exists(target))
                    {
                        string backup = PathGuard.CombineInside(rollback, pair.Key);
                        string backupDir = Path.GetDirectoryName(backup);
                        if (!string.IsNullOrEmpty(backupDir)) Directory.CreateDirectory(backupDir);
                        File.Copy(target, backup, true);
                    }
                    string folder = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
                    File.Copy(PathGuard.CombineInside(payloadRoot, pair.Key), target, true);
                }
                foreach (string relative in delta.Removed) TryDeleteFile(PathGuard.CombineInside(appDir, relative));

                manifest.Schema = Product.ManifestSchema;
                manifest.Version = delta.To;
                manifest.FileHashes = delta.All;
                manifest.Files = delta.All.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray();
                manifest.InstalledAt = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
                string manifestPath = Paths2.Manifest(root);
                string temporary = manifestPath + ".tmp";
                manifest.Save(temporary);
                if (File.Exists(manifestPath)) File.Delete(manifestPath);
                File.Move(temporary, manifestPath);

                WriteVersionRegistry(delta.To);

                foreach (InstalledService service in services)
                {
                    if (!ServiceControl.Exists(service.Name)) continue;
                    if (!ServiceControl.PointsTo(service.Name, service.Image)) continue;
                    Tools.Run(Tools.ScExe, "start \"" + service.Name + "\"", 90, log);
                    ServiceControl.WaitRunning(service.Name, 30);
                }

                applied = true;
                log.Write("增量更新完成，当前版本 " + delta.To + "。");
            }
            catch (Exception)
            {
                if (!applied) RestoreRollback(appDir, rollback, delta);
                throw;
            }
            finally
            {
                TryDeleteDirectory(work);
                if (applied) TryDeleteDirectory(rollback);
                else if (Directory.Exists(rollback)) log.Write("回滚副本保留在 " + rollback);
            }
        }

        private void RestoreRollback(string appDir, string rollback, DeltaManifest delta)
        {
            if (!Directory.Exists(rollback)) { log.Write("没有可回滚的内容。"); return; }
            log.Write("开始回滚…");
            foreach (string file in Directory.GetFiles(rollback, "*", SearchOption.AllDirectories))
            {
                string relative = PathGuard.RelativePath(rollback, file);
                string target = PathGuard.CombineInside(appDir, relative);
                string folder = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
                File.Copy(file, target, true);
            }
            if (delta != null)
            {
                foreach (string relative in delta.Changed.Keys)
                {
                    string target = PathGuard.CombineInside(appDir, relative);
                    string backup = PathGuard.CombineInside(rollback, relative);
                    if (!File.Exists(backup) && File.Exists(target)) TryDeleteFile(target);
                }
            }
            log.Write("回滚完成。");
        }

        private void WriteVersionRegistry(string version)
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.CreateSubKey(@"Software\RemoteDesk"))
                    key.SetValue("Version", version);
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Uninstall\RemoteDesk", true))
                {
                    if (key != null) key.SetValue("DisplayVersion", version);
                }
            }
            catch (Exception error)
            {
                log.Write("更新注册表版本号失败（忽略）：" + error.Message);
            }
        }

        // ───────────────────────────── 工具 ─────────────────────────────

        private static void RequireFile(string path, string description)
        {
            if (!File.Exists(path)) throw new IOException("安装包缺少 " + description + "：" + path);
        }

        private static void CopyTree(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (string directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destination, PathGuard.RelativePath(source, directory)));
            foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                string target = Path.Combine(destination, PathGuard.RelativePath(source, file));
                string folder = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
                File.Copy(file, target, true);
            }
        }

        private static void DeleteEmptyDirectories(string directory, bool deleteSelf)
        {
            if (!Directory.Exists(directory)) return;
            foreach (string child in Directory.GetDirectories(directory))
                DeleteEmptyDirectories(child, true);
            if (Directory.EnumerateFileSystemEntries(directory).Any()) return;
            if (!deleteSelf) return;
            try { Directory.Delete(directory); } catch (Exception) { }
        }

        private static void TryDeleteFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
        }

        private static void TryDeleteDirectory(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch (Exception) { }
        }
    }

    internal static class Shortcut
    {
        internal static void Create(string linkPath, string targetPath, string workingDirectory, string description)
        {
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) throw new InvalidOperationException("无法创建快捷方式（WScript.Shell 不可用）。");
            object shell = Activator.CreateInstance(shellType);
            object shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { linkPath });
            Type type = shortcut.GetType();
            type.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath });
            type.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workingDirectory });
            type.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { description });
            type.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath + ",0" });
            type.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
        }
    }
}