# 架构

RemoteDesk 是主机端管理台，CrossDesk 是底层远控内核。用户只会看到 RemoteDesk。

```mermaid
flowchart LR
    UI["RemoteDesk.WinUI<br/>WinUI 3 管理台"]
    Engine["RemoteDeskEngine<br/>命名管道本机引擎"]
    Core["RemoteDesk.Core<br/>主机/设置/客户端代码"]
    Service["CrossDeskService<br/>Windows 服务"]
    Host["RemoteDesk Host Bridge<br/>宿主内专用 IPC"]
    Kernel["CrossDesk 远控内核"]
    Phone["Android / 平板客户端"]

    UI --> Core
    Core --> Engine
    Engine --> Service
    Engine --> Host
    Service --> Kernel
    Host --> Kernel
    Phone -->|"设备 ID + 密码"| Kernel
```

## 模块

| 目录 | 职责 |
| --- | --- |
| `src/RemoteDesk.WinUI` | 窗口、页面、托盘、设置、状态展示、更新入口 |
| `src/RemoteDesk.Core` | 服务检测、配置桥、引擎客户端、设置存储、日志、数据路径（`AppPaths`） |
| `src/RemoteDeskEngine` | 本机命名管道引擎，给 UI 提供状态/配置/密码桥命令 |
| `src/RemoteDesk.Controller` | 出站会话的原生库（MiniRTC / 视频解码 / 输入） |
| `installer` | 安装器与卸载器源码（csc 编译的单文件 exe） |
| `bin/RemoteDeskEngine.exe` | 已部署引擎 |

## 数据流

- UI 通过 `RemoteDesk.Core` 读取服务状态和设备信息。
- 配置读取/写入走 `RemoteDeskEngine`；写配置前必须停止 CrossDesk 服务。
- 密码修改走 `RemoteDeskEngine → RemoteDeskHost → CrossDesk` 的专用管道，不直接改 `status.json`。
- 手机与本机之间的实际画面、键鼠由 CrossDesk 内核负责，RemoteDesk 不重建远控协议。
- Windows 出站连接由同一个 `RemoteDesk.exe` 内的 `DeviceDetail → RemoteDeskController.dll → ControllerSession/MiniRTC` 处理。每次会话使用一个工作线程和临时主控身份，连接码只交给本次会话。

## 数据与目录

单文件夹原则：程序、数据、日志、服务二进制都在安装目录里，删掉目录就等于清空本软件。
应用侧路径统一走 `RemoteDesk.Core/AppPaths`：

| 场景 | 数据目录 |
| --- | --- |
| 安装版（`<根>\app\RemoteDesk.exe`，上级有 `installed.json`） | `<根>\data` |
| 便携版（exe 旁有 `portable.txt`） | `<exe 目录>\data` |
| 都没有 | `%LOCALAPPDATA%\RemoteDesk`（兜底） |

引擎日志写在 `<根>\Engine\logs\engine.log`。装到 `Program Files` 时安装器只给 `data` 子目录授 `Users:(OI)(CI)M`。

仍然在目录之外的只有：注册表（安装位置 + 卸载入口 + 服务登记）、两个快捷方式、CrossDesk 上游自己的
`%APPDATA%\CrossDesk`、`%LOCALAPPDATA%\CrossDesk`、`C:\ProgramData\CrossDeskUnattended`（约 0.3 MB，动它会丢设备配对）。

## CrossDesk 集成

CrossDesk 是 RemoteDesk 的内部远控内核，不暴露给用户。

- Windows 服务：`CrossDeskService`；设备 ID / 密码由 CrossDesk 身份决定，手机用 ID + 密码连接。
- 配置只写白名单：`enable_privacy_screen`、`privacy_local_unlock_allowed`、`privacy_black_screen`、
  `lock_on_disconnect`、`mouse_sensitivity_percent`、`file_transfer_save_path`。
  写入前停止 `CrossDeskService`，写入后重启；当前会话会断开。
- 密码修改链路：`WinUI → RemoteDeskEngine → \\.\pipe\RemoteDeskHost → CrossDesk 宿主 → signal change_password`。
  管道只允许 SYSTEM / Administrators，只接受 `change-password` 和 `ping`；密码 6 位英文或数字。
- 「发送 Ctrl+Alt+Del」经 `RemoteDeskEngine → CrossDeskService` 转发，必须二次确认。
- 安卓兼容：宿主补丁必须用 `--CROSSDESK_VERSION=v1.7.8-1-20261201` 构建，否则安卓端提示被控端版本过低。
- 宿主替换前备份 `D:\0_APP\CrossDesk\CrossDesk.exe`，替换后 `Restart-Service CrossDeskService`；回滚即恢复备份再重启。

## 关键约束

- 不把 CrossDesk 暴露为用户概念；不在界面暴露其品牌与版本。
- 不在日志或提交中写密码；不直接修改 `status.json` 制造"改密成功"。
- 不静默替换运行中的宿主；替换必须有备份和回滚路径。
- 无客户端通道的会话功能不伪造成功。

## 相关文档

- [构建、打包与发布](BUILD.md)
- [界面规范](UI.md)