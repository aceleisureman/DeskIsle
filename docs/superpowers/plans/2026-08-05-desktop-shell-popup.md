# 桌面空壳弹出面板 实现计划

> **面向 AI 代理的工作者：** 必需子技能：使用 superpowers:subagent-driven-development（推荐）或 superpowers:executing-plans 逐任务实现此计划。步骤使用复选框（`- [ ]`）语法来跟踪进度。

**目标：** 实现 Win11 开始菜单风格的空壳面板：任务栏开始按钮附近隐形热区 hover 弹出 + 托盘切换，无业务整理功能。

**架构：** Unpackaged WinUI 3 单进程应用。纯逻辑（锚点计算、弹出防抖）与 UI 窗口分离；`TaskbarAnchor` 用 Win32 取任务栏矩形并计算热区/面板坐标；`PopupController` 统一延迟显示/隐藏；`HotZoneWindow` 透明命中、`ShellPanelWindow` 空壳 UI、`TrayService` 常驻与退出。

**技术栈：** .NET 8、WinUI 3（Windows App SDK）、xUnit（逻辑测试）、P/Invoke Win32、H.NotifyIcon.WinUI（或等价托盘库）

**规格来源：** `docs/superpowers/specs/2026-08-05-desktop-shell-popup-design.md`

**说明：** 本仓库当前几乎为空；下列路径均为新建。Git commit 步骤仅在用户明确授权 Git 时执行，否则跳过 commit、保留工作区改动。

---

## 文件结构

| 路径 | 职责 |
|------|------|
| `src/DesktopOrganizer/DesktopOrganizer.csproj` | WinUI 3 主项目（Unpackaged） |
| `src/DesktopOrganizer/App.xaml` / `App.xaml.cs` | 应用入口；启动托盘、热区、控制器 |
| `src/DesktopOrganizer/Constants/UiConstants.cs` | 尺寸、延迟、间隙等常量 |
| `src/DesktopOrganizer/Native/NativeMethods.cs` | Win32 P/Invoke 与 RECT 结构 |
| `src/DesktopOrganizer/Native/WindowChrome.cs` | 无边框、圆角、工具窗、透明命中等窗口样式 |
| `src/DesktopOrganizer/Services/AnchorRects.cs` | 热区/面板矩形 DTO |
| `src/DesktopOrganizer/Services/TaskbarAnchor.cs` | 任务栏探测与坐标计算（可单测核心几何） |
| `src/DesktopOrganizer/Services/PopupController.cs` | 显示/隐藏防抖与状态 |
| `src/DesktopOrganizer/Services/TrayService.cs` | 托盘图标与菜单 |
| `src/DesktopOrganizer/Views/ShellPanelWindow.xaml` / `.xaml.cs` | 空壳主面板 |
| `src/DesktopOrganizer/Views/HotZoneWindow.xaml` / `.xaml.cs` | 隐形热区窗 |
| `src/DesktopOrganizer/Assets/Tray.ico` | 托盘图标（可先用简单 ico） |
| `tests/DesktopOrganizer.Tests/DesktopOrganizer.Tests.csproj` | xUnit 测试项目 |
| `tests/DesktopOrganizer.Tests/TaskbarAnchorTests.cs` | 锚点几何单测 |
| `tests/DesktopOrganizer.Tests/PopupControllerTests.cs` | 弹出控制器单测 |

```text
桌面整理工具/
├── docs/superpowers/...
├── src/DesktopOrganizer/
│   ├── App.xaml(.cs)
│   ├── Constants/UiConstants.cs
│   ├── Native/NativeMethods.cs
│   ├── Native/WindowChrome.cs
│   ├── Services/
│   │   ├── AnchorRects.cs
│   │   ├── TaskbarAnchor.cs
│   │   ├── PopupController.cs
│   │   └── TrayService.cs
│   ├── Views/
│   │   ├── ShellPanelWindow.xaml(.cs)
│   │   └── HotZoneWindow.xaml(.cs)
│   └── Assets/Tray.ico
└── tests/DesktopOrganizer.Tests/
    ├── TaskbarAnchorTests.cs
    └── PopupControllerTests.cs
```

---

### 任务 1：创建解决方案与 Unpackaged WinUI 3 工程

**文件：**
- 创建：`src/DesktopOrganizer/DesktopOrganizer.csproj`
- 创建：`src/DesktopOrganizer/App.xaml`
- 创建：`src/DesktopOrganizer/App.xaml.cs`
- 创建：`src/DesktopOrganizer/Views/MainWindow.xaml`（临时，任务 6 可删或改为不显示）
- 创建：`DesktopOrganizer.sln`
- 创建：`tests/DesktopOrganizer.Tests/DesktopOrganizer.Tests.csproj`

- [ ] **步骤 1：确认本机 SDK**

运行：

```powershell
dotnet --list-sdks
dotnet workload list
```

