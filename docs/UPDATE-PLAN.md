# 更新方案（开发阶段）

> 目标：测试机（另一台电脑）装上 0.4.x 之后，**以后每次更新不用再手工传 165 MB 的安装包**，并且我能一条命令完成发布。
> 状态：**M1–M4 全部落地**（0.4.7）。一条命令发布；差量更新、后台静默下载、渠道分流、最低版本强制更新、诊断包都已上线。
>
> **已拍板**：托管 = GitHub Releases；不做老版本兼容（自用工具）；渠道先单走 `dev`。

---

## 0. 现状与痛点

| 现状 | 数字 |
|---|---|
| 当前安装包 | `RemoteDesk-Setup-0.4.3.exe` **165.3 MB** |
| 里面是什么 | 应用 287.7 MB（731 文件）+ CrossDesk 内核 + VC++ 运行库 24.4 MB，压缩后 165 MB |
| 其中**每次构建真正会变**的 | `RemoteDesk.exe/dll`、15 个 xbf/pri/资源文件 —— **2.26 MB**（未压缩） |
| 已具备的更新能力 | 应用内「设置 → 软件更新」填清单地址 → 检查 → 下载 → 校验 SHA256 → 启动安装器（`UpdateService.cs`） |
| 缺的部分 | ① 发布靠手工；② 每次都得下全量；③ 没有渠道/变更日志；④ 测试机出问题只能靠聊天描述 |

**结论：更新慢不是网络问题，是把 285 MB 只读运行时也一起重发了。**

---

## 1. 目标 / 非目标

**目标**

1. 一条命令发布：`Publish-Release.ps1 -Version 0.4.4` → 自动构建、算差分、上传、更新 `update.json`。
2. 常规更新体积从 165 MB 降到 **个位数 MB**（只传变化的文件）。
3. 测试机能自动发现更新，下载完提示重启即可，不用我远程指导。
4. 更新失败能回滚，不会把测试机搞成"装到一半"。
5. 测试机反馈问题时能一键导出诊断包。

**非目标**

- 不做 P2P / 分发网络。
- 不做代码签名证书（成本高，先靠 HTTPS + 哈希）。
- 不做自动灰度（人少，手动切 `channel` 就够）。

---

## 2. 路线对比与决策

| 方案 | 更新体积 | 实现成本 | 结论 |
|---|---|---|---|
| A. 继续全量重发 | 165 MB | 0 | 痛点本身 |
| B. 换更强压缩（zstd/LZMA） | 110–130 MB | 低 | 治标，不选 |
| C. **组件化拆分**（app / engine / crossdesk / vcredist 各自独立包） | 只重发 app ≈ 90 MB | 中 | 不够，但作为 D 的基础 |
| D. **文件级增量**（`files.json` 逐文件 SHA256，只下载变化的文件） | **典型 1–3 MB** | 中 | **选它** |
| E. 二进制补丁（bsdiff / zstd --patch-from） | 0.5–2 MB | 高（要维护基础版本、补丁工具链） | 暂不选，D 已够用 |

**决策：D（文件级增量）+ C（按组件切分，避免 CrossDesk 更新时被拖着重下）。**

为什么 D 够用：应用自身的产物只有 2.26 MB，CrossDesk 和 .NET 运行时在版本间基本不变；实测 `artifacts\winui` 里 731 个文件，真正随代码变的是 15 个。

---

## 3. 版本与渠道

- 版本号：`0.4.3`（major.minor.patch），每发布一次 patch+1，功能批次 minor+1。
- 渠道：`dev`（测试机默认）/ `beta` / `stable`。清单地址按渠道区分，互不干扰。
- 安装目录 `installed.json` 里补两个字段：`version`、`channel`、`files[]` 改为 `{path, sha256, size}`。

---

## 4. `update.json` v2 协议

因为不做老版本兼容，清单直接上 v2。不过 `version/installer/sha256/notes` 仍保留在顶层——`UpdateService` 本来就读这几个字段，顺手留着不花成本，测试机上那份 0.4.3 也能直接认出更新。

