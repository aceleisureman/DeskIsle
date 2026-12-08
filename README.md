# DeskIsle · 桌屿

轻量级 Windows 桌面快捷面板，集中访问应用、目录、下载与浏览器书签。

基于 **.NET 8 / WPF** 构建，当前版本为 **1.4.1**。工程与程序集暂沿用 `DesktopOrganizer` 名称。

## 功能

- 任务栏入口与独立的主面板、快捷启动全局快捷键。
- 应用程序、常用程序、快捷启动及目录分组。
- 主程序应用列表与快捷窗口支持中文、全拼和首字母搜索，例如 `taobao` / `tb`。
- 下载目录入口与 Chrome 书签浏览、搜索、多配置切换。
- 深浅色主题、配色与面板透明度设置。
- 内置 Noto Sans SC 字体，统一控件样式与文字显示。
- 关于与更新页面，展示构建信息、复制版本信息、离线更新日志，并支持手动检查新版、下载校验、安装更新和重启。

![面板预览](docs/panel-theme-light.png)

## 开发环境

- Windows，推荐 Windows 11。
- .NET 10 SDK（由 `global.json` 选择 10.0.400 或更高的 10.0 功能带），以及 .NET 8 Desktop Runtime。
- 支持所选 SDK 的 Visual Studio 或 VS Code（可选）。

```powershell
git clone git@github.com:aceleisureman/DeskIsle.git
cd DeskIsle
dotnet restore DesktopOrganizer.sln
dotnet build DesktopOrganizer.sln -c Debug
dotnet run --project src/DesktopOrganizer/DesktopOrganizer.csproj
```

应用以单实例运行。开发前先从托盘退出已运行的版本。默认主面板快捷键为 `Ctrl+Alt+D`，快捷启动为 `Ctrl+Alt+S`，均可在设置中修改。

在项目根目录运行以下命令可进入保存后自动重启的开发模式：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File ./开发启动.ps1
```

## 测试

```powershell
dotnet test tests/DesktopOrganizer.Tests/DesktopOrganizer.Tests.csproj -c Release
dotnet run --project tests/DesktopOrganizer.WindowsChecks -c Release -- --settings-only artifacts/settings-checks
dotnet run --project tests/DesktopOrganizer.WindowsChecks -c Release -- --about-only artifacts/version-checks

dotnet run --project tests/DesktopOrganizer.WindowsChecks -c Release -- --search-only artifacts/search-checks
```

第二条命令隔离检查用户配置目录的首次保存、旧配置迁移和备份恢复，不触碰真实用户配置。第三条命令在 Windows 上检查实际版本页，覆盖独立设置窗口、Dock 内嵌设置、主题切换及窗口布局，并在 `artifacts/version-checks` 输出结果与截图。
第四条命令检查主程序与快捷窗口的拼音搜索、首字母、混合名称、分组与常用程序分页。

## 发布

正式版本从 [GitHub Releases](https://github.com/aceleisureman/DeskIsle/releases/latest) 下载。`master` 推送后自动验证并发布新版本；`dev` 生成开发构建，不更新正式下载入口。发布新版本前须更新根目录版本号和更新日志，详细流程见 [版本管理说明](docs/version-management.md)。

从 v1.3.0 / v1.4.0 升级时，请先退出程序，再手动运行新版 MSI 安装包一次。这两个旧版本内嵌的更新助手存在安装包校验误判，v1.4.1 已修复；重复点击旧版本的“下载并安装”无法替换旧助手。

```powershell
dotnet publish src/DesktopOrganizer/DesktopOrganizer.csproj -c Release -r win-x64 --self-contained true -o publish
```

发布后可运行 `publish/DesktopOrganizer.exe`，也可双击根目录的 `启动.bat`。仓库不包含本地 SDK、发布产物和用户配置；源码中的 `appsettings.json` 是默认配置。

用户设置统一保存在 `%APPDATA%\DesktopOrganizer\appsettings.json`（当前 Windows 用户的 `AppData\Roaming` 目录），备份保存在同目录的 `appsettings.json.bak`。首次启动时，若用户目录尚无配置及备份，会自动读取并迁移程序目录中的旧配置，原文件保留；后续修改只写入用户目录，移动程序或升级时可继续使用已有设置。

MSI 打包及版本维护方式见 [版本管理说明](docs/version-management.md)。版本号在 [Directory.Build.props](Directory.Build.props) 中统一维护，发布记录见 [更新日志](CHANGELOG.md)。

## 目录

- `src/DesktopOrganizer`：WPF 应用、界面与 Windows 服务集成。
- `src/DesktopOrganizer.Core`：可独立测试的核心逻辑。
- `tests/DesktopOrganizer.Tests`：核心逻辑单元测试。
- `tests/DesktopOrganizer.WindowsChecks`：Windows 与 WPF 集成检查。
- `installer`：MSI 构建及验证脚本。
- `docs`：界面预览、设计记录和维护说明。
