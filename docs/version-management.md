# 版本管理

设置 → **关于 / 版本** 可查看当前程序的版本、文件版本、编译时间、构建模式、目标框架和运行环境，并复制完整版本信息。独立设置窗口与 Dock 内嵌设置共用此页面。

## GitHub 分支与发布

仓库为 [aceleisureman/DeskIsle](https://github.com/aceleisureman/DeskIsle)。

| 分支或事件 | 自动执行 | 产物位置 |
|---|---|---|
| `dev` 推送 | Release 构建、Core 测试、Windows x64 打包 | Actions 构建产物，保留 14 天 |
| 合入 `master` | 同上，并自动发布尚未发布的新版本 | GitHub Releases，正式更新入口 |
| 面向 `master/dev` 的 Pull Request | 构建、测试、打包 | Actions，不发布正式版本 |
| 手动运行工作流 | 验证与打包；选中 `master` 时可继续未完成的发布 | Actions / Releases |

日常在 `dev` 开发，准备正式发布时修改 `Directory.Build.props` 和 `CHANGELOG.md`，通过 Pull Request 合入 `master`。发布工作流为该次构建的提交建立 `v版本号` 标签，先创建草稿、上传全部文件，最后发布为最新正式版本。已发布的同版本不会被覆盖；已有标签指向其他提交时会终止发布，必须递增版本号。小于最新正式版的版本只保留构建产物，不替换最新下载入口。

工作流使用 GitHub 自动提供的 `GITHUB_TOKEN`，只有正式发布作业申请 `contents: write`，无需配置个人访问令牌。`global.json` 将 SDK 限定为 .NET 8，避免电脑或构建机安装更高版本 SDK 后改变构建行为。请在仓库 Actions 页面查看 **Windows build and release**；发布失败可从该页查看失败步骤。

## 软件内检查更新

在设置 → **关于 / 版本** 点击 **检查更新**。程序只在点击时联网，异步读取：

```text
https://github.com/aceleisureman/DeskIsle/releases/latest/download/latest.json
```

按三段数字比较版本；找到新版后显示 **前往下载**，在默认浏览器打开对应正式版本页面。用户自行下载和运行 MSI，不自动安装或重启程序。清单版本、下载地址和校验字段不合法时拒绝使用；网络失败、超时和尚未发布均显示状态，允许重试。

正式版本包含 Windows x64 MSI、便携 ZIP、各自的 `.sha256`、`SHA256SUMS.txt` 和 `latest.json`。下载后可用 `Get-FileHash -Algorithm SHA256` 与校验文件核对。更新检查本身只校验清单结构与地址，不代替下载文件的哈希核对。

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
dotnet publish src/DesktopOrganizer/DesktopOrganizer.csproj -c Release -r win-x64 --self-contained true -o artifacts/release-1.2.0
# 下列脚本使用 PowerShell 7；只创建安装包，不执行安装。
pwsh -File installer/Build-Installer.ps1 -SourceDirectory artifacts/release-1.2.0 -OutputDirectory artifacts/installer-1.2.0
```

需要与 GitHub Actions 相同的完整产物时，使用统一脚本（输出目录必须尚不存在）：

```powershell
pwsh -File installer/Build-Release.ps1 -OutputDirectory artifacts/local-release-1.2.0
```

脚本会发布程序、生成 MSI、只读验证包内文件与哈希、生成便携 ZIP 和更新清单；不会执行安装、启动应用或向 GitHub 上传文件。

安装包从待打包的 EXE 和 DLL 中核对版本，自动设置包名、MSI 产品版本、升级范围和安装界面页脚。兼容保留 `-Version` 参数；显式版本与程序不一致时，在创建输出目录前终止。MSI 采用三段数字版本；预发布后缀（如 `-beta`）须先转为正式版本，`+` 后的构建元数据不参与 MSI 版本比较。

运行根目录 `启动.bat` 会优先启动 `publish` 里的程序。修改源码后，需更新该目录的发布产物才能看到新页面；开发时可直接构建并运行主项目。
