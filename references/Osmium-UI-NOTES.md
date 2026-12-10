# Osmium UI 参考笔记

> 仓库：`D:\RemoteDesk\references\Osmium`，commit `f594cbb`（2026-12-03）
> 许可证：MIT。**只学设计语言，不搬品牌资产/Logo/文案；WinUI XAML 不能直接用于 WPF。**
> 用途：给 GPT 做 DeskDock 的 UI 参考，避免它自由发挥。

## 1. 先看这些文件

| 文件 | 看什么 |
|---|---|
| `src/Osmium.App/Styles/OsmiumDesignSystem.xaml` | 颜色、圆角、字号、卡片/按钮/徽章样式 |
| `src/Osmium.App/MainWindow.xaml` | 左侧 NavigationView、标题栏、内容区圆角 |
| `src/Osmium.App/Views/RemoteHomePage.xaml` | 首页：状态 pill、240px Hero、底部 50px 操作坞 |
| `src/Osmium.App/Controls/SettingsRowCard.xaml` | 设置行：图标 + 标题/说明 + 右侧控件 |
| `src/Osmium.App/Views/SettingsPage.xaml` | 分组设置页 |
| `src/Osmium.App/Views/RemoteConnectPage.xaml` | 连接页/空状态 |

## 2. 设计 token

### 颜色

| Token | Light | Dark |
|---|---|---|
| Accent | `#0067C0` | `#60CDFF` |
| Card | `#FFFFFF` | `#0EFFFFFF` |
| Card subtle | `#F6F8FB` | `#14FFFFFF` |
| Card border | `#14000000` | `#1EFFFFFF` |
| Divider | `#10000000` | `#18FFFFFF` |
| Success badge | bg `#E6F7EE` / fg `#0E7A3E` | bg `#1A3D2B` / fg `#6EE7A0` |
| Info badge | bg `#E7F2FF` / fg `#0067C0` | bg `#18344E` / fg `#74CCFF` |
| Neutral badge | bg `#ECEFF4` / fg `#5E6775` | bg `#262A33` / fg `#A3AAB5` |
| Danger badge | bg `#FEEBEC` / fg `#C42B1C` | bg `#471D20` / fg `#FF9090` |

### 形状与字号

- 卡片圆角：**10px**；按钮/输入框：**6–8px**。
- 页面标题：**24px SemiBold**。
- 分组小标题：**13px SemiBold**，次要色。
- 正文：**14px**；说明/次要：**12–13px**。
- 左侧导航：**218px** 展开，条目高 **42px**，内容区左上圆角 **10px**。
- 首页 Hero：高 **240px** + 底部操作坞 **50px**；页面 spacing **18px**。

## 3. 布局模式（值得抄的“骨架”）

1. **左栏 + 内容区**：NavigationView 左栏，内容区是独立圆角卡片，不是整页平铺。
2. **状态 pill**：标题旁边一个小圆角徽章（成功/信息/中性/危险），比一行文字更直观。
3. **Hero 卡**：大图/渐变背景 + 设备名 + 状态 + 底部一排图标操作（连接/文件/设置）。
4. **设置行卡片**：`图标 28px + 标题 14px + 说明 12px + 右侧控件`，行与行用 1px divider；不是传统表单。
5. **空状态/引导**：InfoBar/Expander 做“缺组件/需登录”的提示，不弹模态框。

## 4. 翻译到 WPF 的注意点

- `ThemeResource` → WPF 用 `DynamicResource` + 两套 `ResourceDictionary`（Light/Dark），或启动时切换。
- `NavigationView` → WPF 没有原生等价物；用 `ListBox`/`RadioButton` + `ContentControl`/`Frame` 自己搭左栏。
- `FontIcon` → WPF 用 `TextBlock` + `FontFamily="Segoe Fluent Icons"`，字形码相同。
- `InfoBar`/`Expander` → 自定义 `Border` 或 WPF `Expander`。
- Hero 阴影 → `DropShadowEffect`；不要用 WinUI 的 `ThemeShadow`。
- `CornerRadius` 在 `Border` 上可用；不要直接复制 WinUI 的 `Grid.ColumnSpacing`（WPF 不支持，用 Margin）。
- **不要 1:1 复制 XAML**；只抄 token、层级、间距、状态表达。

## 5. DeskDock 页面建议

- 左栏：`首页 / 办公 / 游戏 / 文件 / 环境 / 设置`。
- 首页：Hero（设备名 + 状态 pill + 三个模式按钮）+ 组件状态卡（CrossDesk/Sunshine/Tailscale）。
- 环境：三张卡（Tailscale / Sunshine / Moonlight），每张有状态 pill、版本、路径、`安装/启动/打开`。
- 设置：分组行卡片，不要做成长表单。
- 当前 DeskDock 是青绿色（#10766B）；如果要学 Osmium，统一改成蓝色 accent，别青绿+蓝色混用。

## 6. 不要做

- 不要复制 Osmium 的 Logo、图标资产、品牌文案。
- 不要把 WinUI 3 的 XAML 直接贴进 WPF；会编译不过。
- 不要为了“像”而引入 WinUI 3/WPF-UI 依赖；DeskDock 现在是 net48，保持轻量。