```json
{
  "version": "0.4.4",
  "installer": "releases/0.4.4/RemoteDesk-Setup-0.4.4.exe",
  "sha256": "……",
  "notes": "修复托盘图标闪烁；增量更新支持",
  "notesUrl": "releases/0.4.4/notes.md",

  "schema": 2,
  "channel": "dev",
  "publishedAt": "2026-12-11T10:00:00+08:00",
  "minSupportedFrom": "0.4.0",

  "full": {
    "url": "releases/0.4.4/RemoteDesk-Setup-0.4.4.exe",
    "sha256": "……", "size": 173000000
  },
  "deltas": [
    {
      "from": "0.4.3",
      "url": "deltas/0.4.3-to-0.4.4.zip",
      "sha256": "……", "size": 2400000,
      "files": "releases/0.4.4/files.json"
    }
  ],
  "components": {
    "app":       { "version": "0.4.4", "sha256": "……" },
    "crossdesk": { "version": "v1.7.8-1", "sha256": "……" }
  }
}
```

- 老客户端读顶层四个字段 → 照常下全量（不会坏）。
- 新客户端优先走 `deltas`，命中不到匹配的 `from` 就退回 `full`。
- `files.json`：`{ "0.4.4": { "path/to/file": { "sha256": "…", "size": 123 } } }`，是差分与自愈的依据。

---

## 5. 服务端：一个静态目录就够

不需要后端服务，**用 GitHub Releases**：每个版本一个 Release，`update.json` / `files*.json` / 安装包都是 Release 资产，`releases/latest/download/` 天然提供"永远指向最新版"的稳定 URL。

```text
Release v0.4.4 (tag)
├─ RemoteDesk-Setup-0.4.4.exe
├─ RemoteDesk-Uninstall-0.4.4.exe
├─ update.json                    ← 应用默认读取：releases/latest/download/update.json
├─ files-0.4.4.json               ← 逐文件 SHA256，差分与自愈的依据
└─ notes-0.4.4.md                 ← 变更日志
```

固定的更新源（写进应用默认设置，不用手填）：

```text
https://github.com/pierrotto12138-code/RemoteDesk/releases/latest/download/update.json
```

注意：私有仓库的 Release 资产需要鉴权才能下载。要么把仓库设为公开，要么在应用里配置只读 token（多一层麻烦）。

---

## 6. 发布流水线（新增 `Publish-Release.ps1`）

```
1. 构建        Build-WinUI.ps1 → Build-Engine.ps1 → Build-Installer.ps1
2. 清点       生成 files.json（对 payload\app 逐文件算 SHA256）
3. 差分       读上一次发布的 files.json（本地缓存 artifacts\release-history\ 或远端）
              → 列出 新增/变化/删除 三类文件
              → 打成 deltas/<from>-to-<to>.zip（只含变化文件 + 新 files.json + removed.txt）
4. 上传       ossutil cp / gh release upload / robocopy，按目录结构放好
5. 收尾       合并出新的 update.json（保留历史 delta 条目，超过 5 个旧的自动淘汰）
6. 报告       打印：全量大小 / 差分大小 / 上传耗时 / 新更新清单摘要
```

示例：

```powershell
powershell -File .\Publish-Release.ps1 -Version 0.4.4 -Channel dev -Notes "修复托盘图标闪烁"
# 输出
#   full   : 165.3 MB
#   delta  : 2.3 MB  (from 0.4.3, 17 files changed, 0 removed)
#   upload : 12s
#   manifest: https://<你的域名>/remotedesk/dev/update.json
```

---

## 7. 客户端更新流程

```
启动后（延迟 30s）/ 每 6 小时 / 手动点检查
        ↓
GET update.json（带 If-None-Match，ETag 命中就跳过）
        ↓
比对版本 → 有新版
        ↓
选包：deltas[from == 当前版本] ? 差分 : full
        ↓
下载到 %TEMP%\RemoteDesk-update\（支持断点续传、进度条）
        ↓
SHA256 校验（差分包 + 更新后的每个文件再验一次）
        ↓
提示「更新已就绪，重启应用完成安装」/ 立即更新
        ↓
启动安装器：Setup.exe --apply-delta <zip>  或  --update <full.exe>
```

