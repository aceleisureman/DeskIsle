# 任务栏入口图标：优化与运行时注入

**状态：** 已实现（Debug / publish 均验证）  
**相关文件：** `Views/HotZoneWindow.xaml(.cs)`、`Views/Converters.cs`（IconLibrary）、`Services/TaskbarIconService.cs`、`Native/NativeMethods.cs`

## 1. 旧实现的问题

| 问题 | 原因 |
|------|------|
| 任务栏上出现一块黑底方块 | 按钮窗口 `Background="#FF202020"` 不透明，仿造按钮把整块底板画了出来 |
| 和 Windows 徽标撞脸 | 图标是四宫格直角填充块，形状与系统徽标同构 |
| 视觉偏小/发虚 | 固定 18 DIP 图形，与 24px 任务栏图标不对齐，四宫格直角在 16px 下糊成一团 |
| 无法换图标 | 图形与尺寸硬编码在 XAML，换图必须改代码重新编译 |

## 2. 现在的图标体系

- **透明底板**：`AllowsTransparency=True` + `Background=Transparent`，只有 hover / 展开时出现圆角高亮（浅色任务栏用黑色低透明度，深色用白色低透明度）。
- **矢量标记**：24×24 视图盒，单一 `DrawingImage` 多图层共享坐标系（先垫一层 `0,0,24,24` 透明边界矩形，保证 `Stretch=Uniform` 按整幅网格等比缩放，强调块不会被单独拉伸）。
- **三套样式**：
  - `Tiles`（默认）：三块前景色圆角瓦片 + 左上角品牌橙强调块；
  - `Brand`：品牌橙底盘 + 四块白色瓦片，远距离识别度最高；
  - `Stack`：三条递减胶囊 + 橙色尾条，表达“整理归位”。
- **主题自适应**：每 3s 读 `HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize\SystemUsesLightTheme`，浅色任务栏自动切 `#1B1B1F` 前景，深色用 `#F4F6FA`。

## 3. 图标“注入”怎么做的

分三层，从稳到险：

### 3.1 本进程窗口图标下发（已实现）

入口按钮的图标本来就是本进程 WPF 画的，属于**自绘**而非注入 explorer。为了让 Alt-Tab、任务视图等 shell 表面也拿到同一枚图标，额外做真实 Win32 图标下发：

```
WM_SETICON(ICON_BIG / ICON_SMALL / ICON_SMALL2) + SetClassLongPtr(GCLP_HICON / GCLP_HICONSM)
```

HICON 由当前矢量标记离屏渲染（`RenderTargetBitmap` → PNG → `Bitmap.GetHicon()`），换样式即自动重下发，旧 HICON 调 `DestroyIcon` 释放。

### 3.2 外部文件热注入（已实现，免重启）

优先级：`appsettings.json → TaskbarIconPath` > `<exe目录>\Assets\taskbar-icon.png` > `taskbar-icon.ico` > 内置矢量标记。

`FileSystemWatcher` 监听目标文件，250ms 防抖后重载；日志关键字：

- `icon: 外部注入：taskbar-icon.png`（已接管）
- `icon: 内置矢量标记`（回退）

删除文件立即回退。改图大小建议 256×256 PNG（透明底），运行时按 24px 缩略渲染。

### 3.3 注入 explorer.exe（未实现，可选阶段）

需要原生 DLL + `SetWindowsHookEx`/APC 注入，按 explorer build 适配内部结构，explorer 重启即失效，x86/x64 位宽必须一致。属于另一条技术路线，收益（图标位置更“原生”）与维护成本不成正比，暂不做。

## 4. 切换入口

- 右键入口按钮 → **图标样式**（三选一）/ **重载图标（热注入）**
- `appsettings.json`：
  ```json
  { "TaskbarIconStyle": "Tiles", "TaskbarIconPath": "" }
  ```

## 5. 验证记录

