# 由主程序提取到本次更新目录，仅在用户点击“下载并安装”后执行。
# 兼容 Windows PowerShell 5.1；主程序写出时使用 UTF-8 BOM。
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$sessionDirectory = [IO.Path]::GetDirectoryName($PSCommandPath)
$utf8 = New-Object Text.UTF8Encoding($false)
$request = $null
$parent = $null
$packageLock = $null
$applicationMutex = $null
$applicationMutexOwned = $false
$updaterMutex = $null
$updaterMutexOwned = $false
$parentHasExited = $false
$installed = $false
$removeInstaller = $false
$applicationPath = $null
$packagePath = $null
$installDirectory = $null

function Write-HelperLog([string]$Message) {
    [IO.File]::AppendAllText((Join-Path $sessionDirectory 'helper.log'),
        ([DateTimeOffset]::Now.ToString('o') + ' ' + $Message + [Environment]::NewLine), $utf8)
}

function Write-Result([string]$Status, [string]$Message) {
    $version = if ($null -ne $request) { [string]$request.Version } else { '' }
    $result = @{ Status = $Status; Version = $version; Message = $Message; FinishedAt = [DateTimeOffset]::Now.ToString('o') }
    $target = Join-Path $sessionDirectory 'result.json'
    $temporary = Join-Path $sessionDirectory 'result.tmp'
    [IO.File]::WriteAllText($temporary, ($result | ConvertTo-Json -Compress), $utf8)
    if ([IO.File]::Exists($target)) { [IO.File]::Replace($temporary, $target, $null) }
    else { [IO.File]::Move($temporary, $target) }
}