预期：存在 `.NET 8` SDK。若无 `maui`/`wasm` 等不必纠结；需要 **Windows App SDK** 开发能力。若 `dotnet new winui` 不可用，用 Visual Studio「空白应用、打包的(WinUI3)」模板后改为 unpackaged，或官方 `WindowsAppSDK` 项目模板。

- [ ] **步骤 2：创建主项目（优先 CLI）**

在仓库根目录尝试：

```powershell
dotnet new sln -n DesktopOrganizer
dotnet new winui3 -n DesktopOrganizer -o src/DesktopOrganizer
dotnet sln DesktopOrganizer.sln add src/DesktopOrganizer/DesktopOrganizer.csproj
```

若 `winui3` 模板不存在，则手动创建 `DesktopOrganizer.csproj`：

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net8.0-windows10.0.19041.0</TargetFramework>
    <TargetPlatformMinVersion>10.0.17763.0</TargetPlatformMinVersion>
    <RootNamespace>DesktopOrganizer</RootNamespace>
    <ApplicationManifest>app.manifest</ApplicationManifest>
    <Platforms>x86;x64;ARM64</Platforms>
    <RuntimeIdentifiers>win-x86;win-x64;win-arm64</RuntimeIdentifiers>
    <PublishProfile>win-$(Platform).pubxml</PublishProfile>
    <UseWinUI>true</UseWinUI>
    <WinUISDKReferences>false</WinUISDKReferences>
    <EnableMsixTooling>false</EnableMsixTooling>
    <WindowsPackageType>None</WindowsPackageType>
    <WindowsAppSDKSelfContained>true</WindowsAppSDKSelfContained>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.WindowsAppSDK" Version="1.6.250205002" />
    <PackageReference Include="Microsoft.Windows.SDK.BuildTools" Version="10.0.26100.1742" />
  </ItemGroup>
</Project>
```

并补齐最低 `App.xaml` / `App.xaml.cs` / `app.manifest`（允许 dpiAware）。

- [ ] **步骤 3：创建测试项目**

```powershell
dotnet new xunit -n DesktopOrganizer.Tests -o tests/DesktopOrganizer.Tests -f net8.0
dotnet sln DesktopOrganizer.sln add tests/DesktopOrganizer.Tests/DesktopOrganizer.Tests.csproj
```

将测试项目 `TargetFramework` 改为 `net8.0-windows10.0.19041.0`（与主项目窗口 API 对齐；若仅测纯逻辑可先 `net8.0` 并避免引用 WinUI 类型）。

推荐：**把可单测逻辑放在不依赖 WinUI 控件的类中**，测试项目 `net8.0` + `ProjectReference` 主项目时若拉不进 WinUI，则改为：

- 方案 A：主项目内纯逻辑类 + 测试只引用编译通过的类库  
- 方案 B（本计划采用）：新增 classlib `src/DesktopOrganizer.Core`（net8.0）放 `UiConstants`、`AnchorRects`、`TaskbarAnchor` 几何、`PopupController` 核心；WinUI 项目只引用 Core

**追加文件（采用 B，边界更清晰）：**

| 路径 | 职责 |
|------|------|
| `src/DesktopOrganizer.Core/DesktopOrganizer.Core.csproj` | net8.0 类库 |
| `src/DesktopOrganizer.Core/UiConstants.cs` | 常量 |
| `src/DesktopOrganizer.Core/AnchorRects.cs` | DTO |
| `src/DesktopOrganizer.Core/ITaskbarInfoProvider.cs` | 任务栏原始数据抽象 |
| `src/DesktopOrganizer.Core/TaskbarAnchor.cs` | 纯计算 |
| `src/DesktopOrganizer.Core/PopupController.cs` | 纯状态机 + 可注入时钟/延迟 |

主项目 `DesktopOrganizer` 引用 `DesktopOrganizer.Core`，并实现 `ITaskbarInfoProvider`（Win32）。

```powershell
dotnet new classlib -n DesktopOrganizer.Core -o src/DesktopOrganizer.Core -f net8.0
dotnet sln add src/DesktopOrganizer.Core/DesktopOrganizer.Core.csproj
dotnet add src/DesktopOrganizer/DesktopOrganizer.csproj reference src/DesktopOrganizer.Core/DesktopOrganizer.Core.csproj
dotnet add tests/DesktopOrganizer.Tests/DesktopOrganizer.Tests.csproj reference src/DesktopOrganizer.Core/DesktopOrganizer.Core.csproj
```

- [ ] **步骤 4：编译验证空工程**

```powershell
dotnet build DesktopOrganizer.sln -c Debug
```

预期：Build succeeded。

- [ ] **步骤 5：Commit（仅用户授权 Git 时）**

```powershell
git add DesktopOrganizer.sln src tests
git commit -m "chore: 搭建 WinUI3 与 Core/测试工程骨架"
```

---

### 任务 2：UiConstants 与锚点 DTO / 抽象

**文件：**
- 创建：`src/DesktopOrganizer.Core/UiConstants.cs`
- 创建：`src/DesktopOrganizer.Core/AnchorRects.cs`
- 创建：`src/DesktopOrganizer.Core/ITaskbarInfoProvider.cs`
- 创建：`src/DesktopOrganizer.Core/TaskbarSnapshot.cs`

- [ ] **步骤 1：写入常量与类型**

`UiConstants.cs`：

```csharp
namespace DesktopOrganizer.Core;