- 旧：深色 44×36 不透明底板 + 白四宫格（截图对比见 `docs/icon-comparison.png`）
- 新：透明底板 + 圆角瓦片，1x 尺寸与开始按钮图标视觉重量一致
- 注入：运行中放入 `publish\Assets\taskbar-icon.png`，2s 内图标替换；删除后 2s 回退

## 6. Z 序：开始菜单 / 搜索 / 全屏应用（实测）

入口按钮是 `WS_EX_TOPMOST | WS_EX_LAYERED` 的顶层叠层窗，因此**默认压在所有普通应用窗口之上**（这是它能贴在任务栏上的前提）。

| 场景 | 实测行为 |
|------|----------|
| 点击开始按钮 | 图标被**开始菜单盖住**（消失），关闭开始菜单后自动回来。开始菜单走 explorer 的 XAML island / DirectComposition 合成层，位置在所有 topmost HWND 之上——`SetWindowPos(HWND_TOPMOST)` 抢不上去，也不该抢。Win32 侧 `IsWindowVisible` 仍为 true，被盖而非被隐藏。 |
| 搜索面板 | 与开始菜单同属 shell 合成层；另加了 CoreWindow + 进程名（`SearchHost/SearchApp/SearchUI`）探测做兜底。 |
| 全屏应用（游戏/视频） | 若不处理，图标会**浮全屏画面上**。已修：`ShellOverlayWatcher` 250ms 轮询，前台窗口铺满整个显示器且进程不是 explorer/自身时，`SWP_HIDEWINDOW` 收起按钮并关闭面板；退出全屏立即恢复。 |

日志关键字：`overlay: Fullscreen suppress=True` / `overlay: None suppress=False`。

实现要点：

- 隐藏用 `SWP_HIDEWINDOW`（保留 WPF 可见状态），恢复用 `SWP_SHOWWINDOW` + 重新定位，避免重新 Show 抢焦点；
- 抑制期间 `Reposition()` 直接返回，防止 1.5s 定时器把按钮又顶回最前；
- 探测失败一律视为 `None`，不会因为异常把按钮永久藏掉。

## 7. 悬停打开的手感（性能实测）

`appsettings.json` 打开 `"PerfLog": true` 后，关键路径耗时会写进桌面日志（`perf:` 前缀）。

实测（2560×1440，面板 1587×974）：

| 环节 | 优化前 | 优化后 |
|------|--------|--------|
| 悬停防抖 `ShowDelayMs` | 280ms | **120ms** |
| `Panel.Show()` 首次 | 281ms | **92ms** |
| 首次首帧 | 470ms | **179ms** |
| `Panel.Show()` 之后每次 | 66ms | **50ms** |
| 打开淡入 | 窗口级 `Opacity` 动画 180ms（整窗每帧重绘 → 掉帧） | 取消，直接可见 |
| 悬停→可见（合计） | ≈ 560ms + 卡顿 | **≈ 210ms，无卡顿** |

改动：

1. **取消窗口级 Opacity 淡入**：WPF 上给大窗口做 `Window.Opacity` 动画会每帧把整棵视觉树重绘并混合，是「卡顿」的主因；关闭侧保留 180ms 淡出（用户正在离开，代价可接受）。
2. **`ShowDelayMs` 280 → 120**，`HideDelayMs` 450 → 320。
3. **`WarmUp()` 真渲染一帧**：原来用 `Opacity=0` 预热，WPF 直接跳过栅格化，所以「第一次真正打开」仍要付 200~300ms 冷渲染。改为把窗口挪到屏幕外（-20000,-20000）、可见状态 `Show()` + `UpdateLayout()` + `Dispatcher.Invoke(Render)` 渲染一帧再 `Hide()`；数据加载完成（`OnInstalledAppsLoaded`）再预热一次，把应用图标列表一起焐热。
4. **`ShowPanel()` 去掉冗余调用**：移除重复的 `ShowWindow(SW_SHOW)`、`SetForegroundWindow`、每次 show 的 `ApplyToolWindow`（`SourceInitialized` 已做过）。
5. **Overlay 轮询 250ms → 400ms + 短路**：前台窗口句柄没变时只做一次 `GetForegroundWindow` 就返回，常态开销从 1~5ms/次降到 ~0。

