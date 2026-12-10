# RemoteDesk 项目约定

## 工作方式

- 优先使用 PowerShell/CLI 完成构建、部署和检查。
- 命令失败先查配置、依赖、网络或权限，再换可行路径；不要重复无效操作。
- 先读 `README.md`，再按任务读 `docs/ARCHITECTURE.md`、`docs/BUILD.md` 或 `docs/CROSSDESK.md`。

## 安全

- 不读取、记录或输出设备密码、token、私钥。
- 不改防火墙、不静默提权、不静默安装。
- 替换运行中的 CrossDesk 宿主前必须备份，并保留回滚路径。

## 产品口径

- 对外只称 **RemoteDesk**；CrossDesk 是内部远控内核。
- 不添加没有实际能力的按钮或成功提示。
- 没有客户端会话通道前，不声称支持 PC 端添加电脑、文件传输、终端或端口映射。
