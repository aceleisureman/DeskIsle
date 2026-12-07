# DeskIsle · 桌屿

轻量级 Windows 桌面快捷面板，集中访问应用、目录、下载与浏览器书签。

基于 **.NET 8 / WPF** 构建，当前版本为 **1.2.0**。工程与程序集暂沿用 `DesktopOrganizer` 名称。

## 功能

- 任务栏入口与全局快捷键，快速打开或收起面板。
- 应用程序、常用程序、快捷启动及目录分组。
- 下载目录入口与 Chrome 书签浏览、搜索、多配置切换。
- 深浅色主题、配色与面板透明度设置。
- 关于 / 版本页面，展示构建信息、复制版本信息、离线更新日志，并手动检查和下载新版。

![面板预览](docs/panel-theme-light.png)

## 开发环境

- Windows，推荐 Windows 11。
- .NET 8 SDK。
- Visual Studio 2022 或 VS Code（可选）。

```powershell
git clone git@github.com:aceleisureman/DeskIsle.git
cd DeskIsle
dotnet restore DesktopOrganizer.sln
dotnet build DesktopOrganizer.sln -c Debug
dotnet run --project src/DesktopOrganizer/DesktopOrganizer.csproj
```

应用以单实例运行。开发前先从托盘退出已运行的版本。默认全局快捷键为 `Ctrl+Alt+S`，可在设置中修改。

在项目根目录运行以下命令可进入保存后自动重启的开发模式：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File ./开发启动.ps1
```

## 测试

```powershell
dotnet test tests/DesktopOrganizer.Tests/DesktopOrganizer.Tests.csproj -c Release
dotnet run --project tests/DesktopOrganizer.WindowsChecks -c Release -- --about-only artifacts/version-checks
```

第二条命令在 Windows 上检查实际版本页，覆盖独立设置窗口、Dock 内嵌设置、主题切换及窗口布局，并在 `artifacts/version-checks` 输出结果与截图。

## 发布

正式版本从 [GitHub Releases](https://github.com/aceleisureman/DeskIsle/releases/latest) 下载。`master` 推送后自动验证并发布新版本；`dev` 生成开发构建，不更新正式下载入口。发布新版本前须更新根目录版本号和更新日志，详细流程见 [版本管理说明](docs/version-management.md)。

```powershell
dotnet publish src/DesktopOrganizer/DesktopOrganizer.csproj -c Release -r win-x64 --self-contained true -o publish
```

发布后可运行 `publish/DesktopOrganizer.exe`，也可双击根目录的 `启动.bat`。仓库不包含本地 SDK、发布产物和用户配置；源码中的 `appsettings.json` 是默认配置。

MSI 打包及版本维护方式见 [版本管理说明](docs/version-management.md)。版本号在 [Directory.Build.props](Directory.Build.props) 中统一维护，发布记录见 [更新日志](CHANGELOG.md)。

## 目录

- `src/DesktopOrganizer`：WPF 应用、界面与 Windows 服务集成。
- `src/DesktopOrganizer.Core`：可独立测试的核心逻辑。
- `tests/DesktopOrganizer.Tests`：核心逻辑单元测试。
- `tests/DesktopOrganizer.WindowsChecks`：Windows 与 WPF 集成检查。
- `installer`：MSI 构建及验证脚本。
- `docs`：界面预览、设计记录和维护说明。
