# 构建与部署

## 前置

- Windows 10 19041+ / Windows 11
- .NET 9 SDK（本机可用 `D:\RemoteDesk\.tools\dotnet\dotnet.exe`）
- 本地 NuGet 包目录：`D:\RemoteDesk\.tools\nuget-packages`
- Visual Studio Build Tools（生成 WinUI 与 C++ 宿主需要）
- 同进程主控还需要 CMake 3.21+、VS 2022 x64 C++ 工具链，以及本机已构建的 `references\crossdesk-headless` x64 Release 桌面源码树。主控 CMake 从该构建的 `build/.deps/crossdesk/windows/x64/release` 读取头文件目录、包目录及链接库，以匹配 MiniRTC/Wire 静态库的版本和 CRT。移动或清空 xmake 缓存后须先在当前机器重新构建上游。

## WinUI 应用

```powershell
powershell -ExecutionPolicy Bypass -File .\Build-WinUI.ps1
```

首次或包缺失时先还原：

```powershell
& .\.tools\dotnet\dotnet.exe restore `
  .\src\RemoteDesk.WinUI\RemoteDesk.WinUI.csproj `
  --configfile .\src\RemoteDesk.WinUI\NuGet.Config `
  --packages .\.tools\nuget-packages
```

产物：`artifacts\winui\RemoteDesk.exe`（必须保留整个目录）。

当前 `artifacts\winui` 已包含 `RemoteDeskController.dll`，提供出站会话、视频解码及输入。测试新版前从托盘退出正在运行的旧版，以免单实例机制唤回旧窗口。应用源码构建不需要部署或重启被控服务。

## 安装包与更新
`Build-Installer.ps1` 会生成：
```text
artifacts\release\RemoteDesk-Setup-0.4.0.exe      单文件安装包（内嵌 payload）
artifacts\release\RemoteDesk-Uninstall-0.4.0.exe  独立卸载程序（安装时也会放进安装目录）
artifacts\release\RemoteDesk-0.4.0-portable.zip   便携包
artifacts\release\update.json                     更新清单
```

```powershell
powershell -ExecutionPolicy Bypass -File .\Build-Installer.ps1 -Version 0.4.1
```

常用参数：`-AppSource`（默认 `artifacts\winui`）、`-CrossDeskSource`（默认 `D:\0_APP\CrossDesk`）、
`-EngineExe`（默认 `artifacts\engine\RemoteDeskEngine.exe`）、`-VCRedist`、`-SkipCrossDesk`、`-NoPortable`。

安装程序由 `csc`（.NET Framework 自带）编译，源码在 `installer\`，只依赖系统自带的 .NET Framework 4.x，
不需要目标机预装 .NET 9。安装逻辑、路径校验、回滚、卸载语义见 [INSTALLER.md](INSTALLER.md)。

更新源可以是 HTTP URL，也可以是本地/共享路径的 `update.json`：
```json
{
  "version": "0.4.1",
  "installer": "RemoteDesk-Setup-0.4.1.exe",
  "sha256": "安装包 SHA256",
  "notes": "更新说明"
}
```
应用内「设置 → 常规 → 软件更新」填写清单地址后检查。
## RemoteDeskEngine

```powershell
powershell -ExecutionPolicy Bypass -File .\Build-Engine.ps1
```

产物默认写到 `artifacts\engine\RemoteDeskEngine.exe`。部署时复制到 `bin\RemoteDeskEngine.exe`，停止 `RemoteDeskEngine` 服务后替换，再重启服务：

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

安装替换前必须备份：

```text
D:\0_APP\CrossDesk\CrossDesk.exe
→ CrossDesk.exe.remotedesk-backup-<日期>
```

替换后：

```powershell
Restart-Service CrossDeskService
```

验证：

```powershell
# 通过 RemoteDeskEngine 探测宿主桥
# 期望 {"ok":true,"service":"RemoteDeskHostBridge"}
```

## 回滚

1. 停止 `CrossDeskService`；
2. 用备份覆盖 `D:\0_APP\CrossDesk\CrossDesk.exe`；
3. 启动 `CrossDeskService`；
4. 确认托盘/状态恢复。

## 目录

- 构建相关脚本：仓库根目录；
- 运行产物：`artifacts\winui`、`bin`；
- 上游源码：`references\crossdesk-headless`（不参与 RemoteDesk 的常规构建）。