## 8. 列表虚拟化

原来「全部应用」「目录条目」都是 `ScrollViewer + ItemsControl + WrapPanel`：滚动容器给的是**无限高度**，WPF 只能把全部条目一次实例化。实测这台机器 `installed=360`、分成 27 组，等于每次打开面板都要生成 27 个分组容器 + 360 个磁贴。

改法（分组级虚拟化，保住原视觉）：

1. 新增 `FlatListBoxStyle` / `FlatListBoxItemStyle`：`VirtualizingPanel.IsVirtualizing=True`、`VirtualizationMode=Recycling`、`ScrollUnit=Pixel`、`CanContentScroll=True`，容器模板只留 `ContentPresenter`（没有选中/边框装饰）。
2. `ScrollViewer + ItemsControl` → `ListBox`（`DirectoryItems` / `AppsList`）。分组容器内部仍是 `WrapPanel`（单组条目数有限，不需要再虚拟化）。
3. **应用视图从「一个 ScrollViewer 套三段」改成 Grid 四行**：已固定 `Auto` / 最近使用 `Auto` / 「全部」标题 `Auto` / 列表 `*`。列表必须拿到**确定高度**，否则虚拟化仍然不生效。副作用：已固定、最近使用固定在上方，不再跟随滚动（和 Win11 开始菜单一致）。
4. 字母跳转：虚拟化下 `ItemContainerGenerator.ContainerFromItem` 对未实现的项返回 `null`，改用 `ListBox.ScrollIntoView(target)` 再取容器。

实测（`PerfLog` 打开时打开面板会打一行）：

```
virtualize apps 5/27 groups | dirs 0/0 | vm grouped=27 installed=360
```

即 27 个分组只实例化 5~10 个（视滚动位置而定），未实现的 17~22 个分组不参与布局与渲染。

另外测到一个**与虚拟化无关的老问题**：`ScanInstalledAppsAsync` 逐个 COM 解析开始菜单 `.lnk`，360 个程序要约 35s 才出现在「全部」里。这期间列表是空的（不是绑定问题，日志里 `installed=0`）。下一步可以做：扫描结果加本地缓存（启动先用缓存，后台刷新）、或并行解析。

## 9. 面板配色跟随系统

**原则：XAML 里不再写死任何颜色。** 所有颜色走 `PanelPalette`（[PanelTheme.cs](../../../src/DesktopOrganizer/Services/PanelTheme.cs)），控件一律 `{DynamicResource BrushXxx}`。

### 调色板（关键项）

| 语义 | 深色 | 浅色 |
|------|------|------|
| Surface（面板底） | `#1E1E22` | `#F7F7F9` |
| Raised（卡片/磁贴底/搜索框） | `#2A2A31` | `#FFFFFF` |
| Hover | `#35353E` | `#ECECF1` |
| Rail（侧栏） | `#18181C` | `#EFEFF3` |
| Divider | `#1AFFFFFF` | `#1A000000` |
| TextPrimary | `#F2FFFFFF` | `#1B1B1F` |
| TextSecondary | `#C6FFFFFF` | `#1B1B1F` |
| TextTertiary | `#8EFFFFFF` | `#C01B1B1F` |
| Accent / AccentBright / Soft / Softer | 系统强调色及其派生 | 同上（浅色下加深 12% 保证对比度） |

### 跟随系统的部分

- **明暗**：`HKCU\...\Themes\Personalize\AppsUseLightTheme`；
- **强调色**：`HKCU\Software\Microsoft\Windows\DWM\AccentColor`（字节序 `0xAABBGGRR`），读不到退 `ColorizationColor`，再退内置青绿；
- **刷新**：3s 轮询 + 变化才重设画刷（`App.RefreshTheme`），面板开着也会即时变色；
- **覆盖**：`appsettings.json` → `ThemeMode: System | Light | Dark`；`UseSystemAccent: false` 时用 `ThemeColor` 里的 hex（设置面板里手动选色会自动置 false）。

