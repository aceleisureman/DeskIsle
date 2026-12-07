param([Parameter(Mandatory = $true)][string]$PackageDirectory)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $PackageDirectory).Path
$msi = @(Get-ChildItem -LiteralPath $root -Filter '*.msi')[0].FullName
$installer = New-Object -ComObject WindowsInstaller.Installer
$db = $installer.OpenDatabase($msi,0)
function Read-Rows([string]$Table) {
    $view = $db.OpenView(('SELECT * FROM ~' + $Table + '~').Replace('~',[string][char]96))
    $null = $view.Execute()
    $columns = $view.ColumnInfo(0)
    $count = $columns.GetType().InvokeMember('FieldCount','GetProperty',$null,$columns,$null)
    while ($record = $view.Fetch()) {
        $row = @{}
        for ($i=1; $i -le $count; $i++) { $row[$columns.StringData($i)] = $record.StringData($i) }
        [pscustomobject]$row
    }
    $null = $view.Close()
}
$files = @(Read-Rows File)
$components = @(Read-Rows Component)
$dirs = @(Read-Rows Directory)
$features = @(Read-Rows FeatureComponents)
$registry = @(Read-Rows Registry)
$controls = @(Read-Rows Control)
$dialogs = @(Read-Rows Dialog)
$events = @(Read-Rows ControlEvent)
foreach ($file in $files) { if ($file.Component_ -notin $components.Component) { throw '文件组件引用失效' } }
foreach ($component in $components) {
    if ($component.Directory_ -notin $dirs.Directory -or $component.Component -notin $features.Component_ -or $component.KeyPath -notin $registry.Registry) { throw ('组件引用失效：' + $component.Component) }
}
foreach ($dir in $dirs) { if ($dir.Directory_Parent -and $dir.Directory_Parent -notin $dirs.Directory) { throw '父目录引用失效' } }
foreach ($dialog in $dialogs) {
    $names = @($controls | Where-Object Dialog_ -eq $dialog.Dialog | Select-Object -ExpandProperty Control)
    foreach ($name in @($dialog.Control_First,$dialog.Control_Default,$dialog.Control_Cancel)) { if ($name -and $name -notin $names) { throw '对话框控件引用失效' } }
}
foreach ($control in $controls) {
    if ($control.Control_Next -and !($controls | Where-Object { $_.Dialog_ -eq $control.Dialog_ -and $_.Control -eq $control.Control_Next })) { throw '键盘导航引用失效' }
}
foreach ($event in $events) { if (!($controls | Where-Object { $_.Dialog_ -eq $event.Dialog_ -and $_.Control -eq $event.Control_ })) { throw '事件控件引用失效' } }
# 只运行开销计算动作，验证目录解析，不执行 InstallInitialize/ExecuteAction。
$session = $installer.OpenPackage($msi,1)
foreach ($action in @('CostInitialize','FileCost','CostFinalize')) { if ($session.DoAction($action) -ne 1) { throw '安装目录解析失败' } }
$targetPath = $session.TargetPath('INSTALLDIR')
$verify = Join-Path $root ('verification-' + (Get-Date -Format 'HHmmssfff'))
if (Test-Path -LiteralPath $verify) { throw '验证输出目录已存在' }
New-Item -ItemType Directory -Path $verify | Out-Null
# SDK 导出工具可能重新写入数据库，在副本上导出嵌入 CAB。
$copy = Join-Path $verify 'package-copy.msi'
Copy-Item -LiteralPath $msi -Destination $copy
$msiDb = 'C:/Program Files (x86)/Windows Kits/10/bin/10.0.26100.0/x86/MsiDb.exe'
Push-Location $verify
try {
    $export = Start-Process -FilePath $msiDb -ArgumentList @('-d',('"' + $copy + '"'),'-x','payload.cab') -WorkingDirectory $verify -WindowStyle Hidden -Wait -PassThru
    if ($export.ExitCode -ne 0) { throw 'CAB 导出失败' }
} finally { Pop-Location }
$extract = Join-Path $verify 'files'
New-Item -ItemType Directory -Path $extract | Out-Null
& "$env:SystemRoot/System32/expand.exe" '-F:*' (Join-Path $verify 'payload.cab') $extract > (Join-Path $verify 'expand.log')
if ($LASTEXITCODE -ne 0) { throw 'CAB 解压失败' }
$manifest = @(Get-Content (Join-Path $root 'payload-manifest.json') -Raw | ConvertFrom-Json)
if ($manifest.Count -ne $files.Count) { throw '安装清单数量不匹配' }
foreach ($file in $manifest) {
    if ((Get-FileHash -LiteralPath (Join-Path $extract $file.Id)).Hash -ne $file.SHA256) { throw ('CAB 文件哈希不匹配：' + $file.Path) }
}
$hash = (Get-FileHash -LiteralPath $msi).Hash
$report = [pscustomobject]@{
    Package = $msi; SHA256 = $hash; FilesVerified = $manifest.Count; TableReferences = 'Passed'
    Controls = $controls.Count; Dialogs = $dialogs.Count; DefaultInstallDirectory = $targetPath
    InstallExecuted = $false; FullIceValidation = 'Unavailable: SDK EvalCom component not registered'
}
$report | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'verification.json') -Encoding utf8
"$hash  $([IO.Path]::GetFileName($msi))" | Set-Content -LiteralPath ($msi + '.sha256') -Encoding ascii
$report | ConvertTo-Json
