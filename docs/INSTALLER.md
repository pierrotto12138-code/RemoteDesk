# 安装器与卸载器

> 源码：`installer\`（`Program.cs` 界面与入口、`Engine.cs` 安装/卸载逻辑、`Support.cs` 路径校验/清单/服务/日志）
> 构建：`Build-Installer.ps1`（csc 编译，.NET Framework 4.x，目标机无需额外运行时）
> 背景：旧安装器的事故分析见 [安装器缺陷与修复方案.md](安装器缺陷与修复方案.md)

## 1. 产物

| 文件 | 作用 |
|---|---|
| `RemoteDesk-Setup-<ver>.exe` | 安装包。内嵌 `payload.zip` 与卸载程序，双击即装 |
| `RemoteDesk-Uninstall-<ver>.exe` | 独立卸载程序。安装时也会被复制到 `<安装位置>\RemoteDesk-Uninstall.exe` |
| `RemoteDesk-<ver>-portable.zip` | 便携包（payload 原样），不写注册表、不装服务 |
| `update.json` | 应用内更新清单（版本、文件名、SHA256） |

## 2. 装到哪儿

```text
<安装位置>                     默认 %ProgramFiles%\RemoteDesk；界面里选的是"上层目录"，程序自动建 RemoteDesk 子目录
├─ app\                        主程序（payload\app）
│  └─ RemoteDesk.exe
├─ data\                       本程序自己的全部数据（日志、设置、设备列表、快捷启动项）
├─ Engine\                     引擎服务二进制 + installed-by-remotedesk.txt + logs\engine.log
├─ CrossDesk\                  CrossDesk 内核（服务从这里注册）+ 归属标记
├─ RemoteDesk-Uninstall.exe    卸载程序
├─ RemoteDesk-Update.exe       同一份二进制的更新器（应用 --apply-delta）
└─ installed.json              本次安装清单（卸载的唯一依据）
```

### 单文件夹原则

程序、数据、日志、服务二进制全部在同一个目录里，删掉这个目录就等于清空本软件。

- 应用侧的路径统一走 `RemoteDesk.Core\AppPaths`：安装版解析为 `<安装目录>\data`（看上级目录的 `installed.json`），
  便携版（exe 旁放 `portable.txt`）解析为 `<exe 目录>\data`，两者都没有才回落到 `%LOCALAPPDATA%\RemoteDesk`（兼容旧安装）；
- 引擎日志写在 `<安装目录>\Engine\logs\engine.log`；
- 装到 `Program Files` 时普通用户没有写权限，安装器只对 `data` 这一个子目录授予 `Users:(OI)(CI)M`
  （`icacls /grant *S-1-5-32-545`），二进制目录保持只读；
- 卸载时 `data` 一并删除，不需要额外的"清理数据"选项。

仍然留在目录之外的东西只有四类，且都是 Windows 机制决定的：

| 位置 | 内容 | 能否进文件夹 |
|---|---|---|
| `HKLM\Software\RemoteDesk` + Uninstall 键 | 安装位置、控制面板卸载入口 | 不能（注册表就是放这个的） |
| `HKLM\SYSTEM\CurrentControlSet\Services\*` | 服务登记（可选装） | 不能；不装服务则没有 |
| 桌面 / 开始菜单 `.lnk` | 两个快捷方式 | 可以不要，但没人会在 Program Files 里翻 exe |
| `%APPDATA%\CrossDesk`、`%LOCALAPPDATA%\CrossDesk`、`C:\ProgramData\CrossDeskUnattended` | **CrossDesk 上游自己**的受信任设备、缓存、无人值守配置（约 0.3 MB） | 不能；改它会丢设备配对 |
| 驱动库 `DriverStore` | 虚拟显示器驱动（启用时才装） | 不能，驱动必须进系统 |

规则：

- **根目录默认固定**为 `%ProgramFiles%\RemoteDesk`，界面允许改，但必须通过 `PathGuard.Validate`；
- 界面上选的是**上层目录**：选 `D:\0_APP` → 实际装到 `D:\0_APP\RemoteDesk`，不会把文件摊进 `D:\0_APP`；
- 后台服务不再让用户勾选：安装器自己检测，缺什么装什么；
- 所有“是不是我们装的”判断都靠 `installed.json` + `installed-by-remotedesk.txt` + 服务 `ImagePath` 三者交叉验证，
  不靠路径猜测。

## 3. 路径校验（`PathGuard.Validate`）

任何入口（GUI、`--dir`、`--validate`）都走同一份校验，拒绝：

| 拒绝 | 原因 |
|---|---|
| `C:\`、`D:\` 等盘根 | 解包会把 `app\` 铺到盘根 |
| 盘根下 `Program` / `Programs` / `Program File(s)` / `Progra` / `Progr` / `Pro` | 与 `C:\Program Files` 前缀冲突：Windows 登录弹「文件名警告」，未加引号的命令行会被解析到这里（**旧版事故根因**） |
| `%WINDIR%`、`%USERPROFILE%`、`%ProgramData%`、`C:\Windows\System32` 及其子目录 | 系统目录 |
| UNC 路径（`\\server\share`） | 不支持 |
| 已存在的同名文件 | 不是文件夹 |
| 路径链路上任何重解析点（symlink/junction） | 删除/替换会穿过链接 |

## 4. 安装流程（`SetupEngine.Install`）

1. 校验管理员权限、磁盘空间（payload × 2.4）、路径；
2. 读取 `installed.json` 判断全新安装还是升级；
3. 解包到 `<根>\.stage-<guid>`；
4. 停掉 `<根>\app` 下正在运行的进程、停掉**指向本安装目录**的服务；
5. `app` 原子替换：新目录 `.app-<guid>` 拷好 → 旧 `app` 改名为 `.previous-<guid>` → 新目录改名为 `app`；
6. 引擎服务：`<根>\Engine\RemoteDeskEngine.exe --install`，校验服务登记存在并进入 RUNNING；
7. CrossDesk 服务：已存在**指向别处且文件还在**的同名服务 → 判定为外部安装，沿用它（不覆盖、不记录、卸载时也不碰）；
   服务的可执行文件已不存在（残留登记）→ 判定为失效，接管重装；
8. 安装 VC++ 运行库（随包分发时）；复制卸载程序；写快捷方式、注册表、`installed.json`；
9. 清理：`.app-*` 全删，`.previous-*` **只保留最近一份**；
10. 任一步失败 → 按撤销栈回滚（删服务、删目录、删注册表、删快捷方式），最后连“本次新建的根目录”一起清掉。

日志：`%ProgramData%\RemoteDesk\logs\install-yyyyMMdd-HHmmss.log`，含每一步命令行与退出码（UI 同步显示）。

## 5. 卸载流程（`SetupEngine.Uninstall`）

1. 定位安装位置：注册表 `HKLM\Software\RemoteDesk\InstallDir` → 卸载程序自身所在目录（有 `installed.json` 时）→ 默认位置；
   也可用 `--dir` 显式指定；
2. 结束 `<app>` 下的进程；
3. 只注销**清单里登记且 `ImagePath` 仍然对得上**的服务；
4. 按清单逐项删除 `app` 内文件，再自底向上删除空目录；
5. `Engine` / `CrossDesk` 目录：有归属标记、且没有服务仍指向它，才删；
6. 删除卸载程序、`installed.json`、快捷方式、注册表（HKLM 两处 + 历史 HKCU 记录）；
7. 根目录下的 `data\`（设置/日志/设备列表）一并删除，旧版留下的 `%ProgramData%\RemoteDeskEngine` 也顺手清掉；根目录空则整个删除。

**旧版布局兜底**：没有 `installed.json` 时，只删除安装位置下的 `app` / `crossdesk` / `Engine` 三个子目录，
绝不整目录递归删除，避免记录被篡改时变成“卸载删盘”。

卸载程序若从安装目录运行，会先把自己复制到 `%TEMP%` 再执行，否则它删不掉自己那一份；
退出后由 `MoveFileEx(DELAY_UNTIL_REBOOT)` 在重启时清理临时副本。

## 6. 命令行

```powershell
# 图形界面（默认）
RemoteDesk-Setup-0.4.3.exe

