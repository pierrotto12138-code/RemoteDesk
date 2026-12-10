# CrossDesk 集成

CrossDesk 是 RemoteDesk 的内部远控内核。用户只看到 RemoteDesk。

## 服务与设备

- Windows 服务：`CrossDeskService`
- 设备 ID / 密码由 CrossDesk 身份决定；
- 手机使用设备 ID + 密码连接本机；
- RemoteDesk 负责状态、设置、自检和安全入口。

## 配置

RemoteDesk 只写以下白名单：

```text
enable_privacy_screen
privacy_local_unlock_allowed
privacy_black_screen
lock_on_disconnect
mouse_sensitivity_percent
file_transfer_save_path
```

写入前停止 `CrossDeskService`，写入后重新启动；当前远程会话会断开。

## 密码修改

链路：

```text
WinUI
→ RemoteDeskEngine
→ \\.\pipe\RemoteDeskHost
→ CrossDesk 宿主主线程
→ RequestPasswordChange
→ signal change_password
```

通道只允许 SYSTEM / Administrators，只接受 `change-password` 和 `ping`。密码必须是 6 位英文字母或数字；空值或非法长度不能提交。

## SAS

更多工具中的“发送 Ctrl+Alt+Del”经 `RemoteDeskEngine → CrossDeskService` 转发，必须二次确认。

## 版本与安卓兼容\n\n- 已用原版 CrossDesk Android 客户端实测连接成功，画面/操作正常；\n- 宿主补丁必须用 `--CROSSDESK_VERSION=v1.7.8-1-20261201` 构建，否则 Android 会提示被控端版本过低；\n- 版本仅供兼容性协商，不暴露给用户界面。\n\n## 宿主替换与回滚

补丁宿主路径：

```text
references\crossdesk-headless\build\windows\x64\release\crossdesk.exe
```

安装前备份 `D:\0_APP\CrossDesk\CrossDesk.exe`。回滚时恢复备份并重启 `CrossDeskService`。

## 边界

- 不直接修改 `status.json` 制造“改密成功”；
- 不在界面暴露 CrossDesk 品牌；
- 不修改用户未确认的宿主；
- 没有客户端会话引擎前，不伪造添加电脑/文件传输/终端等功能。