function Normalize-Directory([string]$Path) {
    return [IO.Path]::GetFullPath($Path).TrimEnd([char[]]@('\', '/'))
}

function Quote-NativePath([string]$Path) {
    if ($Path.IndexOfAny([char[]]@('"', "`r", "`n")) -ge 0 -or $Path.EndsWith('\')) {
        throw '更新路径包含无效字符。'
    }
    return '"' + $Path + '"'
}

function Assert-NotCanceled {
    if ([IO.File]::Exists((Join-Path $sessionDirectory 'cancel'))) {
        throw [OperationCanceledException]::new('已取消更新，当前版本继续使用。')
    }
}

function Release-ApplicationMutex {
    if ($null -ne $script:applicationMutex) {
        if ($script:applicationMutexOwned) { $script:applicationMutex.ReleaseMutex() }
        $script:applicationMutex.Dispose()
        $script:applicationMutex = $null
        $script:applicationMutexOwned = $false
    }
}

function Start-Application {
    # 主程序按命名互斥对象是否存在判断单实例，启动前必须彻底释放助手持有的对象。
    Release-ApplicationMutex
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $applicationPath
    $info.WorkingDirectory = $installDirectory
    $info.UseShellExecute = $true
    $started = [Diagnostics.Process]::Start($info)
    if ($null -eq $started) { throw '无法重新打开程序，请手动启动。' }
    try {
        if ($started.WaitForExit(2000)) { throw '程序启动后提前退出，请手动打开并查看日志。' }
    } finally { $started.Dispose() }
}

function Show-UpdateMessage([string]$Message) {
    try {
        Add-Type -AssemblyName System.Windows.Forms
        [Windows.Forms.MessageBox]::Show($Message, '桌屿 · 版本更新',
            [Windows.Forms.MessageBoxButtons]::OK, [Windows.Forms.MessageBoxIcon]::Information) | Out-Null
    } catch { Write-HelperLog ('无法显示更新提示：' + $_.Exception.Message) }
}

function Read-MsiProperty($Database, [string]$Name) {
    # Name 只来自下面的固定属性名，不包含清单或用户输入。
    $sql = ('SELECT ~Value~ FROM ~Property~ WHERE ~Property~ = ''' + $Name + '''').Replace('~', [string][char]96)
    $view = $Database.OpenView($sql)
    $record = $null
    try {
        # Windows PowerShell 5.1 会把 COM void 返回的空值写入成功流。
        # 必须抑制 Execute/Close 的输出，保证调用方只收到一个属性字符串。
        [void]$view.Execute()
        $record = $view.Fetch()
        if ($null -eq $record) { throw ('安装包缺少属性：' + $Name) }
        return [string]$record.StringData(1)
    } finally {
        [void]$view.Close()
        if ($null -ne $record) { [Runtime.InteropServices.Marshal]::FinalReleaseComObject($record) | Out-Null }
        [Runtime.InteropServices.Marshal]::FinalReleaseComObject($view) | Out-Null
    }
}

function Assert-MsiPackageIdentity($Database, [string]$Version, [string]$UpgradeCode) {
    $actualVersion = Read-MsiProperty $Database 'ProductVersion'
    $actualUpgradeCode = Read-MsiProperty $Database 'UpgradeCode'
    if ($actualVersion -cne $Version) {
        throw ('安装包版本不一致（目标 {0}，实际 {1}）。' -f $Version, $actualVersion)
    }
    if ($actualUpgradeCode -ine $UpgradeCode) {
        throw ('安装包产品标识不一致（目标 {0}，实际 {1}）。' -f $UpgradeCode, $actualUpgradeCode)
    }
    $summary = $null
    try {
        $summary = $Database.SummaryInformation(0)
        $template = $summary.GetType().InvokeMember('Property', 'GetProperty', $null, $summary, @(7))
        if ([string]$template -notmatch '^x64;') { throw '安装包不是 Windows x64 版本。' }
    } finally {
        if ($null -ne $summary) { [Runtime.InteropServices.Marshal]::FinalReleaseComObject($summary) | Out-Null }
    }
}

try {
    $requestPath = Join-Path $sessionDirectory 'request.json'
    if ((Get-Item -LiteralPath $requestPath).Length -gt 32768) { throw '更新请求格式无效。' }
    $request = [IO.File]::ReadAllText($requestPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
    if ([string]$request.Version -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') { throw '更新版本无效。' }
    $expectedVersion = [version]$request.Version
    if ($expectedVersion.Major -gt 255 -or $expectedVersion.Minor -gt 255 -or $expectedVersion.Build -gt 65535) { throw '安装包版本超出支持范围。' }
    if ([string]$request.InstallerFileName -cne ('DesktopOrganizer-' + $request.Version + '-win-x64.msi') -or
        [string]$request.Sha256 -notmatch '^[0-9a-fA-F]{64}$' -or
        [string]$request.ApplicationMutexName -cne 'DesktopOrganizer.App') { throw '更新请求内容无效。' }
    if (-not [Environment]::Is64BitProcess) { throw '安装助手必须在 Windows x64 环境中运行。' }

    $updaterCreated = $false
    $updaterMutex = [Threading.Mutex]::new($true, 'DesktopOrganizer.UpdateInstaller', [ref]$updaterCreated)
    if (-not $updaterCreated) { throw '另一个更新任务正在执行，请稍后重试。' }
    $updaterMutexOwned = $true
    Assert-NotCanceled

    $installDirectory = Normalize-Directory ([string]$request.InstallDirectory)
    if ($installDirectory.StartsWith('\\') -or $installDirectory -match '^[A-Za-z]:$' -or
        $installDirectory -match '[\\/](bin|obj)([\\/]|$)') { throw '当前程序目录不适合自动安装。' }
    $applicationPath = Join-Path $installDirectory 'DesktopOrganizer.exe'
    if (-not [IO.File]::Exists($applicationPath)) { throw '找不到当前程序，已停止安装。' }
    $currentVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($applicationPath)
    $currentNumericVersion = [version]::new($currentVersion.FileMajorPart, $currentVersion.FileMinorPart, $currentVersion.FileBuildPart)
    if ($expectedVersion -lt $currentNumericVersion) { throw '安装包比当前程序旧，已停止安装。' }

    $registry = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::CurrentUser, [Microsoft.Win32.RegistryView]::Registry64)
    $key = $null
    try {
        $key = $registry.OpenSubKey('Software\DesktopOrganizer\Installer')
        if ($null -ne $key) {
            $registeredDirectory = [string]$key.GetValue('InstallDirectory', '')
            if ($registeredDirectory -and (Normalize-Directory $registeredDirectory) -ine $installDirectory) {
                throw ('已安装的程序位于 ' + $registeredDirectory + '，请打开该目录中的程序更新。')
            }
        }
    } finally {
        if ($null -ne $key) { $key.Dispose() }
        $registry.Dispose()
    }

    # 验证当前用户可以写入安装目录，不申请管理员权限，也不改动已有文件。
    $probe = Join-Path $installDirectory ('.update-probe-' + [guid]::NewGuid().ToString('N'))
    $probeStream = [IO.File]::Open($probe, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    $probeStream.Dispose()
    [IO.File]::Delete($probe)

    $parent = [Diagnostics.Process]::GetProcessById([int]$request.ParentProcessId)
    if ($parent.StartTime.ToUniversalTime().Ticks -ne [long]$request.ParentStartTimeUtcTicks -or
        $parent.MainModule.FileName -ine $applicationPath) { throw '原程序进程已变化，已停止安装。' }
    # 在父进程仍存活时保留同名单实例对象，防止退出到安装完成期间用户再次打开应用。
    $applicationMutex = [Threading.Mutex]::new($false, 'DesktopOrganizer.App')
    $packagePath = Join-Path $sessionDirectory ([string]$request.InstallerFileName)
    # 整个验证和安装期间禁止其他进程写入/替换安装包。
    $packageLock = [IO.File]::Open($packagePath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    if ($packageLock.Length -le 0 -or $packageLock.Length -gt 536870912) { throw '安装包大小不正确。' }
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $actualHash = [BitConverter]::ToString($sha.ComputeHash($packageLock)).Replace('-', '')
        $upgradeBytes = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes('DesktopOrganizer/installer/v1/upgradecode'))
        $expectedUpgradeCode = ([guid]::new([byte[]]$upgradeBytes[0..15])).ToString('B')
    } finally { $sha.Dispose() }
    if ($actualHash -ine [string]$request.Sha256) { throw '安装包校验失败，已停止安装。' }
    if ($expectedUpgradeCode -ine [string]$request.UpgradeCode) { throw '更新产品标识不正确。' }

    $msi = $null
    $database = $null
    try {
        $msi = New-Object -ComObject WindowsInstaller.Installer
        $database = $msi.OpenDatabase($packagePath, 0)
        Assert-MsiPackageIdentity $database ([string]$request.Version) $expectedUpgradeCode
    } finally {
        foreach ($item in @($database, $msi)) {
            if ($null -ne $item) { [Runtime.InteropServices.Marshal]::FinalReleaseComObject($item) | Out-Null }
        }
    }
    Assert-NotCanceled
    Write-HelperLog ('安装包已验证：v' + $request.Version)
    [IO.File]::WriteAllText((Join-Path $sessionDirectory 'ready'), 'ready', $utf8)

    $clock = [Diagnostics.Stopwatch]::StartNew()
    while (-not [IO.File]::Exists((Join-Path $sessionDirectory 'commit'))) {
        Assert-NotCanceled
        if ($parent.HasExited -or $clock.Elapsed.TotalMinutes -gt 3) {
            throw [OperationCanceledException]::new('主程序未确认安装，本次更新已取消。')
        }
        Start-Sleep -Milliseconds 200
    }
    $clock.Restart()
    while (-not $parent.HasExited) {
        Assert-NotCanceled
        if ($clock.Elapsed.TotalSeconds -gt 90) { throw '程序尚未退出，已停止安装，请关闭程序后重试。' }
        Start-Sleep -Milliseconds 200
    }
    $parentHasExited = $true
    Assert-NotCanceled
    try { $applicationMutexOwned = $applicationMutex.WaitOne(10000) }
    catch [Threading.AbandonedMutexException] { $applicationMutexOwned = $true }
    if (-not $applicationMutexOwned) { throw '其他程序实例仍在运行，已停止安装。' }

    # 安装器不拥有用户配置；另保留本次更新前的主配置和备份，方便失败排查。
    $settingsDirectory = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'DesktopOrganizer'
    foreach ($source in @(@{ Path = $settingsDirectory; Name = 'settings' }, @{ Path = $installDirectory; Name = 'legacy-settings' })) {
        foreach ($name in @('appsettings.json', 'appsettings.json.bak')) {
            $sourcePath = Join-Path $source.Path $name
            if ([IO.File]::Exists($sourcePath)) {
                $backupDirectory = Join-Path $sessionDirectory $source.Name
                [IO.Directory]::CreateDirectory($backupDirectory) | Out-Null
                [IO.File]::Copy($sourcePath, (Join-Path $backupDirectory $name), $false)
            }
        }
    }
    Assert-NotCanceled
    $logPath = Join-Path $sessionDirectory 'install.log'
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = Join-Path ([Environment]::GetFolderPath('System')) 'msiexec.exe'
    $info.Arguments = '/i ' + (Quote-NativePath $packagePath) +
        ' /qn /norestart REBOOT=ReallySuppress MSIRESTARTMANAGERCONTROL=DisableShutdown INSTALLDIR=' +
        (Quote-NativePath $installDirectory) + ' /L*v ' + (Quote-NativePath $logPath)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    Write-HelperLog '开始安装，等待 Windows Installer 返回。'
    $installation = [Diagnostics.Process]::Start($info)
    if ($null -eq $installation) { throw '无法启动 Windows Installer。' }
    try { $installation.WaitForExit(); $exitCode = $installation.ExitCode }
    finally { $installation.Dispose() }
    Write-HelperLog ('Windows Installer 返回：' + $exitCode)
    if ($exitCode -eq 3010) {
        $message = 'v' + $request.Version + ' 已安装，Windows 需要重启才能完成更新。请保存其他工作后手动重启电脑。'
        Write-Result 'RestartRequired' $message
        Release-ApplicationMutex
        if ([IO.File]::Exists($applicationPath)) {
            try { Start-Application } catch { Write-HelperLog ('安装完成后重新打开程序失败：' + $_.Exception.Message) }
        }
        Show-UpdateMessage $message
    } elseif ($exitCode -eq 0) {
        if (-not [IO.File]::Exists($applicationPath)) { throw '安装器已完成，但找不到更新后的程序。' }
        $versionInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($applicationPath)
        if ($versionInfo.FileMajorPart -ne $expectedVersion.Major -or $versionInfo.FileMinorPart -ne $expectedVersion.Minor -or
            $versionInfo.FileBuildPart -ne $expectedVersion.Build -or $versionInfo.FilePrivatePart -ne 0) {
            throw '安装器已完成，但程序版本尚未更新，请查看安装日志。'
        }
        $installed = $true
        Write-Result 'Succeeded' ('已更新到 v' + $request.Version + '。')
        Start-Application
        $removeInstaller = $true
    } else {
        if ($exitCode -eq 1618) { throw 'Windows 正在进行另一项安装，请稍后重新更新。' }
        if ($exitCode -eq 1602) { throw 'Windows 已取消安装，请稍后重试。' }
        throw ('安装未完成（代码 ' + $exitCode + '），请查看安装日志或手动安装。')
    }
} catch [OperationCanceledException] {
    Write-HelperLog $_.Exception.Message
    Write-Result 'Canceled' $_.Exception.Message
} catch {
    $failure = $_.Exception.Message
    Write-HelperLog $failure
    $message = if ($installed) { '新版已安装，但未能重新打开程序：' + $failure } else { '自动更新未完成：' + $failure }
    Write-Result 'Failed' $message
    if ($parentHasExited) {
        Release-ApplicationMutex
        if (-not $installed -and $applicationPath -and [IO.File]::Exists($applicationPath)) {
            try { Start-Application } catch { Write-HelperLog ('重新打开现有程序失败：' + $_.Exception.Message) }
        }
        Show-UpdateMessage ($message + [Environment]::NewLine + '安装日志：' + $sessionDirectory)
    }
} finally {
    Release-ApplicationMutex
    if ($null -ne $parent) { $parent.Dispose() }
    if ($null -ne $packageLock) { $packageLock.Dispose() }
    if ($null -ne $updaterMutex) {
        if ($updaterMutexOwned) { $updaterMutex.ReleaseMutex() }
        $updaterMutex.Dispose()
    }
    # 仅删除此次成功安装的 MSI；日志和配置备份保留。不递归清理目录。
    if ($removeInstaller -and $packagePath) {
        try { [IO.File]::Delete($packagePath) } catch { Write-HelperLog ('清理安装包失败：' + $_.Exception.Message) }
    }
}