# 静默安装到指定位置（注意：--dir 给的是"最终安装目录"，不自动追加 RemoteDesk）
RemoteDesk-Setup-0.4.3.exe --quiet --dir "D:\Apps\RemoteDesk"

# 静默安装但不注册服务（便携/调试用，界面不提供这个选项）
RemoteDesk-Setup-0.4.3.exe --quiet --dir "D:\Apps\RemoteDesk" --no-services

# 静默卸载（保留日志与运行数据）
RemoteDesk-Uninstall.exe --uninstall --quiet

# 卸载并删除 %ProgramData%\RemoteDesk
RemoteDesk-Uninstall.exe --uninstall --quiet

# 卸载时注册表已损坏，显式指定位置
RemoteDesk-Setup-0.4.3.exe --uninstall --quiet --dir "D:\Apps\RemoteDesk"

# 应用一个差量更新包（由应用在下载完成后调用，会自行停/起服务）
RemoteDesk-Update.exe --apply-delta "%TEMP%\RemoteDesk-update-xxxx.zip"

# 只校验一个路径能不能装（退出码 0/1）
RemoteDesk-Setup-0.4.3.exe --validate "C:\Program"
```

退出码：`0` 成功，`1` 失败（失败原因同时写入日志与图形界面）。


## 6.5 增量更新（--apply-delta）

发布时会把"与上一版相比变化的文件"单独打成一个 zip，日常更新只下这个包（实测 0.3 MB，而不是 165 MB）。

包结构：

```text
delta-0.4.4-to-0.4.5.zip
├─ delta.json     { from, to, changed{路径:sha256}, removed[], all{路径:sha256} }
└─ payload\       只包含变化的文件，路径与 app\ 内一致
```

应用流程：

1. 读安装清单，校验 `delta.from` 是否等于当前版本，不等直接拒绝（提示改用全量包）；
2. 解包到 `<安装目录>\.delta-<guid>`，逐个校验 `payload` 里的文件 SHA256，任何一个不符就中止；
3. 停掉 `app` 下的进程与指向本安装的服务；
4. 把将被覆盖的旧文件备份到 `.rollback-<guid>`，再写入新文件、删除 `removed` 列表里的文件；
5. 用 `all` 重写 `installed.json`（含逐文件哈希），同步注册表版本号；
6. 重启服务并校验进入 RUNNING；
7. 任一步失败 → 从 `.rollback-*` 还原并重启服务，退出码 1；
8. 成功 → 清理 `.delta-*` 与 `.rollback-*`。

实测（0.4.4 → 0.4.5）：变更 4 个文件、差量包 0.31 MB、应用耗时约 2 秒、服务自动重启。
防护实测：基线版本不符 → 退出码 1；payload 被篡改 → 退出码 1 且安装保持原样。

## 7. 自测清单

| # | 用例 | 期望 |
|---|---|---|
| 1 | `--validate C:\Program` | 退出码 1，提示与 `C:\Program Files` 冲突 |
| 2 | `--validate "C:\Program Files\RemoteDesk"` | 退出码 0 |
| 3 | `--quiet --dir C:\Program` | 退出码 1，盘根**不产生** `C:\Program` |
| 4 | 默认位置安装（含服务） | `app`/`Engine`/`installed.json` 就位，服务 RUNNING 且 `ImagePath` 指向安装目录 |
| 5 | 连续安装 3 次 | 只剩 1 个 `.previous-*` |
| 6 | 用安装目录里的 `RemoteDesk-Uninstall.exe --uninstall --quiet` | 自我搬运后完成卸载，根目录消失 |
| 7 | 卸载后 | 服务、注册表（HKLM 两处 + HKCU）、快捷方式、目录全部清除；`%ProgramData%\RemoteDesk\logs` 保留 |
| 8 | 引擎注册失败（塞一个返回 1 的假引擎） | 退出码 1，目录/服务/注册表**零残留** |
| 9 | CrossDesk 服务已指向别处 | 安装日志写明“外部服务，跳过”，卸载时该服务不受影响 |
| 10 | 删除注册表后再卸载 | 以卸载程序所在目录的 `installed.json` 为准，仍能卸载干净 |

以上 1–10 已在 2026-12-10 本机实测通过（假 payload + 真引擎各跑一遍）。