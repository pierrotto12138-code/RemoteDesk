# 架构

RemoteDesk 是主机端管理台，CrossDesk 是底层远控引擎。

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
| `src/RemoteDesk.WinUI` | 窗口、页面、托盘、设置、状态展示 |
| `src/RemoteDesk.Core` | 服务检测、配置桥、引擎客户端、设置存储、日志 |
| `src/RemoteDeskEngine` | 本机命名管道引擎，给 UI 提供状态/配置/密码桥命令 |
| `bin/RemoteDeskEngine.exe` | 已部署引擎 |
| `artifacts/winui` | 可运行的 WinUI 产物 |

## 数据流

- UI 通过 `RemoteDesk.Core` 读取服务状态和设备信息。
- 配置读取/写入走 `RemoteDeskEngine`；写配置前必须停止 CrossDesk 服务。
- 密码修改走 `RemoteDeskEngine → RemoteDeskHost → CrossDesk` 的专用管道，不直接改 `status.json`。
- 手机与本机之间的实际画面、键鼠由 CrossDesk 内核负责，RemoteDesk 不重建远控协议。
- Windows 出站连接由同一个 `RemoteDesk.exe` 内的 `DeviceDetail → RemoteDeskController.dll → ControllerSession/MiniRTC` 处理。每次会话使用一个工作线程和临时主控身份，连接码只交给本次会话。工作线程将最新解码帧交给 WinUI，键鼠按实际视频矩形归一化。主控断开时释放输入并销毁出站会话。

## 关键约束

- 不把 CrossDesk 暴露为用户概念。
- 不在日志或提交中写密码。
- 不静默替换运行中的宿主；替换必须有备份和回滚路径。
- 无客户端通道的会话功能不伪造成功。

## 相关文档

- [构建与部署](BUILD.md)
- [CrossDesk 集成](CROSSDESK.md)
- [界面规范](UI.md)