### 顺带重做的样式细节

- 面板圆角 14 → 16；标题牌 34 → 36；
- 搜索框从「几乎不可见的透明填充」改成 `Raised` 实底 + `OverlayStroke` 边框，圆角 12；
- 三个区块标题（已固定 / 最近使用 / 全部）统一 `SectionHeaderStyle`，分组字母（A/B/#）统一 `GroupLetterStyle`；
- 磁贴：宽 108 → 112、圆角 14、hover 走 `BrushHover` + 细边框（不再是半透明白覆盖）；
- 侧栏 88 → 84；激活项改为 `AccentSofter` 底 + `AccentBright` 图标（原来是强饱和实心块）；
- 滚动条滑块、dropzone、右键菜单底色全部改为主题画刷。

对照截图：[深色](panel-theme-dark.png) / [浅色](panel-theme-light.png)。

### 验收注意

浅色主题下如果发现某些文字偏灰，改的是 `PanelTheme.Create(light: true)` 里对应项的 alpha，不要在 XAML 局部调色——否则深色主题会被带崩。

## 10. 设置窗口也跟随系统

设置窗口原来是自己一套写死颜色（`BgWindow #181818` / `BgCard #242424` / `Danger #F87171`…），现在和面板共用同一份调色板。

- 新增 `ThemeApplier.Apply(root, palette)`（[ThemeApplier.cs](../../../src/DesktopOrganizer/Services/ThemeApplier.cs)）：把面板键（`BrushBg`/`BrushRaised`/`BrushHover`/`BrushRailBg`…）和设置窗口键（`BrushSidebar`/`BrushCard`/`BrushCardHover`/`BrushInput`/`BrushDanger*`）一次性写进目标窗口的 `Resources`；
- `SettingsWindow.ApplyPalette(palette)` 只是转调它；`App.RefreshTheme` 会同时刷新面板和设置窗口（窗口开着时改系统主题也会跟着变）；
- 设置窗口的 19 处写死色值全部映射为语义键（`#0AFFFFFF` → `BrushCardHover`、`#18F87171` → `BrushDangerSoft`、`#FF202020` → `BrushRaised` 等），只保留两个语义色：
  - `#FFC42B1C`：Windows 标题栏关闭按钮悬停红（OS 标准色）；
  - `#FF101010`：强调色按钮悬停时的深色文字。

**校验方式**：写了脚本比对两个窗口里所有 `{DynamicResource X}` 是否都有来源（窗口内定义或 ThemeApplier 覆盖），两侧均通过（各 17 个键，全部有来源）。

离屏渲染验证（不抢前台焦点）：

```
DSH_SELFTEST_SETTINGS=1 DSH_SELFTEST_RENDER=1  →  %TEMP%\settings-{light|dark}.png
```

对照图：[设置·深色](settings-theme-dark.png) / [设置·浅色](settings-theme-light.png)。

## 11. 右键菜单

### 菜单设计

| 目标 | 菜单项 |
|------|--------|
| 应用磁贴（全部应用） | 打开 ｜ 以管理员身份运行 ｜ 在资源管理器中定位 · 复制路径 ｜ **固定到「已固定」/ 从「已固定」移除**（按当前状态变标题）· 添加到快捷启动 |
| 已固定磁贴 | 打开 ｜ 以管理员身份运行 ｜ 定位 · 复制路径 ｜ 从「已固定」移除 · 添加到快捷启动 |
| 最近使用 | 打开 ｜ 定位 · 复制路径 ｜ 固定到「已固定」 · 从最近使用移除 |
| 目录条目 | 打开文件/打开目录（按类型置灰） ｜ 打开所在目录 · 在资源管理器中定位 · 复制路径 |
| 快捷启动 | 打开 ｜ 定位 · 复制路径 ｜ 从快捷启动移除 |
| 面板空白区 | 刷新 ｜ 应用程序 / 目录 / 快捷启动 ｜ 设置… |
| 侧栏自定义目录 | 打开目录 · 复制路径 ｜ 从侧栏移除（原有） |