public static class UiConstants
{
    public const int PanelWidth = 640;
    public const int PanelHeight = 720;
    public const int HotZoneWidth = 100;
    public const int HotZoneHeight = 10;
    public const int PanelScreenMargin = 8;
    public const int PanelTaskbarGap = 2;
    public const int ShowDelayMs = 250;
    public const int HideDelayMs = 400;
    public const int AnimationMs = 200;
}
```

`TaskbarSnapshot.cs`：

```csharp
namespace DesktopOrganizer.Core;

public readonly record struct ScreenRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public int CenterX => Left + Width / 2;
}

/// <summary>单屏任务栏与开始按钮估算区域（屏幕像素）。</summary>
public sealed class TaskbarSnapshot
{
    public required ScreenRect Taskbar { get; init; }
    /// <summary>开始按钮大致矩形；若未知可用任务栏左侧一块估算。</summary>
    public required ScreenRect StartButton { get; init; }
    public required ScreenRect WorkArea { get; init; }
}
```

`AnchorRects.cs`：

```csharp
namespace DesktopOrganizer.Core;

public sealed class AnchorRects
{
    public required ScreenRect HotZone { get; init; }
    public required ScreenRect Panel { get; init; }
}
```

`ITaskbarInfoProvider.cs`：

```csharp
namespace DesktopOrganizer.Core;

public interface ITaskbarInfoProvider
{
    /// <summary>根据光标所在屏返回任务栏快照；失败返回 null。</summary>
    TaskbarSnapshot? TryGetSnapshot();
}
```

- [ ] **步骤 2：编译 Core**

```powershell
dotnet build src/DesktopOrganizer.Core/DesktopOrganizer.Core.csproj
```

预期：成功。

- [ ] **步骤 3：Commit（授权后）**

```powershell
git add src/DesktopOrganizer.Core
git commit -m "feat: 添加 UI 常量与任务栏锚点 DTO"
```

---

### 任务 3：TaskbarAnchor 纯计算（TDD）

**文件：**
- 创建：`src/DesktopOrganizer.Core/TaskbarAnchor.cs`
- 创建：`tests/DesktopOrganizer.Tests/TaskbarAnchorTests.cs`

- [ ] **步骤 1：编写失败的测试**

`TaskbarAnchorTests.cs`：

```csharp
using DesktopOrganizer.Core;
using Xunit;

namespace DesktopOrganizer.Tests;

public class TaskbarAnchorTests
{
    private static TaskbarSnapshot BottomBar() => new()
    {
        // 1920x1080，底栏 40px，开始约在左侧
        Taskbar = new ScreenRect(0, 1040, 1920, 1080),
        StartButton = new ScreenRect(12, 1044, 60, 1076),
        WorkArea = new ScreenRect(0, 0, 1920, 1040),
    };

    [Fact]
    public void Compute_PlacesPanelAboveTaskbar_CenteredOnStart()
    {
        var anchor = new TaskbarAnchor();
        var result = anchor.Compute(BottomBar());

        Assert.Equal(UiConstants.PanelWidth, result.Panel.Width);
        Assert.Equal(UiConstants.PanelHeight, result.Panel.Height);
        // 底边贴近任务栏顶
        Assert.Equal(1040 - UiConstants.PanelTaskbarGap, result.Panel.Bottom);
        // 水平以开始中心对齐
        var startCx = BottomBar().StartButton.CenterX;
        Assert.Equal(startCx, result.Panel.CenterX);
    }

    [Fact]
    public void Compute_HotZone_AboveTaskbar_NearStart()
    {
        var result = new TaskbarAnchor().Compute(BottomBar());
        Assert.Equal(UiConstants.HotZoneWidth, result.HotZone.Width);
        Assert.Equal(UiConstants.HotZoneHeight, result.HotZone.Height);
        Assert.Equal(1040 - UiConstants.HotZoneHeight, result.HotZone.Top);
        Assert.Equal(BottomBar().StartButton.CenterX, result.HotZone.CenterX);
    }

    [Fact]
    public void Compute_ClampsPanel_WhenWouldOverflowLeft()
    {
        var snap = new TaskbarSnapshot
        {
            Taskbar = new ScreenRect(0, 1040, 800, 1080),
            StartButton = new ScreenRect(0, 1044, 40, 1076),
            WorkArea = new ScreenRect(0, 0, 800, 1040),
        };
        var panel = new TaskbarAnchor().Compute(snap).Panel;
        Assert.Equal(UiConstants.PanelScreenMargin, panel.Left);
    }
}
```

- [ ] **步骤 2：运行测试确认失败**

```powershell
dotnet test tests/DesktopOrganizer.Tests/DesktopOrganizer.Tests.csproj --filter TaskbarAnchorTests
```

预期：FAIL（类型或方法不存在）。

- [ ] **步骤 3：实现 TaskbarAnchor**

```csharp
namespace DesktopOrganizer.Core;