**更新入口统一放在设置页**：当前版本 / 渠道 / 上次检查时间 / 变更日志 / 「检查更新」「查看日志」。

**失败策略**：差分校验不过 → 自动退回全量；仍失败 → 保留旧版本，报错 + 写日志，不重启。

---

## 8. 安装器新增 `--apply-delta`

差分由安装器执行（它已经有停服务、权限、回滚的骨架）：

1. 解包到 `<安装目录>\.delta-<guid>\`；
2. 逐文件校验 SHA256（防半包/被篡改）；
3. 停应用进程与两个服务（只停 `ImagePath` 指向本安装的）；
4. 备份将被覆盖的文件到 `.previous-<ver>-<guid>\`（只备份被改的，不复制整个目录）；
5. 覆盖文件、按 `removed.txt` 删除、写新 `installed.json`；
6. 重启服务、校验服务状态；
7. 任何一步失败 → 从 `.previous-*` 还原并重启服务；
8. 成功 → 保留最近一份 `.previous-*`（已有裁剪逻辑），其余删除。

> 全量包走原有的 `Install()`（它本来就是"覆盖 + 保留上一版"），不需要另写。

---

## 9. 测试机反馈闭环

- **设置 → 帮助 → 导出诊断包**：打包 `data\logs`、`Engine\logs`、`installed.json`、服务状态（`sc query`）、系统信息（OS 版本、.NET、显卡）、最近 50 行引擎日志 → 生成 `RemoteDesk-diag-<时间>.zip` 到桌面。测试机点一下，把 zip 发我就行。
- 日志按天轮转（已有 `RemoteDesk-yyyyMMdd.log`），保留 14 天。
- 设置页显示「当前版本 / 渠道 / 安装目录」，截图即定位。

---

## 10. 里程碑与工时

| 里程碑 | 内容 | 我的实现时间 | 产出的效果 |
|---|---|---|---|
| ~~**M1 发布自动化**~~ ✅ | `Publish-Release.ps1`：构建 + files.json + update.json + GitHub Release | 已完成 | 一条命令发布；应用默认指向 Releases |
| ~~**M2 文件级增量**~~ ✅ | 差分生成、`--apply-delta`、回滚、客户端选包 | 已完成 | 实测 0.4.4→0.4.5：**4 个文件 / 0.31 MB / 2 秒** |
| ~~**M3 客户端体验**~~ ✅ | 自动检查（启动后 30s + 每 6 小时）、下载进度条、断点续传、一键导出诊断包 | 已完成 | 测试机点一下就能升级，出问题一键交日志 |
| ~~**M4 渠道与运维**~~ ✅ | 渠道分流、最低版本强制更新、后台静默下载 + 「立即更新」、诊断包 | 已完成 | 发现更新 → 后台下好 → 点一下就升级 |

建议节奏：**先做 M1 立刻止住"手工传包"的痛，等真有好几轮更新了再做 M2。** 如果更新频繁（一天好几版），M2 提前。

---

## 11. 风险与对策

| 风险 | 对策 |
|---|---|
| 差分包基于错误的基础版本 | `files.json` 比对 + 每个文件 SHA256 复核，不匹配直接退全量 |
| 覆盖时文件被占用 | 先停进程与服务（已有），失败重试 3 次，仍失败提示重启后继续 |
| 下载中断 | 断点续传（`Range` 请求）+ 分块校验 |
| 清单被篡改 | HTTPS + 包级 SHA256；后续可加 minisign 公钥验签 |
| 国内拉 GitHub 慢 | 以 OSS 为主，GitHub 仅作镜像 |
| 用户手动改过安装目录文件 | 差分前用 `installed.json` 的 hash 快照比对，发现被改就走全量覆盖 |
| 更新把服务搞坏 | 服务状态校验 + `.previous-*` 回滚 + 失败自动退回旧版本 |

---

## 12. 验收清单（做完 M2 后逐条过）

| # | 场景 | 期望 |
|---|---|---|
| 1 | 0.4.3 → 0.4.4 发布 | 差分包 < 5 MB，上传 < 30s |
| 2 | 测试机检查更新 | 命中 `deltas.from=0.4.3`，显示体积 2.x MB |
| 3 | 下载中断再续 | 续传成功，SHA256 通过 |
| 4 | 差分应用后 | 版本号更新、服务 Running、设置与设备列表保留 |
| 5 | 人为损坏差分包 | 校验失败，自动退回全量，不损坏现有安装 |
| 6 | 应用过程中强杀 | 下次启动检测到未完成更新，从 `.previous-*` 还原 |
| 7 | 老版本（0.3.x）检查更新 | 只认顶层字段，走全量，正常升级 |
| 8 | 手工改过 `app\` 里一个 dll | 差分被拒，走全量覆盖 |
| 9 | 发布脚本连跑两次 | 第二次不再重复上传，清单不重复 |

---

## 13. 已完成 / 待办

**已完成**

- 仓库：[pierrotto12138-code/RemoteDesk](https://github.com/pierrotto12138-code/RemoteDesk)（公开，README 已改为"个人测试仓库，勿当真"）
- 发布：`Publish-Release.ps1 -Version 0.4.5 -Notes "..."`（支持 `-DryRun` 只打包不上传）
- 更新源：`https://github.com/pierrotto12138-code/RemoteDesk/releases/latest/download/update.json`（应用里已默认填好）
- 增量：`delta.json` + `payload/`，安装器的 `--apply-delta` 负责应用与回滚
- 版本贯通：`Build-WinUI.ps1 -Version` 与安装器版本由同一次发布指定，发布前会校验