### 实现要点

- 菜单声明在各自模板里（`Border.ContextMenu`），`DataContext` 绑 `PlacementTarget.DataContext`，一个 `OnItemMenuAction` 用 `MenuItem.Tag`（open/admin/reveal/copyPath/pin/unpin/quick/removeRecent/removeQuick）分发，避免十几个 handler；
- `OnItemMenuOpening` 按 `IsPinnedPath(exePath)` 动态改写「固定/取消固定」的标题与 Tag；
- 新增服务动作：`RunAsAdmin`（`UseShellExecute + Verb=runas`，用户取消 UAC 静默）、`PinPath`/`UnpinPath`/`IsPinnedPath`（按路径固定，供最近使用等无 `InstalledApp` 实体的入口）、`RemoveRecent`；
- VM 侧：`LaunchPath`（按路径启动并记入最近使用）、`PinPath`/`UnpinPath`/`RemoveRecentApp`/`RemoveQuickItem`/`RefreshCurrentView`/`SwitchView`；
- **修正旧行为**：快捷启动磁贴原来右键是「直接删除」（`OnQuickLaunchRightClick` 无确认移除），现在改成正常菜单。

面板不会因为右键而自动收起：`ContextMenuService.ContextMenuOpeningEvent` 已在窗口级监听并置 `IsContextMenuOpen`，自动隐藏判定会等菜单关闭。

### 验证

`DSH_SELFTEST_MENU=1`（配合 `DSH_SELFTEST_OPEN=2`）会让面板自己弹出第一个磁贴的菜单，日志打 `selftest: menu opened`。

对照图：[右键菜单](context-menu.png)。

## 12. 侧栏重设计

### 原来的问题

1. **高亮错位（bug）**：明明在「下载」目录，侧栏高亮的却是「应用程序」。`IsActive` 只在 `SwitchDirectory` 传进来的那个实例上置位，而侧栏绑定的是 VM 里的另一批实例，两批对象靠引用比不出结果。
2. **竖排图标 + 9px 居中标签**：每项占 70px 高、宽度只有 84px，中文被截断（`STM32Cu...`），整列像一堆图钉。
3. **底部两个圆钮**（＋ 和齿轮）各自居中、上下堆叠，与上面列表的间距节奏对不上。
4. **字母索引条 34px 紧贴侧栏**，22×20 的方块密排，和侧栏抢空间、视觉上没有分区。

### 新的结构

| 项 | 旧 | 新 |
|---|---|---|
| 侧栏宽度 | 84 | **128** |
| 条目形态 | 竖排 26px 图标 + 10px 居中文字（高 70） | **横排** 18px 图标 + 12px 左对齐文字（高 34，圆角 8） |
| 区块标题 | 9px 居中「内置」「自定义」 | 10px 左对齐 `RailSectionLabel` |
| 激活态 | 整块 `AccentSoft` 底（视觉过重） | `AccentSofter` 底 + **3px 左侧强调条** + `AccentBright` 图标/文字 |
| 底部操作 | ＋ 与齿轮两个圆钮上下堆 | **两条同规格 pill**「添加目录」「设置」，与列表同宽同圆角 |
| 内置小圆点 | 每个内置项右侧一个点 | 删除（区块标题已表达归属） |
| 字母索引 | 22×20 / 圆角 3 / 10px | 24×22 / 圆角 6 / 10.5px / 行距 1，列宽 40 |
| 长名称 | 直接截断 | `TextTrimming` + `ToolTip` 显示全名 |

### 顺带修掉的两个 bug

- `SyncActiveFlags(id)`：按 **Id** 同步 VM 内置列表、自定义列表、service 列表三处的 `IsActive`，切换目录后高亮必定落在当前目录上；
- `SwitchView()` / `RefreshCurrentView()` 原来调用 `OpenDirectory()` —— 那个是「在资源管理器里打开」，会在桌面上弹文件夹窗口。改走 `SwitchDirectoryCommand`，只切视图。

对照图：[侧栏重设计](rail-redesign.png)。







