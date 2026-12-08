# 版本管理

设置 → **关于与更新** 可查看当前程序的版本、文件版本、编译时间、构建模式、目标框架和运行环境，并复制完整版本信息。独立设置窗口与 Dock 内嵌设置共用此页面。

## GitHub 分支与发布

仓库为 [aceleisureman/DeskIsle](https://github.com/aceleisureman/DeskIsle)。

| 分支或事件 | 自动执行 | 产物位置 |
|---|---|---|
| `dev` 推送 | Release 构建、Core 测试、配置与版本页检查、Windows x64 打包 | Actions 构建产物，保留 14 天 |
| 合入 `master` | 同上，并自动发布尚未发布的新版本 | GitHub Releases，正式更新入口 |
| 面向 `master/dev` 的 Pull Request | 构建、测试、打包 | Actions，不发布正式版本 |
| 手动运行工作流 | 验证与打包；选中 `master` 时可继续未完成的发布 | Actions / Releases |

日常在 `dev` 开发，准备正式发布时修改 `Directory.Build.props` 和 `CHANGELOG.md`，通过 Pull Request 合入 `master`。发布工作流为该次构建的提交建立 `v版本号` 标签，先创建草稿、上传全部文件，最后发布为最新正式版本。已发布的同版本不会被覆盖；已有标签指向其他提交时会终止发布，必须递增版本号。小于最新正式版的版本只保留构建产物，不替换最新下载入口。

工作流使用 GitHub 自动提供的 `GITHUB_TOKEN`，只有正式发布作业申请 `contents: write`，无需配置个人访问令牌。`global.json` 选择 .NET 10 SDK（10.0.400 或更高的 10.0 功能带），应用仍面向 .NET 8；工作流同时安装 .NET 8 和 .NET 10，以满足测试运行时与构建 SDK 要求。请在仓库 Actions 页面查看 **Windows build and release**；发布失败可从该页查看失败步骤。

## 软件内检查与安装更新

在设置 → **关于与更新** 点击 **检查更新**。程序只在点击时联网，异步读取：

```text
https://github.com/aceleisureman/DeskIsle/releases/latest/download/latest.json
```

按三段数字比较版本；找到新版后点击 **下载并安装**，程序在后台下载 MSI，显示百分比和大小，下载与准备阶段可以取消。SHA-256 校验成功后，独立安装助手再次核对文件、产品标识、版本与 x64 架构。助手就绪且当前设置保存成功后，主程序正常退出，安装助手在当前目录更新并重新打开程序。独立设置窗口与 Dock 设置共用进度，切换页面不会重复下载。

自动安装流程从 v1.3.0 开始提供；v1.2.0 及更早版本仍需从发布页面手动下载升级一次。不会在启动时自动联网检查或未经点击安装更新。

v1.3.0 / v1.4.0 的更新助手存在 MSI 属性读取误判，正确安装包也可能提示“安装包与目标版本或产品不一致”。此问题已在 v1.4.1 修复；由于助手由当前运行的旧程序提取，这两个版本需先退出程序并手动运行 v1.4.1 或更高版本的 MSI 升级一次，之后再使用软件内更新。

| 情况 | 处理方式 |
|---|---|
| 下载失败、超时、校验失败或取消 | 保持当前程序运行，可重试或打开 **发布页面** 手动下载 |
| 配置保存失败或安装助手未就绪 | 停止更新，主程序继续运行 |
| Debug、调试器、`dotnet watch`、`bin/obj` 输出 | 禁用自动安装流程，使用正式版或手动下载 |
| 已安装目录与当前运行目录不同 | 提示打开已安装目录中的程序更新，避免迁移另一份安装 |
| 正式便携版且没有注册过安装目录 | 在当前目录安装 MSI，并登记为当前用户的安装版本；用户配置继续共用 |
| Windows Installer 返回失败 | 保留结果与日志，尝试重新打开现有程序；不假定回滚一定成功 |
| Windows 返回需要重启（3010） | 提示用户手动重启 Windows，不自动重启电脑 |

配置保存在 `%APPDATA%\DesktopOrganizer`；安装前另外备份主配置及 `.bak`。更新缓存、安装日志和此次配置备份保存在 `%LOCALAPPDATA%\DesktopOrganizer\Updates\<会话 ID>`，**安装日志** 按钮可打开该目录。安装成功并重新打开后清理本次 MSI，保留日志与配置备份。安装助手不强制终止主程序、不请求管理员权限；目录权限不足时提示手动安装。

正式版本包含 Windows x64 MSI、便携 ZIP、各自的 `.sha256`、`SHA256SUMS.txt` 和 `latest.json`。软件内安装会核对下载文件的 SHA-256；手动下载时仍可用 `Get-FileHash -Algorithm SHA256` 与校验文件核对。清单结构、仓库地址、目标版本和校验字段不合法时拒绝自动安装。

## 维护版本与更新日志

1. 在根目录 `Directory.Build.props` 修改 `Version`，所有项目共用这一版本号。遵循 `主版本.次版本.修订号`，新增功能递增次版本，兼容修复递增修订号。
2. 在根目录 `CHANGELOG.md` 顶部添加版本记录：以 `## 版本 · 日期` 开始，以 `- ` 编写变更。保留历史记录，按新到旧排列。历史日期不详时可省略日期。
3. 重新构建或发布程序。更新日志作为资源内嵌在主程序集内，部署时无需额外分发 Markdown 文件。

编译时间写入程序集元数据 `BuildTimestampUtc`，界面转换为本机时区并显示偏移。它不会随文件复制或安装时间变化。自动化构建可用 `-p:BuildTimestampUtc=2026-12-08T00:00:00.000Z` 指定统一时间，以便重现构建；`-p:Version=1.1.1` 可临时覆盖版本号。

## 构建与验证

在项目根目录执行。`dotnet` 必须能够使用 `global.json` 指定的 .NET 10 SDK，并安装 .NET 8 Desktop Runtime 以运行 Windows 检查；使用本地 SDK 时也须满足这两个要求：

```powershell
dotnet build DesktopOrganizer.sln -c Release
dotnet test tests/DesktopOrganizer.Tests/DesktopOrganizer.Tests.csproj -c Release --no-build
dotnet run --project tests/DesktopOrganizer.WindowsChecks -c Release --no-build -- --settings-only artifacts/settings-checks
dotnet run --project tests/DesktopOrganizer.WindowsChecks -c Release --no-build -- --about-only artifacts/version-checks
```

`--settings-only` 使用独立目录验证配置保存、迁移与备份恢复。`--about-only` 只运行版本信息与设置页验证，生成深浅色截图和检查结果；测试使用禁止保存的设置对象，不改写已有用户设置。

## 发布与打包

```powershell
dotnet publish src/DesktopOrganizer/DesktopOrganizer.csproj -c Release -r win-x64 --self-contained true -o artifacts/release-1.3.0
# 下列脚本使用 PowerShell 7；只创建安装包，不执行安装。
pwsh -File installer/Build-Installer.ps1 -SourceDirectory artifacts/release-1.3.0 -OutputDirectory artifacts/installer-1.3.0
```

需要与 GitHub Actions 相同的完整产物时，使用统一脚本（输出目录必须尚不存在）：

```powershell
pwsh -File installer/Build-Release.ps1 -OutputDirectory artifacts/local-release-1.3.0
```

脚本会发布程序、生成 MSI、只读验证包内文件与哈希、生成便携 ZIP 和更新清单；不会执行安装、启动应用或向 GitHub 上传文件。

打包流程还会提取发布程序内嵌的更新助手，在 Windows PowerShell 5.1 x64 中执行其 MSI 属性、产品及架构校验函数。检查正确安装包以及错误版本、错误产品和错误架构；检查失败即停止发布，不执行安装。报告保存在 `installer/update-helper-checks/verification.json`。

安装包从待打包的 EXE 和 DLL 中核对版本，自动设置包名、MSI 产品版本、升级范围和安装界面页脚。兼容保留 `-Version` 参数；显式版本与程序不一致时，在创建输出目录前终止。MSI 采用三段数字版本；预发布后缀（如 `-beta`）须先转为正式版本，`+` 后的构建元数据不参与 MSI 版本比较。

运行根目录 `启动.bat` 会优先启动 `publish` 里的程序。修改源码后，需更新该目录的发布产物才能看到新页面；开发时可直接构建并运行主项目。
