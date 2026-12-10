# 构建、打包与发布

## 前置

- Windows 10 19041+ / Windows 11
- .NET 9 SDK（本机用 `D:\RemoteDesk\.tools\dotnet\dotnet.exe`）
- 本地 NuGet 包目录：`.tools\nuget-packages`
- Visual Studio 2022 Build Tools（WinUI + C++ 主控）
- CMake 3.21+
- 已构建的 `references\crossdesk-headless` x64 Release 树（主控从 `build/.deps/crossdesk/windows/x64/release` 取头文件与静态库；清过 xmake 缓存要重建上游）

## 构建顺序

```powershell
# 1) WinUI 应用（也会编译 C++ 主控）
powershell -ExecutionPolicy Bypass -File .\Build-WinUI.ps1 -Version 0.4.9
#    → artifacts\winui\（必须整个目录保留）

# 2) 本机引擎
powershell -ExecutionPolicy Bypass -File .\Build-Engine.ps1
#    → artifacts\engine\RemoteDeskEngine.exe

# 3) 安装包 / 卸载器 / 便携包
powershell -ExecutionPolicy Bypass -File .\Build-Installer.ps1 -Version 0.4.9
#    → artifacts\release\RemoteDesk-Setup-0.4.9.exe
#      artifacts\release\RemoteDesk-Uninstall-0.4.9.exe
#      artifacts\release\RemoteDesk-0.4.9-portable.zip
#      artifacts\release\update.json
```

`Build-WinUI.ps1 -Version` 决定程序集版本（应用里"当前版本"读的是它），必须与安装包版本一致，
`Publish-Release.ps1` 会做这项校验。

常用参数：`-AppSource`（默认 `artifacts\winui`）、`-CrossDeskSource`（默认 `D:\0_APP\CrossDesk`）、
`-EngineExe`、`-VCRedist`、`-SkipCrossDesk`、`-NoPortable`。

## 安装包

- 单文件 exe，由 `csc`（.NET Framework 自带）编译 `installer\*.cs`，内嵌 `payload.zip` 与卸载器，
  只依赖系统自带的 .NET Framework 4.x，目标机不需要 .NET 9。
- 安装位置默认 `%ProgramFiles%\RemoteDesk`；界面选的是**上层目录**，程序自动创建 `RemoteDesk` 子目录。

### 目录布局

```text
<安装目录>\
├─ app\                        主程序（RemoteDesk.exe + 732 个依赖）
├─ data\                       设置、日志、设备列表、快捷启动项
├─ Engine\                     引擎二进制 + installed-by-remotedesk.txt + logs\engine.log
├─ CrossDesk\                  CrossDesk 内核（服务从这里注册，带归属标记）
├─ RemoteDesk-Uninstall.exe    卸载
├─ RemoteDesk-Update.exe       同一份二进制的更新器（--apply-delta）
└─ installed.json              安装清单：版本、文件列表、逐文件 SHA256、服务
```

### 路径校验（`PathGuard.Validate`）

GUI、`--dir`、`--validate` 走同一份校验，拒绝：盘根；盘根下 `Program`/`Programs`/`Program File(s)`/`Progra`/`Progr`/`Pro`
（与 `C:\Program Files` 前缀冲突，会让未加引号的命令行命中并触发 Windows「文件名警告」）；祖先目录里同样出现这些名字；
`%WINDIR%`/`%USERPROFILE%`/`%ProgramData%`；UNC 路径；已存在的同名文件；路径链上的重解析点。

### 安装流程

1. 校验管理员、磁盘空间、路径；读 `installed.json` 判断全新还是升级；
2. 解包到 `.stage-<guid>`；
3. 停 `<根>\app` 下进程、停**指向本安装**的服务；
4. `app` 原子替换：`.app-<guid>` 拷好 → 旧 `app` 改名 `.previous-<guid>` → 新目录改名 `app`；
5. 服务按需安装：服务不存在→安装；指向本目录→停后替换再启动；**登记的程序已不存在**→接管重装；
   指向别处且文件还在（如外部 `D:\0_APP\CrossDesk`）→ 沿用，不覆盖不记录；
6. 安装 VC++ 运行库（随包时）、写快捷方式、注册表、`installed.json`；
7. 清理 `.app-*`，`.previous-*` 只留最近一份；
8. 任一步失败 → 撤销栈回滚（删服务/目录/注册表/快捷方式），连本次新建的根目录一起清掉。

日志：`%ProgramData%\RemoteDesk\logs\install-*.log`（含每步命令行与退出码）。

### 卸载

