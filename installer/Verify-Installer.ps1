param([Parameter(Mandatory = $true)][string]$PackageDirectory)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $PackageDirectory).Path
$packages = @(Get-ChildItem -LiteralPath $root -Filter '*.msi' -File)
if ($packages.Count -ne 1) { throw '验证目录必须恰好包含一个 MSI 安装包。' }
$msi = $packages[0].FullName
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
# 使用系统 MSI API 只读导出流；CI 不再依赖某一版本的 Windows SDK/MsiDb.exe。
if (-not ('DesktopOrganizer.InstallerValidation.NativeStreams' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Runtime.InteropServices;
namespace DesktopOrganizer.InstallerValidation
{
    public static class NativeStreams
    {
        [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint MsiOpenDatabaseW(string path, IntPtr persist, out uint database);
        [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint MsiDatabaseOpenViewW(uint database, string query, out uint view);
        [DllImport("msi.dll", ExactSpelling = true)]
        private static extern uint MsiViewExecute(uint view, uint record);
        [DllImport("msi.dll", ExactSpelling = true)]
        private static extern uint MsiViewFetch(uint view, out uint record);
        [DllImport("msi.dll", ExactSpelling = true)]
        private static extern uint MsiRecordReadStream(uint record, uint field, byte[] buffer, ref uint count);
        [DllImport("msi.dll", ExactSpelling = true)]
        private static extern uint MsiCloseHandle(uint handle);
        private static void Check(uint result, string action)
        {
            if (result != 0) throw new InvalidOperationException(action + " failed: MSI error " + result);
        }
        public static void ExportCabinet(string package, string destination)
        {
            uint database = 0, view = 0, record = 0;
            try
            {
                Check(MsiOpenDatabaseW(package, IntPtr.Zero, out database), "Open read-only database");
                Check(MsiDatabaseOpenViewW(database,
                    "SELECT " + (char)96 + "Data" + (char)96 + " FROM " + (char)96 + "_Streams" + (char)96
                    + " WHERE " + (char)96 + "Name" + (char)96 + " = 'payload.cab'", out view), "Open stream view");
                Check(MsiViewExecute(view, 0), "Execute stream view");
                Check(MsiViewFetch(view, out record), "Find embedded cabinet");
                using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[65536];
                    while (true)
                    {
                        uint count = (uint)buffer.Length;
                        var result = MsiRecordReadStream(record, 1, buffer, ref count);
                        if (result != 0 && result != 234) Check(result, "Read embedded cabinet");
                        if (count == 0) break;
                        if (count > buffer.Length) throw new InvalidDataException("Invalid cabinet stream length.");
                        output.Write(buffer, 0, (int)count);
                    }
                }
            }
            finally
            {
                if (record != 0) MsiCloseHandle(record);
                if (view != 0) MsiCloseHandle(view);
                if (database != 0) MsiCloseHandle(database);
            }
        }
    }
}
'@
}
[DesktopOrganizer.InstallerValidation.NativeStreams]::ExportCabinet($msi, (Join-Path $verify 'payload.cab'))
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
    InstallExecuted = $false; FullIceValidation = 'Not run'; CabinetExport = 'Read-only system MSI API'
}
$report | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'verification.json') -Encoding utf8
"$hash  $([IO.Path]::GetFileName($msi))" | Set-Content -LiteralPath ($msi + '.sha256') -Encoding ascii
$report | ConvertTo-Json