public sealed class TaskbarAnchor
{
    public AnchorRects Compute(TaskbarSnapshot snap)
    {
        var startCx = snap.StartButton.CenterX;
        var taskbarTop = snap.Taskbar.Top;

        var hotLeft = startCx - UiConstants.HotZoneWidth / 2;
        var hotTop = taskbarTop - UiConstants.HotZoneHeight;
        var hot = new ScreenRect(
            hotLeft,
            hotTop,
            hotLeft + UiConstants.HotZoneWidth,
            hotTop + UiConstants.HotZoneHeight);

        var panelBottom = taskbarTop - UiConstants.PanelTaskbarGap;
        var panelTop = panelBottom - UiConstants.PanelHeight;
        var panelLeft = startCx - UiConstants.PanelWidth / 2;
        var panelRight = panelLeft + UiConstants.PanelWidth;

        // 夹紧到工作区
        var minL = snap.WorkArea.Left + UiConstants.PanelScreenMargin;
        var maxR = snap.WorkArea.Right - UiConstants.PanelScreenMargin;
        if (panelRight - panelLeft > maxR - minL)
        {
            panelLeft = minL;
            panelRight = maxR;
        }
        else
        {
            if (panelLeft < minL)
            {
                panelLeft = minL;
                panelRight = panelLeft + UiConstants.PanelWidth;
            }
            if (panelRight > maxR)
            {
                panelRight = maxR;
                panelLeft = panelRight - UiConstants.PanelWidth;
            }
        }

        if (panelTop < snap.WorkArea.Top + UiConstants.PanelScreenMargin)
            panelTop = snap.WorkArea.Top + UiConstants.PanelScreenMargin;

        var panel = new ScreenRect(panelLeft, panelTop, panelRight, panelTop + UiConstants.PanelHeight);

        return new AnchorRects { HotZone = hot, Panel = panel };
    }

    public AnchorRects? TryCompute(ITaskbarInfoProvider provider)
    {
        var snap = provider.TryGetSnapshot();
        return snap is null ? null : Compute(snap);
    }
}
```

- [ ] **步骤 4：运行测试确认通过**

```powershell
dotnet test tests/DesktopOrganizer.Tests/DesktopOrganizer.Tests.csproj --filter TaskbarAnchorTests
```

预期：全部 PASS。

- [ ] **步骤 5：Commit（授权后）**

```powershell
git add src/DesktopOrganizer.Core/TaskbarAnchor.cs tests/DesktopOrganizer.Tests/TaskbarAnchorTests.cs
git commit -m "feat: 实现任务栏锚点几何计算与单测"
```

---

### 任务 4：PopupController 防抖状态机（TDD）

**文件：**
- 创建：`src/DesktopOrganizer.Core/IDelayScheduler.cs`
- 创建：`src/DesktopOrganizer.Core/PopupController.cs`
- 创建：`tests/DesktopOrganizer.Tests/PopupControllerTests.cs`
- 创建：`tests/DesktopOrganizer.Tests/FakeDelayScheduler.cs`

- [ ] **步骤 1：定义调度抽象与失败测试**

`IDelayScheduler.cs`：

```csharp
namespace DesktopOrganizer.Core;

public interface IDelayScheduler
{
    /// <summary>取消同 key 的前一次延迟，并在 delayMs 后执行 action（若未被再次取消）。</summary>
    void Debounce(string key, int delayMs, Action action);
    void Cancel(string key);
    void CancelAll();
}
```

`FakeDelayScheduler.cs`（测试用，立即登记、手动 flush）：

```csharp
namespace DesktopOrganizer.Tests;

public sealed class FakeDelayScheduler : DesktopOrganizer.Core.IDelayScheduler
{
    private readonly Dictionary<string, (int delay, Action action)> _pending = new();

    public void Debounce(string key, int delayMs, Action action) => _pending[key] = (delayMs, action);
    public void Cancel(string key) => _pending.Remove(key);
    public void CancelAll() => _pending.Clear();
    public bool Has(string key) => _pending.ContainsKey(key);
    public void Flush(string key)
    {
        if (_pending.Remove(key, out var item)) item.action();
    }
}
```

`PopupControllerTests.cs`：

```csharp
using DesktopOrganizer.Core;
using Xunit;

namespace DesktopOrganizer.Tests;

public class PopupControllerTests
{
    [Fact]
    public void PointerEnterHotZone_AfterShowDelay_Opens()
    {
        var fake = new FakeDelayScheduler();
        var openCount = 0;
        var closeCount = 0;
        var c = new PopupController(fake, () => openCount++, () => closeCount++);

        c.OnHotZoneEnter();
        Assert.Equal(0, openCount);
        fake.Flush("show");
        Assert.Equal(1, openCount);
        Assert.True(c.IsOpen);
    }

