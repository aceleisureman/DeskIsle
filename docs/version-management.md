# 版本管理

设置 → **关于 / 版本** 可查看当前程序的版本、文件版本、编译时间、构建模式、目标框架和运行环境，并复制完整版本信息。独立设置窗口与 Dock 内嵌设置共用此页面。

## 维护版本与更新日志

1. 在根目录 `Directory.Build.props` 修改 `Version`，所有项目共用这一版本号。遵循 `主版本.次版本.修订号`，新增功能递增次版本，兼容修复递增修订号。
2. 在根目录 `CHANGELOG.md` 顶部添加版本记录：以 `## 版本 · 日期` 开始，以 `- ` 编写变更。保留历史记录，按新到旧排列。历史日期不详时可省略日期。
3. 重新构建或发布程序。更新日志作为资源内嵌在主程序集内，部署时无需额外分发 Markdown 文件。

编译时间写入程序集元数据 `BuildTimestampUtc`，界面转换为本机时区并显示偏移。它不会随文件复制或安装时间变化。自动化构建可用 `-p:BuildTimestampUtc=2026-12-08T00:00:00.000Z` 指定统一时间，以便重现构建；`-p:Version=1.1.1` 可临时覆盖版本号。

## 构建与验证

在项目根目录执行（环境没有全局 .NET SDK 时，用 `.tools\dotnet\dotnet.exe` 替换 `dotnet`）：

```powershell
dotnet build DesktopOrganizer.sln -c Release
dotnet test tests/DesktopOrganizer.Tests/DesktopOrganizer.Tests.csproj -c Release --no-build
dotnet run --project tests/DesktopOrganizer.WindowsChecks -c Release --no-build -- --about-only artifacts/version-checks
```

`--about-only` 只运行版本信息与设置页验证，生成深浅色截图和检查结果；测试使用禁止保存的设置对象，不改写已有用户设置。

## 发布与打包

```powershell
dotnet publish src/DesktopOrganizer/DesktopOrganizer.csproj -c Release -r win-x64 --self-contained true -o artifacts/release-1.1.0
# 下列脚本使用 PowerShell 7；只创建安装包，不执行安装。
pwsh -File installer/Build-Installer.ps1 -SourceDirectory artifacts/release-1.1.0 -OutputDirectory artifacts/installer-1.1.0
```

安装包从待打包的 EXE 和 DLL 中核对版本，自动设置包名、MSI 产品版本、升级范围和安装界面页脚。兼容保留 `-Version` 参数；显式版本与程序不一致时，在创建输出目录前终止。MSI 采用三段数字版本；预发布后缀（如 `-beta`）须先转为正式版本，`+` 后的构建元数据不参与 MSI 版本比较。

运行根目录 `启动.bat` 会优先启动 `publish` 里的程序。修改源码后，需更新该目录的发布产物才能看到新页面；开发时可直接构建并运行主项目。