1. 定位安装目录：`HKLM\Software\RemoteDesk\InstallDir` → 卸载器自身所在目录（有 `installed.json`）→ 默认位置；也可 `--dir`；
2. 只注销**清单里登记且 `ImagePath` 仍对得上**的服务；
3. 按清单删文件、自底向上删空目录；`Engine`/`CrossDesk` 有归属标记且无服务引用才删；
4. 删 `data\`、两个维护程序、`installed.json`、快捷方式、注册表（HKLM 两处 + 历史 HKCU）；
5. 根目录空则整个删除。旧版无清单时只删 `app`/`crossdesk`/`Engine` 三个子目录，绝不整目录递归删。

卸载器若从安装目录运行，会先把自己复制到 `%TEMP%` 再执行（否则删不掉自己那份）。

## 增量更新

发布时对比上一版 `files.json`，只打包变化/新增文件：

```text
delta-0.4.8-to-0.4.9.zip
├─ delta.json     { from, to, changed{路径:sha256}, removed[], all{路径:sha256} }
└─ payload\       变化的文件，路径与 app\ 内一致
```

`RemoteDesk-Update.exe --apply-delta <zip>`：校验 `from` 与当前版本 → 逐文件校验 SHA256 →
停进程与服务 → 备份被覆盖文件到 `.rollback-*` → 覆盖/删除 → 重写 `installed.json` + 注册表版本 →
重启服务 → 失败整体回滚。实测 0.4.4→0.4.5 仅 4 个文件、0.31 MB、约 2 秒。

应用侧：启动 30 秒后 / 每 6 小时静默检查，有新版就**后台下载**（差量优先），存到
`PendingUpdatePath`，设置页按钮变成「立即更新」；点一下显示变更说明 → 应用 → 退出。
下载支持进度条与断点续传（`.part` + Range）。

## 发布（GitHub Releases）

```powershell
powershell -ExecutionPolicy Bypass -File .\Publish-Release.ps1 -Version 0.4.9 -Notes "改了什么"
# 可选：-Channel dev|beta|stable  -MinSupported 0.4.0  -Draft  -DryRun  -KeepReleases 5
```

一次完成：构建 → `files.json` → 差量包 → `update.json` → 建 Release → 上传 → 淘汰旧 Release（默认留 5 个）。

- 仓库：`pierrotto12138-code/RemoteDesk`（公开）
- 固定更新源：`https://github.com/pierrotto12138-code/RemoteDesk/releases/latest/download/update.json`
- `-DryRun` 只打包不上传；`-Draft` 需要手动 Publish 才成为 latest。
- 本机直连 GitHub 不稳，`git push` 走 `socks5h://127.0.0.1:12450`（仓库级 `http.proxy`）。

### update.json

```json
{
  "schema": 2,
  "version": "0.4.9",
  "channel": "dev",
  "notes": "变更说明",
  "installer": "https://github.com/.../RemoteDesk-Setup-0.4.9.exe",
  "sha256": "安装包 sha256",
  "deltas": [
    { "from": "0.4.8", "url": "https://.../delta-0.4.8-to-0.4.9.zip", "sha256": "...", "size": 312345 }
  ],
  "minSupported": "0.4.0"
}
```

- `channel` 与本地渠道不一致视为无更新；`minSupported` 高于当前版本时提示不可取消。
- 差量包必须与当前版本精确匹配，否则客户端回退全量。

## 命令行

```powershell
RemoteDesk-Setup-0.4.9.exe                                   # 图形界面
RemoteDesk-Setup-0.4.9.exe --quiet --dir "D:\Apps\RemoteDesk" # 静默安装（--no-services 不装服务）
RemoteDesk-Setup-0.4.9.exe --uninstall --quiet                # 静默卸载
RemoteDesk-Setup-0.4.9.exe --validate "C:\Program"            # 只校验路径，退出码 0/1
RemoteDesk-Update.exe --apply-delta "C:\...\delta.zip"        # 应用差量包
```

## 引擎部署

`artifacts\engine\RemoteDeskEngine.exe` 复制到 `bin\` 或安装目录 `Engine\`，停 `RemoteDeskEngine` 服务后替换再重启：

```powershell
Restart-Service RemoteDeskEngine
```

## CrossDesk 宿主桥接

密码修改需要带 `RemoteDeskHost` 管道的宿主版本：

```powershell
# 在 references\crossdesk-headless 下
xmake f -y --CROSSDESK_VERSION=v1.7.8-1-20261201 --CROSSDESK_BUILD_DESKTOP=y --CROSSDESK_BUILD_CLI=n --USE_CUDA=n -m release
xmake b crossdesk
```

安装替换前备份 `D:\0_APP\CrossDesk\CrossDesk.exe`，替换后 `Restart-Service CrossDeskService`。
回滚：停服务 → 用备份覆盖 → 启动服务 → 确认托盘/状态恢复。

## 目录

- 构建脚本：仓库根（`Build-WinUI.ps1` / `Build-Engine.ps1` / `Build-Installer.ps1` / `Publish-Release.ps1`）
- 安装器源码：`installer\`
- 运行产物：`artifacts\winui`、`artifacts\release`、`bin`
- 上游源码：`references\crossdesk-headless`（不参与常规构建）