    [Fact]
    public void LeaveBoth_AfterHideDelay_Closes()
    {
        var fake = new FakeDelayScheduler();
        var c = new PopupController(fake, () => { }, () => { });
        c.OnHotZoneEnter();
        fake.Flush("show");
        c.OnHotZoneLeave();
        c.OnPanelLeave();
        Assert.True(c.IsOpen);
        fake.Flush("hide");
        Assert.False(c.IsOpen);
    }

    [Fact]
    public void EnterPanel_CancelsHide()
    {
        var fake = new FakeDelayScheduler();
        var c = new PopupController(fake, () => { }, () => { });
        c.OnHotZoneEnter();
        fake.Flush("show");
        c.OnHotZoneLeave();
        Assert.True(fake.Has("hide"));
        c.OnPanelEnter();
        Assert.False(fake.Has("hide"));
        Assert.True(c.IsOpen);
    }

    [Fact]
    public void Toggle_FromTray_OpensAndClosesImmediately()
    {
        var fake = new FakeDelayScheduler();
        var c = new PopupController(fake, () => { }, () => { });
        c.Toggle();
        Assert.True(c.IsOpen);
        c.Toggle();
        Assert.False(c.IsOpen);
    }

    [Fact]
    public void RequestCloseImmediate_ClosesAndCancelsPending()
    {
        var fake = new FakeDelayScheduler();
        var c = new PopupController(fake, () => { }, () => { });
        c.OnHotZoneEnter();
        c.RequestCloseImmediate();
        Assert.False(c.IsOpen);
        Assert.False(fake.Has("show"));
    }
}
```

- [ ] **步骤 2：运行测试确认失败**

```powershell
dotnet test tests/DesktopOrganizer.Tests --filter PopupControllerTests
```

预期：FAIL。

- [ ] **步骤 3：实现 PopupController**

```csharp
namespace DesktopOrganizer.Core;

public sealed class PopupController
{
    private readonly IDelayScheduler _scheduler;
    private readonly Action _open;
    private readonly Action _close;
    private bool _pointerInHotZone;
    private bool _pointerInPanel;

    public bool IsOpen { get; private set; }

    public PopupController(IDelayScheduler scheduler, Action open, Action close)
    {
        _scheduler = scheduler;
        _open = open;
        _close = close;
    }

    public void OnHotZoneEnter()
    {
        _pointerInHotZone = true;
        _scheduler.Cancel("hide");
        if (!IsOpen)
            _scheduler.Debounce("show", UiConstants.ShowDelayMs, OpenCore);
    }

    public void OnHotZoneLeave()
    {
        _pointerInHotZone = false;
        ScheduleHideIfNeeded();
    }

    public void OnPanelEnter()
    {
        _pointerInPanel = true;
        _scheduler.Cancel("hide");
    }

    public void OnPanelLeave()
    {
        _pointerInPanel = false;
        ScheduleHideIfNeeded();
    }

    public void Toggle()
    {
        if (IsOpen) RequestCloseImmediate();
        else OpenCore();
    }

    public void RequestCloseImmediate()
    {
        _scheduler.CancelAll();
        if (!IsOpen) return;
        IsOpen = false;
        _close();
    }

    private void ScheduleHideIfNeeded()
    {
        if (_pointerInHotZone || _pointerInPanel) return;
        _scheduler.Cancel("show");
        if (IsOpen)
            _scheduler.Debounce("hide", UiConstants.HideDelayMs, () =>
            {
                if (_pointerInHotZone || _pointerInPanel) return;
                RequestCloseImmediate();
            });
    }

