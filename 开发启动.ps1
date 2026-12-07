param([switch]$BuildOnly)

$ErrorActionPreference = 'Stop'
$projectRoot = $PSScriptRoot
$projectPath = Join-Path $projectRoot 'src/DesktopOrganizer/DesktopOrganizer.csproj'
$publishedExe = Join-Path $projectRoot 'publish/DesktopOrganizer.exe'
$devDirectory = Join-Path $projectRoot 'src/DesktopOrganizer/bin/Debug/net8.0-windows'
$devExe = Join-Path $devDirectory 'DesktopOrganizer.exe'
$devConfig = Join-Path $devDirectory 'appsettings.json'
$publishedConfig = Join-Path $projectRoot 'publish/appsettings.json'

# 单实例程序不能和发布版同时运行，避免 watch 启动后立即退出。
$running = @(Get-CimInstance Win32_Process -Filter "Name='DesktopOrganizer.exe'" |
    Where-Object { $_.ExecutablePath -eq $publishedExe -or $_.ExecutablePath -eq $devExe })
if ($running.Count -gt 0) {
    throw '请先从托盘退出当前桌面整理工具，再启动开发模式。'
}

Push-Location $projectRoot
try {
    # 首次开发运行沿用发布版配置；以后保留开发模式自己的设置。
    $settingsText = if (Test-Path -LiteralPath $devConfig) {
        [System.IO.File]::ReadAllText($devConfig)
    } elseif (Test-Path -LiteralPath $publishedConfig) {
        [System.IO.File]::ReadAllText($publishedConfig)
    } else { $null }

    & dotnet build $projectPath --configuration Debug --no-restore
    if ($LASTEXITCODE -ne 0) { throw '开发版编译失败，请修复上方错误后重新启动。' }
    if ($null -ne $settingsText) {
        [System.IO.File]::WriteAllText($devConfig, $settingsText, [System.Text.UTF8Encoding]::new($false))
    }

    if ($BuildOnly) { return }

    Write-Host '开发模式：保存 C# / XAML 后自动编译重启；Ctrl+C 结束监听。'
    & dotnet watch --project $projectPath --no-hot-reload run --configuration Debug --no-restore
    if ($LASTEXITCODE -ne 0) { throw '自动重载已结束，请查看上方日志。' }
}
finally {
    Pop-Location
}
