# RemoteDesk

RemoteDesk 是 Windows 上的个人远控主机端。界面使用 WinUI 3，远控内核集成 CrossDesk，手机或平板通过设备 ID 与密码连接这台电脑。

> 面向用户的品牌统一为 **RemoteDesk**。CrossDesk 只作为内部远控内核存在。

## 运行

```powershell
D:\RemoteDesk\artifacts\winui\RemoteDesk.exe
```

- 必须从 `artifacts\winui` 整个目录运行，不能只复制 exe。
- 窗口关闭后从 Windows 托盘重新打开。
- 主机端接受远程连接。在「全部设备」添加对方的 9 位设备 ID 和名称。保存后从左侧「我的设备」进入设备详情，输入当次连接码，在本页查看和控制远端桌面。切换页面会结束当前出站会话。

## 当前功能

- 设备状态、设备 ID、在线状态与连接密码；
- 设备显示名称修改；
- 桌面壁纸 Hero、快捷启动；
- 远程协助自检、文件接收目录；
- 隐私屏、锁屏、鼠标灵敏度等远程设置；
- 连接密码修改（通过 RemoteDesk 宿主桥接，需确认后提交）；
- 发送 Ctrl+Alt+Del；
- 单实例：再次启动会唤醒已有窗口，不重复托盘；
- 托盘、诊断信息、服务状态自检；
- 应用图标：`Assets/app-icon.ico` / `app-icon.png`（窗口、任务栏、托盘共用）。

## 已知边界

- 当前 `artifacts\winui` 已包含同进程主控库 `RemoteDeskController.dll`；`artifacts\release` 为最终安装包和更新清单。
- 文件传输、观看模式、终端、端口映射仍是会话级入口，需接入客户端通道后才会真正可用。
- 手机端仍使用 CrossDesk 客户端连接本机设备 ID。

## 构建

```powershell
# 构建 WinUI 应用
powershell -ExecutionPolicy Bypass -File .\Build-WinUI.ps1

# 构建 RemoteDeskEngine
powershell -ExecutionPolicy Bypass -File .\Build-Engine.ps1

# 构建安装包、卸载程序和更新清单
powershell -ExecutionPolicy Bypass -File .\Build-Installer.ps1
```

生成 `artifacts\release\RemoteDesk-Setup-0.4.0.exe`、`RemoteDesk-Uninstall-0.4.0.exe`、`RemoteDesk-0.4.0-portable.zip` 和 `update.json`。安装包是**单文件 exe**（内嵌 payload 与 VC++ 运行库），只依赖系统自带的 .NET Framework，界面里可以改安装位置，但会被路径校验拦下盘根/系统目录/与 `C:\Program Files` 前缀冲突的名字。安装位置默认 `%ProgramFiles%\RemoteDesk`，应用在 `<安装位置>\app`，服务二进制在 `<安装位置>\Engine` 与 `<安装位置>\CrossDesk`，卸载依据 `<安装位置>\installed.json`。更新源可以是 HTTP 或共享路径；应用内「设置 → 常规 → 软件更新」填写清单地址。详见 [docs/INSTALLER.md](docs/INSTALLER.md)。

产物：

```text
artifacts\winui\RemoteDesk.exe   WinUI 应用
artifacts\engine\RemoteDeskEngine.exe  引擎构建产物（部署时复制到 bin）
```

构建依赖、离线包和宿主桥接说明见 [docs/BUILD.md](docs/BUILD.md)。

## 目录

```text
src/
  RemoteDesk.WinUI/    WinUI 3 界面
  RemoteDesk.Core/     与界面共享的主机/引擎客户端/设置代码
  RemoteDeskEngine/    本机命名管道引擎源码
installer/             安装器/卸载器源码（csc 编译的单文件 exe）
docs/
  ARCHITECTURE.md      架构与数据流
  BUILD.md             构建、部署、宿主桥接
  INSTALLER.md         安装、卸载、目录布局与命令行
  CROSSDESK.md         CrossDesk 集成与回滚
  UI.md                界面规范与页面结构
  screenshots/         最新界面截图
.legacy/               被替换下来的旧实现（仅存档，不参与构建）
artifacts/release/     安装包、便携包、更新清单
patches/               Android 两指滚动补丁
references/            上游参考仓库（不参与构建）
artifacts/winui/       可运行产物
bin/                   已部署引擎
```

## 安全

- 不在日志、截图或提交内容中记录密码。
- 引擎配置写入只在服务停止时进行，并需要用户确认。
- 宿主桥接只允许 SYSTEM / Administrators，且只有一个密码修改命令。

## 截图

![首页](docs/screenshots/home.png)

![安全设置](docs/screenshots/security.png)