    private void OpenCore()
    {
        _scheduler.Cancel("hide");
        if (IsOpen) return;
        IsOpen = true;
        _open();
    }
}
```

- [ ] **步骤 4：测试通过**

```powershell
dotnet test tests/DesktopOrganizer.Tests --filter PopupControllerTests
```

预期：PASS。

- [ ] **步骤 5：实现生产用 `DispatcherQueueDelayScheduler`（主项目）**

创建 `src/DesktopOrganizer/Services/DispatcherQueueDelayScheduler.cs`：用 `DispatcherQueueTimer` 或 `Task.Delay` + `CancellationTokenSource` 字典实现 `IDelayScheduler`（必须在 UI 线程回调）。实现后不强制单测（已用 Fake 覆盖逻辑）。

- [ ] **步骤 6：Commit（授权后）**

```powershell
git add src/DesktopOrganizer.Core/PopupController.cs src/DesktopOrganizer.Core/IDelayScheduler.cs src/DesktopOrganizer/Services/DispatcherQueueDelayScheduler.cs tests/DesktopOrganizer.Tests
git commit -m "feat: 弹出面板防抖控制器与单测"
```

---

### 任务 5：Win32 任务栏探测

**文件：**
- 创建：`src/DesktopOrganizer/Native/NativeMethods.cs`
- 创建：`src/DesktopOrganizer/Services/Win32TaskbarInfoProvider.cs`

- [ ] **步骤 1：P/Invoke 最小集**

`NativeMethods.cs` 需包含：

- `FindWindow("Shell_TrayWnd", null)`
- `FindWindowEx`（可选找开始按钮；Win11 可能找不到稳定类名）
- `GetWindowRect`
- `MonitorFromPoint` / `GetMonitorInfo`（多屏工作区）
- `GetCursorPos`
- `SHAppBarMessage(ABM_GETTASKBARPOS)`（优先用 AppBar 数据）

开始按钮矩形：**优先** 尝试常见子窗口；失败则用规格降级——任务栏左侧固定宽度估算（例如 taskbar 左 + 8 到 + 56 像素，高度为任务栏高度内边距）。

- [ ] **步骤 2：实现 `Win32TaskbarInfoProvider : ITaskbarInfoProvider`**

```csharp
// 伪代码要点
public TaskbarSnapshot? TryGetSnapshot()
{
    if (!GetCursorPos(out var pt)) return null;
    // 用 SHAppBarMessage 或 Shell_TrayWnd 取任务栏 RECT
    // WorkArea: MonitorFromPoint + GetMonitorInfo.rcWork
    // StartButton: TryFindStartButtonRect() ?? EstimateStart(taskbarRect)
    return new TaskbarSnapshot { ... };
}
```

- [ ] **步骤 3：手动验证辅助（临时）**

在调试输出中 `Debug.WriteLine` 打印 snapshot 与 `TaskbarAnchor.Compute` 结果；运行一次应用（任务 7 之后）确认坐标合理。本任务仅保证 `dotnet build` 通过。

```powershell
dotnet build src/DesktopOrganizer/DesktopOrganizer.csproj
```

- [ ] **步骤 4：Commit（授权后）**

```powershell
git add src/DesktopOrganizer/Native src/DesktopOrganizer/Services/Win32TaskbarInfoProvider.cs
git commit -m "feat: Win32 任务栏与工作区探测"
```

---

### 任务 6：ShellPanelWindow 空壳 UI

**文件：**
- 创建：`src/DesktopOrganizer/Views/ShellPanelWindow.xaml`
- 创建：`src/DesktopOrganizer/Views/ShellPanelWindow.xaml.cs`
- 创建：`src/DesktopOrganizer/Native/WindowChrome.cs`

- [ ] **步骤 1：XAML 空壳（无右侧栏）**

布局要求（规格 §5）：

1. 顶部：只读/禁用搜索框样式，占位「搜索应用、设置和文档」  
2. 「已固定」+ `ItemsRepeater`/`GridView` 静态 8～16 个占位项（Emoji 或 Segoe 图标 + 假名）  
3. 「最近使用」+ 3～6 行占位  
4. 「全部」+ 少量占位  
5. 底栏：左侧「桌面整理」，右侧 Settings 图标（Click 可空）  
6. 根：`Background` 使用 WinUI 主题刷；窗口启用 Mica：

```csharp
// ShellPanelWindow 构造后
SystemBackdrop = new MicaBackdrop();
ExtendsContentIntoTitleBar = true;
// 无标题栏拖拽需求则可隐藏标题区域
```

窗口客户区逻辑尺寸对应 640×720；用 `AppWindow.ResizeClient` / `MoveAndResize`。

- [ ] **步骤 2：WindowChrome**

`WindowChrome.ApplyShellPanel(Window w)`：

- 去掉厚边框（WinUI 已较扁平）  
- `AppWindow.TitleBar` 进一步定制或全隐藏  
- 通过 Win32 `GWL_EXSTYLE` 增加 `WS_EX_TOOLWINDOW`，去掉 `WS_EX_APPWINDOW`，避免任务栏按钮  
- 可选：`DWM` 圆角 `DWMWA_WINDOW_CORNER_PREFERENCE = 2` (round)  
- 显示时 `AppWindow.IsShownInSwitchers = false`

- [ ] **步骤 3：事件出口**

`ShellPanelWindow` 公开：

```csharp
public event Action? PointerEnteredPanel;
public event Action? PointerExitedPanel;
public event Action? EscapePressed;
public event Action? DeactivatedOrClickedAway; // 若能做
```

在根 `Grid` 上 `PointerEntered` / `PointerExited`；`PreviewKeyDown` 处理 Esc。

- [ ] **步骤 4：定位 API**

```csharp
public void MoveTo(ScreenRect panelPx)
{
    // 注意 WinUI 逻辑像素与屏幕像素：用 AppWindow + 显示器 Dpi
    // XamlRoot.RasterizationScale
}
public void SetPanelVisible(bool visible) { /* Activate/Hide + 可选 Storyboard 透明度 */ }
```

第一版动画：可用 `Opacity` 0→1 简单 storyboard；位移动画可选。

- [ ] **步骤 5：编译**

```powershell
dotnet build src/DesktopOrganizer/DesktopOrganizer.csproj
```

- [ ] **步骤 6：Commit（授权后）**

```powershell
git add src/DesktopOrganizer/Views/ShellPanelWindow.* src/DesktopOrganizer/Native/WindowChrome.cs
git commit -m "feat: 开始菜单风格空壳面板窗口"
```

---

### 任务 7：HotZoneWindow 隐形热区

**文件：**
- 创建：`src/DesktopOrganizer/Views/HotZoneWindow.xaml`
- 创建：`src/DesktopOrganizer/Views/HotZoneWindow.xaml.cs`

- [ ] **步骤 1：透明命中窗**

- 窗口尺寸约 100×10；`Background="Transparent"`  
- Win32：`WS_EX_LAYERED` | `WS_EX_TOOLWINDOW` | `WS_EX_NOACTIVATE`（尽量不抢焦点）  
- **不要** `WS_EX_TRANSPARENT`（会点透导致收不到 hover）  
- `IsHitTestVisible=true`  
- 永远不显示在任务栏 / Alt-Tab  

- [ ] **步骤 2：事件**

```csharp
public event Action? PointerEnteredHotZone;
public event Action? PointerExitedHotZone;
```

- [ ] **步骤 3：`MoveTo(ScreenRect hotZonePx)` + 常驻 Show（可 0 尺寸隐藏时移出屏外，但第一版保持正确热区位置）**

注意：热区需在面板隐藏时仍存在；面板打开时热区仍可保留。

- [ ] **步骤 4：编译**

```powershell
dotnet build src/DesktopOrganizer/DesktopOrganizer.csproj
```

- [ ] **步骤 5：Commit（授权后）**

```powershell
git add src/DesktopOrganizer/Views/HotZoneWindow.*
git commit -m "feat: 任务栏附近隐形热区窗口"
```

---

### 任务 8：TrayService 托盘

**文件：**
- 创建：`src/DesktopOrganizer/Services/TrayService.cs`
- 创建：`src/DesktopOrganizer/Assets/Tray.ico`
- 修改：`DesktopOrganizer.csproj`（嵌入/内容复制 ico，包引用）

- [ ] **步骤 1：添加包**

```powershell
dotnet add src/DesktopOrganizer/DesktopOrganizer.csproj package H.NotifyIcon.WinUI
```

（若包版本冲突，改用 `H.NotifyIcon` 文档推荐的 WinUI 用法；备选 Win32 `Shell_NotifyIcon`。）

- [ ] **步骤 2：实现 TrayService**

```csharp
public sealed class TrayService : IDisposable
{
    public event Action? ShowClicked;
    public event Action? ExitClicked;
    public event Action? LeftClickToggle;

