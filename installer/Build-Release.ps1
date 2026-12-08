param(
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [string]$Repository = 'aceleisureman/DeskIsle',
    [string]$DotnetPath = 'dotnet',
    [switch]$NoRestore
)
# Windows + PowerShell 7；只构建和打包，不安装、不启动，也不修改用户配置。
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw '发布安装包需要 Windows。' }
if ($Repository -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') { throw 'Repository 必须为 owner/name。' }
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $OutputDirectory) { throw '发布输出目录必须是新目录，以免覆盖已有产物。' }
$properties = [xml][IO.File]::ReadAllText((Join-Path $projectRoot 'Directory.Build.props'))
$version = $properties.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
if ($version -notmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$') {
    throw '发布版本必须为不带前导零的三段数字。'
}
$parts = $version.Split('.') | ForEach-Object { [long]$_ }
if ($parts[0] -gt 255 -or $parts[1] -gt 255 -or $parts[2] -gt 65535) { throw '版本超出 Windows MSI 范围。' }
$changelog = [IO.File]::ReadAllText((Join-Path $projectRoot 'CHANGELOG.md'))
$releaseEntries = [regex]::Matches($changelog, '(?ms)^## (?<title>[^\r\n]+)\r?\n(?<body>.*?)(?=^## |\z)')
$entry = $releaseEntries | Where-Object { $_.Groups['title'].Value -match ('^' + [regex]::Escape($version) + '(?:\s|$)') } | Select-Object -First 1
if (!$entry -or [string]::IsNullOrWhiteSpace($entry.Groups['body'].Value)) {
    throw ('CHANGELOG.md 缺少当前版本的更新记录：' + $version)
}
New-Item -ItemType Directory -Path $OutputDirectory | Out-Null
$publish = Join-Path $OutputDirectory 'publish'
$installerOutput = Join-Path $OutputDirectory 'installer'
$assets = Join-Path $OutputDirectory 'assets'
New-Item -ItemType Directory -Path $assets | Out-Null
$arguments = @('publish', (Join-Path $projectRoot 'src/DesktopOrganizer/DesktopOrganizer.csproj'),
    '--configuration', 'Release', '--runtime', 'win-x64', '--self-contained', 'true', '--output', $publish,
    '-p:DebugType=None', '-p:DebugSymbols=false', '-p:PublishSingleFile=false', '-p:PublishTrimmed=false',
    '--verbosity', 'minimal', '--nologo')
if ($NoRestore) { $arguments += '--no-restore' }
& $DotnetPath @arguments
if ($LASTEXITCODE -ne 0) { throw 'Release 发布失败。' }
& (Join-Path $PSScriptRoot 'Build-Installer.ps1') -SourceDirectory $publish -OutputDirectory $installerOutput -Version $version
& (Join-Path $PSScriptRoot 'Verify-Installer.ps1') -PackageDirectory $installerOutput

# 检查实际嵌入发布程序的助手，并使用生产环境相同的 Windows PowerShell 5.1。
$helperAssembly = [Reflection.Assembly]::LoadFile((Join-Path $publish 'DesktopOrganizer.dll'))
$helperResource = $helperAssembly.GetManifestResourceStream('DesktopOrganizer.InstallUpdate.ps1')
if ($null -eq $helperResource) { throw '发布程序缺少安装助手资源。' }
$helperReader = [IO.StreamReader]::new($helperResource, [Text.Encoding]::UTF8)
try { $helperSource = $helperReader.ReadToEnd() } finally { $helperReader.Dispose() }
$helperScript = Join-Path $installerOutput 'InstallUpdate.embedded.ps1'
[IO.File]::WriteAllText($helperScript, $helperSource, [Text.UTF8Encoding]::new($true))
& (Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe') -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass `
    -File (Join-Path $PSScriptRoot 'Verify-UpdateHelper.ps1') `
    -PackagePath (Join-Path $installerOutput ('DesktopOrganizer-' + $version + '-win-x64.msi')) `
    -HelperScriptPath $helperScript -Version $version -OutputDirectory (Join-Path $installerOutput 'update-helper-checks')
if ($LASTEXITCODE -ne 0) { throw '安装助手验证失败，已停止生成发布资产。' }

$msiName = 'DesktopOrganizer-' + $version + '-win-x64.msi'
$zipName = 'DesktopOrganizer-' + $version + '-win-x64.zip'
$msiPath = Join-Path $assets $msiName
$zipPath = Join-Path $assets $zipName
Copy-Item -LiteralPath (Join-Path $installerOutput $msiName) -Destination $msiPath
# 可移植包只包含本轮发布文件，排除个人配置、调试符号和临时文件。
Add-Type -AssemblyName System.IO.Compression
$zipStream = [IO.File]::Open($zipPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
$archive = [IO.Compression.ZipArchive]::new($zipStream, [IO.Compression.ZipArchiveMode]::Create, $false)
try {
    foreach ($file in Get-ChildItem -LiteralPath $publish -Recurse -File | Sort-Object FullName) {
        if ($file.Name -eq 'appsettings.json' -or $file.Name -eq 'appsettings.json.bak' -or
            $file.Extension -in @('.pdb', '.log', '.tmp')) { continue }
        $relative = [IO.Path]::GetRelativePath($publish, $file.FullName).Replace('\', '/')
        $zipEntry = $archive.CreateEntry($relative, [IO.Compression.CompressionLevel]::Optimal)
        $input = $file.OpenRead()
        $output = $zipEntry.Open()
        try { $input.CopyTo($output) } finally { $output.Dispose(); $input.Dispose() }
    }
} finally { $archive.Dispose(); $zipStream.Dispose() }
$msiHash = (Get-FileHash -LiteralPath $msiPath -Algorithm SHA256).Hash
$zipHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash
foreach ($file in @(@($msiName, $msiHash), @($zipName, $zipHash))) {
    "$($file[1])  $($file[0])" | Set-Content -LiteralPath (Join-Path $assets ($file[0] + '.sha256')) -Encoding ascii
}
$tag = 'v' + $version
$releaseUrl = 'https://github.com/' + $Repository + '/releases/tag/' + $tag
$downloadBase = 'https://github.com/' + $Repository + '/releases/download/' + $tag + '/'
$latest = [ordered]@{
    schemaVersion = 1
    version = $version
    releaseUrl = $releaseUrl
    publishedAt = [DateTimeOffset]::UtcNow.ToString('O')
    installerUrl = $downloadBase + $msiName
    portableUrl = $downloadBase + $zipName
    installerSha256 = $msiHash
    portableSha256 = $zipHash
}
$latest | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $assets 'latest.json') -Encoding utf8
Get-ChildItem -LiteralPath $assets -File | Where-Object Extension -ne '.sha256' | Sort-Object Name | ForEach-Object {
    (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash + '  ' + $_.Name
} | Set-Content -LiteralPath (Join-Path $assets 'SHA256SUMS.txt') -Encoding ascii
($entry.Groups['body'].Value.Trim() + [Environment]::NewLine) | Set-Content -LiteralPath (Join-Path $OutputDirectory 'release-notes.md') -Encoding utf8
[ordered]@{
    version = $version; tag = $tag; repository = $Repository; releaseUrl = $releaseUrl
    assets = @($msiName, $zipName, ($msiName + '.sha256'), ($zipName + '.sha256'), 'latest.json', 'SHA256SUMS.txt')
} | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'release-manifest.json') -Encoding utf8
[pscustomobject]@{ Version = $version; Assets = $assets; InstallerVerified = $true; UpdateHelperVerified = $true } | ConvertTo-Json