**M3 已落地的东西**

- 启动 30 秒后静默检查一次，之后每 6 小时一次；发现新版只在设置页提示，不弹窗
- 下载进度条 + 断点续传（`.part` 文件，Range 续传）
- 「导出诊断包」：`system.txt`（版本/OS/.NET/更新源/两个服务的 `sc query` 全文）+ `installed.json` + 应用日志 + 引擎日志，打到桌面 `RemoteDesk-diag-<时间>.zip`

**M4 已落地**

- 自动检查发现新版后**后台静默下载**（差量优先），下完把路径写进 `PendingUpdatePath`，重启应用也还在；设置页按钮变成「立即更新」，点一下即可
- 渠道：设置页可选 `dev` / `stable`；清单里的 `channel` 与本地渠道不一致就当没有更新
- 强制更新：发布时加 `-MinSupported 0.4.0`，低于它的机器弹**不可取消**的更新提示
- 渠道 / 最低版本的写法：

```powershell
# 发一个 dev 渠道、要求客户端至少 0.4.0 才能继续用
.\Publish-Release.ps1 -Version 0.4.8 -Channel dev -MinSupported 0.4.0 -Notes "..."
```

**0.4.8 补的两件**

- 更新前先弹出变更说明（`notes` 全文），确认后才应用
- 发布脚本默认只保留最近 5 个 Release（`-KeepReleases N` 可调），旧的连同 tag 一起清掉

**界面精简原则**

给用户看的只剩：安装路径、导出诊断包、渠道、检查/立即更新、一行状态。
更新源地址、内部状态、版本对比过程这类东西全部收进设置与日志，不再摆在界面上。

## 14. 历史决策记录（原待拍板项）


1. **托管位置**：阿里云 OSS（推荐，国内快）／GitHub Releases（免费，国内慢）／内网共享盘（零成本，仅同网可用）？
2. **更新节奏**：允许应用**自动检查+后台下载**（默认开着），还是只在点"检查更新"时才动？
3. **渠道**：测试机先用 `dev` 单渠道，还是现在就分 `dev/stable`？

确认后我按 M1 开始，先交付"一条命令发布 + 测试机点一下就更新"。