    public void Initialize() { /* 创建 TaskbarIcon，左键 LeftClickToggle，右键菜单 显示/退出 */ }
    public void Dispose() { }
}
```

- [ ] **步骤 3：准备图标**

使用任意 16/32 简易 `.ico` 放入 `Assets/Tray.ico`（可用系统绘制或从开源图标导出）。`csproj`：

```xml
<Content Include="Assets\Tray.ico" CopyToOutputDirectory="PreserveNewest" />
```

- [ ] **步骤 4：Commit（授权后）**

```powershell
git add src/DesktopOrganizer/Services/TrayService.cs src/DesktopOrganizer/Assets
git commit -m "feat: 系统托盘入口与退出菜单"
```

---

### 任务 9：App 组装与主流程

**文件：**
- 修改：`src/DesktopOrganizer/App.xaml.cs`
- 删除或停用默认 `MainWindow` 的任务栏大窗（避免启动闪一个白窗）

- [ ] **步骤 1：启动逻辑**

```csharp
// App.OnLaunched 要点
var provider = new Win32TaskbarInfoProvider();
var anchor = new TaskbarAnchor();
var panel = new ShellPanelWindow();
var hot = new HotZoneWindow();
var scheduler = new DispatcherQueueDelayScheduler(DispatcherQueue.GetForCurrentThread());

void Reposition()
{
    var rects = anchor.TryCompute(provider);
    if (rects is null) { /* 退化：主屏底边中央偏左，用固定 ScreenRect */ return; }
    hot.MoveTo(rects.HotZone);
    panel.MoveTo(rects.Panel);
}

var controller = new PopupController(scheduler,
    open: () => { Reposition(); panel.SetPanelVisible(true); },
    close: () => panel.SetPanelVisible(false));

hot.PointerEnteredHotZone += () => { Reposition(); controller.OnHotZoneEnter(); };
hot.PointerExitedHotZone += () => controller.OnHotZoneLeave();
panel.PointerEnteredPanel += () => controller.OnPanelEnter();
panel.PointerExitedPanel += () => controller.OnPanelLeave();
panel.EscapePressed += () => controller.RequestCloseImmediate();

var tray = new TrayService();
tray.LeftClickToggle += () => { Reposition(); controller.Toggle(); };
tray.ShowClicked += () => { Reposition(); if (!controller.IsOpen) controller.Toggle(); };
tray.ExitClicked += () => { tray.Dispose(); Application.Current.Exit(); };
tray.Initialize();

Reposition();
hot.Show(); // 热区常驻
// 不要 Show 默认 MainWindow；若模板强制，则立即 Hide 并 ToolWindow 化
```

- [ ] **步骤 2：处理 DPI / 显示设置变化（最小）**

可选：定时每 2s 仅当热区未交互时 `Reposition()`，或监听 `DisplayChanged`。第一版可用 **每次 Enter 热区前 Reposition** 满足规格。

- [ ] **步骤 3：运行应用（实现阶段执行）**

```powershell
dotnet build src/DesktopOrganizer/DesktopOrganizer.csproj -c Debug
# 按项目输出路径运行 exe，例如：
# .\src\DesktopOrganizer\bin\Debug\net8.0-windows10.0.19041.0\DesktopOrganizer.exe
```

- [ ] **步骤 4：Commit（授权后）**

```powershell
git add src/DesktopOrganizer/App.xaml.cs
git commit -m "feat: 组装热区、面板与托盘弹出流程"
```

---

### 任务 10：规格测试清单手工验收

对照规格 §9：

| 编号 | 步骤 | 期望 |
|------|------|------|
| T1 | 鼠标缓慢移入热区 | ~250ms 后面板出现 |
| T2 | 快速划过热区 | 不闪或几乎不闪 |
| T3 | 热区→面板 | 保持显示 |
| T4 | 移出二者 | ~400ms 关闭 |
| T5 | Esc | 立即关闭 |
| T6 | 托盘左键 | 切换显隐，位置正确 |
| T7 | 托盘退出 | 进程结束 |
| T8 | 系统开始 | 仍可用 |
| T9 | 副屏（若有） | 跟光标屏 |
| T10 | 深色外观 | 接近开始菜单主栏 |

- [ ] **步骤 1：跑完全部单元测试**

```powershell
dotnet test DesktopOrganizer.sln
```

预期：全部 PASS。

- [ ] **步骤 2：手工勾选 T1–T10**，问题记入实现备注；锚点偏差优先调 `Win32TaskbarInfoProvider` 估算，不改 Controllers 协议。

- [ ] **步骤 3：最终 Commit（授权后）**

```powershell
git add -A
git commit -m "feat: 完成第一版空壳弹出面板"
```

---

## 规格覆盖对照

| 规格章节 | 对应任务 |
|----------|----------|
| §2 双开 + 无右侧栏 + 隐形热区 + WinUI3 | 任务 6–9 |
| §3 技术栈 | 任务 1 |
| §4.1 延迟与 Esc/托盘 | 任务 4、8、9 |
| §4.2 热区尺寸与避让 | 任务 3、5、7 |
| §4.3 面板样式与锚点 | 任务 3、6 |
| §5 空壳 UI 无右侧栏 | 任务 6 |
| §6 模块划分 | 文件结构 + 全任务 |
| §7 降级 | 任务 5、9 `Reposition` 退化分支 |
| §8 不做项 | 全任务 YAGNI，无整理/搜索逻辑 |
| §9 测试清单 | 任务 3、4、10 |

---

## 自检

| 检查 | 结果 |
|------|------|
| 占位符 | 无「TODO 自行补充」；托盘包名若还原失败已写 Win32 备选 |
| 类型名 | `TaskbarSnapshot` / `AnchorRects` / `PopupController` / `IDelayScheduler` 前后一致 |
| TDD | 锚点与弹出控制器先测后实现 |
| Commit | 标明需用户授权，符合仓库纪律 |

---

## 风险与注意

1. **Win11 开始按钮类名不稳定** → 必须有左侧估算降级。  
2. **NOACTIVATE 热区** 可能影响 Pointer 事件 → 若收不到 Enter，去掉 `WS_EX_NOACTIVATE` 并接受轻微激活。  
3. **Unpackaged WinUI** 依赖 Windows App SDK 运行时 → `WindowsAppSDKSelfContained` 降低用户机缺失问题。  
4. **多窗口 DPI** → `MoveTo` 必须用 AppWindow 像素 API，避免 XAML 单位混用。  

---

## 执行交接

计划已保存到 `docs/superpowers/plans/2026-08-05-desktop-shell-popup.md`。

**两种执行方式：**

1. **子代理驱动（推荐）** — 每任务独立实现与审查，适合按任务推进  
2. **内联执行** — 当前会话按计划连续做，设检查点  

你更想用哪一种？若暂时不实现，也可以先只保留计划与规格。

**再次提醒（你的规则）：** 未明确授权前，不会自动：编译/运行、Git 提交、安装全局 workload。你回复例如 **「开始实现」** 并选择执行方式后，再动手写代码。
