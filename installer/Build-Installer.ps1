param(
    [Parameter(Mandatory = $true)][string]$SourceDirectory,
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [string]$Version
)
# 使用 Windows 自带工具，不下载依赖，也不执行安装。
$ErrorActionPreference = 'Stop'
$SourceDirectory = (Resolve-Path -LiteralPath $SourceDirectory).Path
# 以待打包产物为准，避免源码已升版但仍在打包旧程序。
$mainExe = Join-Path $SourceDirectory 'DesktopOrganizer.exe'
$mainDll = Join-Path $SourceDirectory 'DesktopOrganizer.dll'
if (!(Test-Path -LiteralPath $mainExe -PathType Leaf) -or !(Test-Path -LiteralPath $mainDll -PathType Leaf)) {
    throw '发布目录必须包含 DesktopOrganizer.exe 和 DesktopOrganizer.dll。'
}
$exeInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($mainExe)
$dllInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($mainDll)
$artifactVersion = '{0}.{1}.{2}' -f $exeInfo.FileMajorPart, $exeInfo.FileMinorPart, $exeInfo.FileBuildPart
if ($exeInfo.ProductVersion -notmatch '^\d+\.\d+\.\d+(\+[0-9A-Za-z.-]+)?$' -or
    $exeInfo.ProductVersion.Split('+')[0] -cne $artifactVersion -or $exeInfo.FilePrivatePart -ne 0 -or
    $exeInfo.FileMajorPart -gt 255 -or $exeInfo.FileMinorPart -gt 255 -or $exeInfo.FileBuildPart -gt 65535) {
    throw 'MSI 发布版本必须为三段数字（主/次版本不超过 255，修订号不超过 65535），预发布版本请先改为正式版本。'
}
if ($exeInfo.ProductVersion -cne $dllInfo.ProductVersion -or $exeInfo.FileVersion -cne $dllInfo.FileVersion) {
    throw '主程序 EXE 与 DLL 的版本不一致，请重新发布到同一目录。'
}
if ($PSBoundParameters.ContainsKey('Version') -and $Version -cne $artifactVersion) {
    throw ('指定版本 ' + $Version + ' 与待打包程序版本 ' + $artifactVersion + ' 不一致。')
}
$Version = $artifactVersion
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $OutputDirectory) { throw '输出目录必须是新目录，避免覆盖已有安装包。' }
New-Item -ItemType Directory -Path $OutputDirectory | Out-Null
$buildDirectory = Join-Path $OutputDirectory 'build'
New-Item -ItemType Directory -Path $buildDirectory | Out-Null
$msiPath = Join-Path $OutputDirectory ('DesktopOrganizer-' + $Version + '-win-x64.msi')
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.OpenDatabase($msiPath, 3)

function Execute-Sql([string]$Sql) {
    $view = $database.OpenView($Sql.Replace('~', [string][char]96))
    try { $null = $view.Execute() } finally { $null = $view.Close() }
}
function Add-Row([string]$Table, [string[]]$Columns, [object[]]$Values) {
    $columnSql = ($Columns | ForEach-Object { '~' + $_ + '~' }) -join ', '
    $parameters = ($Values | ForEach-Object { '?' }) -join ', '
    $sql = 'INSERT INTO ~' + $Table + '~ (' + $columnSql + ') VALUES (' + $parameters + ')'
    $view = $database.OpenView($sql.Replace('~', [string][char]96))
    $record = $installer.CreateRecord($Values.Count)
    try {
        for ($i = 0; $i -lt $Values.Count; $i++) {
            if ($null -ne $Values[$i]) { $record.GetType().InvokeMember('StringData', 'SetProperty', $null, $record, @(($i + 1), [string]$Values[$i])) | Out-Null }
        }
        $null = $view.Execute($record)
    } finally { $null = $view.Close() }
}
function Add-Stream([string]$Table, [string]$Name, [string]$Path) {
    $sql = 'INSERT INTO ~' + $Table + '~ (~Name~, ~Data~) VALUES (?, ?)'
    $view = $database.OpenView($sql.Replace('~', [string][char]96))
    $record = $installer.CreateRecord(2)
    $record.GetType().InvokeMember('StringData', 'SetProperty', $null, $record, @(1, $Name)) | Out-Null
    $null = $record.SetStream(2, $Path)
    try { $null = $view.Execute($record) } finally { $null = $view.Close() }
}
function Stable-Guid([string]$Key) {
    $bytes = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes('DesktopOrganizer/installer/v1/' + $Key.ToLowerInvariant()))
    return ([guid]::new([byte[]]$bytes[0..15])).ToString('B').ToUpperInvariant()
}
$nl = [Environment]::NewLine
[IO.File]::WriteAllText((Join-Path $buildDirectory '_ForceCodepage.idt'), ($nl + $nl + '936' + [char]9 + '_ForceCodepage' + $nl), [Text.Encoding]::ASCII)
$database.Import($buildDirectory, '_ForceCodepage.idt')
$schemas = @(
    'CREATE TABLE ~Property~ (~Property~ CHAR(72) NOT NULL, ~Value~ CHAR(0) NOT NULL PRIMARY KEY ~Property~)',
    'CREATE TABLE ~Directory~ (~Directory~ CHAR(72) NOT NULL, ~Directory_Parent~ CHAR(72), ~DefaultDir~ CHAR(255) NOT NULL PRIMARY KEY ~Directory~)',
    'CREATE TABLE ~Component~ (~Component~ CHAR(72) NOT NULL, ~ComponentId~ CHAR(38), ~Directory_~ CHAR(72) NOT NULL, ~Attributes~ SHORT NOT NULL, ~Condition~ CHAR(255), ~KeyPath~ CHAR(72) PRIMARY KEY ~Component~)',
    'CREATE TABLE ~Feature~ (~Feature~ CHAR(38) NOT NULL, ~Feature_Parent~ CHAR(38), ~Title~ CHAR(64), ~Description~ CHAR(255), ~Display~ SHORT, ~Level~ SHORT NOT NULL, ~Directory_~ CHAR(72), ~Attributes~ SHORT NOT NULL PRIMARY KEY ~Feature~)',
    'CREATE TABLE ~FeatureComponents~ (~Feature_~ CHAR(38) NOT NULL, ~Component_~ CHAR(72) NOT NULL PRIMARY KEY ~Feature_~, ~Component_~)',
    'CREATE TABLE ~File~ (~File~ CHAR(72) NOT NULL, ~Component_~ CHAR(72) NOT NULL, ~FileName~ CHAR(255) NOT NULL, ~FileSize~ LONG NOT NULL, ~Version~ CHAR(72), ~Language~ CHAR(20), ~Attributes~ SHORT, ~Sequence~ SHORT NOT NULL PRIMARY KEY ~File~)',
    'CREATE TABLE ~MsiFileHash~ (~File_~ CHAR(72) NOT NULL, ~Options~ SHORT NOT NULL, ~HashPart1~ LONG NOT NULL, ~HashPart2~ LONG NOT NULL, ~HashPart3~ LONG NOT NULL, ~HashPart4~ LONG NOT NULL PRIMARY KEY ~File_~)',
    'CREATE TABLE ~Media~ (~DiskId~ SHORT NOT NULL, ~LastSequence~ SHORT NOT NULL, ~DiskPrompt~ CHAR(64), ~Cabinet~ CHAR(255), ~VolumeLabel~ CHAR(32), ~Source~ CHAR(72) PRIMARY KEY ~DiskId~)',
    'CREATE TABLE ~Registry~ (~Registry~ CHAR(72) NOT NULL, ~Root~ SHORT NOT NULL, ~Key~ CHAR(255) NOT NULL, ~Name~ CHAR(255), ~Value~ CHAR(0), ~Component_~ CHAR(72) NOT NULL PRIMARY KEY ~Registry~)',
    'CREATE TABLE ~Shortcut~ (~Shortcut~ CHAR(72) NOT NULL, ~Directory_~ CHAR(72) NOT NULL, ~Name~ CHAR(128) NOT NULL, ~Component_~ CHAR(72) NOT NULL, ~Target~ CHAR(255) NOT NULL, ~Arguments~ CHAR(255), ~Description~ CHAR(255), ~Hotkey~ SHORT, ~Icon_~ CHAR(72), ~IconIndex~ SHORT, ~ShowCmd~ SHORT, ~WkDir~ CHAR(72) PRIMARY KEY ~Shortcut~)',
    'CREATE TABLE ~Icon~ (~Name~ CHAR(72) NOT NULL, ~Data~ OBJECT NOT NULL PRIMARY KEY ~Name~)',
    'CREATE TABLE ~RemoveFile~ (~FileKey~ CHAR(72) NOT NULL, ~Component_~ CHAR(72) NOT NULL, ~FileName~ CHAR(255), ~DirProperty~ CHAR(72) NOT NULL, ~InstallMode~ SHORT NOT NULL PRIMARY KEY ~FileKey~)',
    'CREATE TABLE ~Upgrade~ (~UpgradeCode~ CHAR(38) NOT NULL, ~VersionMin~ CHAR(20), ~VersionMax~ CHAR(20), ~Language~ CHAR(255), ~Attributes~ LONG NOT NULL, ~Remove~ CHAR(255), ~ActionProperty~ CHAR(72) NOT NULL PRIMARY KEY ~UpgradeCode~, ~VersionMin~, ~VersionMax~, ~Language~, ~Attributes~)',
    'CREATE TABLE ~LaunchCondition~ (~Condition~ CHAR(255) NOT NULL, ~Description~ CHAR(255) NOT NULL PRIMARY KEY ~Condition~)',
    'CREATE TABLE ~InstallExecuteSequence~ (~Action~ CHAR(72) NOT NULL, ~Condition~ CHAR(255), ~Sequence~ SHORT PRIMARY KEY ~Action~)',
    'CREATE TABLE ~InstallUISequence~ (~Action~ CHAR(72) NOT NULL, ~Condition~ CHAR(255), ~Sequence~ SHORT PRIMARY KEY ~Action~)',
    'CREATE TABLE ~TextStyle~ (~TextStyle~ CHAR(72) NOT NULL, ~FaceName~ CHAR(32) NOT NULL, ~Size~ SHORT NOT NULL, ~Color~ LONG, ~StyleBits~ SHORT PRIMARY KEY ~TextStyle~)',
    'CREATE TABLE ~Dialog~ (~Dialog~ CHAR(72) NOT NULL, ~HCentering~ SHORT NOT NULL, ~VCentering~ SHORT NOT NULL, ~Width~ SHORT NOT NULL, ~Height~ SHORT NOT NULL, ~Attributes~ LONG, ~Title~ CHAR(128), ~Control_First~ CHAR(50) NOT NULL, ~Control_Default~ CHAR(50), ~Control_Cancel~ CHAR(50) PRIMARY KEY ~Dialog~)',
    'CREATE TABLE ~Control~ (~Dialog_~ CHAR(72) NOT NULL, ~Control~ CHAR(50) NOT NULL, ~Type~ CHAR(20) NOT NULL, ~X~ SHORT NOT NULL, ~Y~ SHORT NOT NULL, ~Width~ SHORT NOT NULL, ~Height~ SHORT NOT NULL, ~Attributes~ LONG, ~Property~ CHAR(72), ~Text~ CHAR(0), ~Control_Next~ CHAR(50), ~Help~ CHAR(50) PRIMARY KEY ~Dialog_~, ~Control~)',
    'CREATE TABLE ~ControlEvent~ (~Dialog_~ CHAR(72) NOT NULL, ~Control_~ CHAR(50) NOT NULL, ~Event~ CHAR(50) NOT NULL, ~Argument~ CHAR(255) NOT NULL, ~Condition~ CHAR(255), ~Ordering~ SHORT PRIMARY KEY ~Dialog_~, ~Control_~, ~Event~, ~Argument~, ~Condition~)',
    'CREATE TABLE ~EventMapping~ (~Dialog_~ CHAR(72) NOT NULL, ~Control_~ CHAR(50) NOT NULL, ~Event~ CHAR(50) NOT NULL, ~Attribute~ CHAR(50) NOT NULL PRIMARY KEY ~Dialog_~, ~Control_~, ~Event~)'
)
foreach ($schema in $schemas) { Execute-Sql $schema }
$upgradeCode = Stable-Guid 'UpgradeCode'
$properties = [ordered]@{
    ProductCode = [guid]::NewGuid().ToString('B').ToUpperInvariant(); UpgradeCode = $upgradeCode
    ProductName = '桌面整理工具'; ProductVersion = $Version; ProductLanguage = '2052'
    Manufacturer = '桌面整理工具'; DefaultUIFont = 'Body'; INSTALLLEVEL = '1'
    ARPPRODUCTICON = 'AppIcon'; ARPNOMODIFY = '1'; MSIRESTARTMANAGERCONTROL = 'DisableShutdown'
    SecureCustomProperties = 'OLDPRODUCTS;NEWERPRODUCTS;INSTALLDIR'
}
foreach ($property in $properties.GetEnumerator()) { Add-Row Property @('Property','Value') @($property.Key,$property.Value) }
Add-Row LaunchCondition @('Condition','Description') @('Installed OR VersionNT64', '此安装包需要 64 位 Windows。')
Add-Row LaunchCondition @('Condition','Description') @('NOT NEWERPRODUCTS', '已安装较新版本，请使用较新版本的安装包。')
Add-Row Upgrade @('UpgradeCode','VersionMin','VersionMax','Language','Attributes','Remove','ActionProperty') @($upgradeCode,$null,$Version,$null,256,$null,'OLDPRODUCTS')
Add-Row Upgrade @('UpgradeCode','VersionMin','VersionMax','Language','Attributes','Remove','ActionProperty') @($upgradeCode,$Version,$null,$null,2,$null,'NEWERPRODUCTS')
Add-Row Directory @('Directory','Directory_Parent','DefaultDir') @('TARGETDIR',$null,'SourceDir')
Add-Row Directory @('Directory','Directory_Parent','DefaultDir') @('LocalAppDataFolder','TARGETDIR','.')
Add-Row Directory @('Directory','Directory_Parent','DefaultDir') @('INSTALLDIR','LocalAppDataFolder','DESKORG|DesktopOrganizer')
Add-Row Directory @('Directory','Directory_Parent','DefaultDir') @('DesktopFolder','TARGETDIR','.')
Add-Row Directory @('Directory','Directory_Parent','DefaultDir') @('ProgramMenuFolder','TARGETDIR','.')
Add-Row Directory @('Directory','Directory_Parent','DefaultDir') @('AppProgramMenu','ProgramMenuFolder','DESKORG|桌面整理工具')
Add-Row Feature @('Feature','Title','Description','Display','Level','Directory_','Attributes') @('MainFeature','桌面整理工具','主程序、运行时及快捷方式',0,1,'INSTALLDIR',0)
$directoryIds = @{ '' = 'INSTALLDIR' }
function Ensure-Directory([string]$Relative) {
    if ($directoryIds.ContainsKey($Relative)) { return $directoryIds[$Relative] }
    $parentId = Ensure-Directory ([IO.Path]::GetDirectoryName($Relative))
    $id = 'D' + ($directoryIds.Count.ToString('D5'))
    Add-Row Directory @('Directory','Directory_Parent','DefaultDir') @($id,$parentId,($id + '|' + [IO.Path]::GetFileName($Relative)))
    $directoryIds[$Relative] = $id
    return $id
}
# 配置由程序首次启动生成，不纳入 MSI 所有权。
$files = @(Get-ChildItem -LiteralPath $SourceDirectory -Recurse -File | Where-Object { $_.Name -notin @('appsettings.json','使用说明.txt') -and $_.Extension -ne '.pdb' } | Sort-Object FullName)
$ddf = [Collections.Generic.List[string]]::new()
$ddf.Add('.OPTION EXPLICIT')
$ddf.Add('.Set CabinetNameTemplate=payload.cab')
$ddf.Add('.Set DiskDirectoryTemplate="' + $buildDirectory + '"')
$ddf.Add('.Set Cabinet=on')
$ddf.Add('.Set Compress=on')
$ddf.Add('.Set CompressionType=MSZIP')
$ddf.Add('.Set MaxDiskSize=0')
$ddf.Add('.Set RptFileName="' + (Join-Path $buildDirectory 'cabinet.rpt') + '"')
$ddf.Add('.Set InfFileName="' + (Join-Path $buildDirectory 'cabinet.inf') + '"')
$manifest = @()
$sequence = 0
$mainFileId = $null
foreach ($file in $files) {
    $sequence++
    $relative = [IO.Path]::GetRelativePath($SourceDirectory,$file.FullName)
    $directoryId = Ensure-Directory ([IO.Path]::GetDirectoryName($relative))
    $identity = (Stable-Guid $relative).Replace('-','').Trim('{}')
    $id = 'F' + $identity
    $component = 'C' + $identity
    $registry = 'R' + $identity
    Add-Row Component @('Component','ComponentId','Directory_','Attributes','KeyPath') @($component,(Stable-Guid $relative),$directoryId,260,$registry)
    Add-Row Registry @('Registry','Root','Key','Name','Value','Component_') @($registry,1,'Software\DesktopOrganizer\Installer\Components',$component,'1',$component)
    Add-Row FeatureComponents @('Feature_','Component_') @('MainFeature',$component)
    $fileVersion = $null
    $language = $null
    try { $fileVersion = $installer.FileVersion($file.FullName, $false); $language = $installer.FileVersion($file.FullName, $true) } catch { }
    if ([string]::IsNullOrEmpty($fileVersion)) {
        $fileVersion = $null
        $language = $null
        $hash = $installer.FileHash($file.FullName, 0)
        Add-Row MsiFileHash @('File_','Options','HashPart1','HashPart2','HashPart3','HashPart4') @($id,0,$hash.IntegerData(1),$hash.IntegerData(2),$hash.IntegerData(3),$hash.IntegerData(4))
    }
    Add-Row File @('File','Component_','FileName','FileSize','Version','Language','Attributes','Sequence') @($id,$component,('F' + $sequence.ToString('D5') + '|' + $file.Name),$file.Length,$fileVersion,$language,512,$sequence)
    $ddf.Add('"' + $file.FullName + '" ' + $id)
    $manifest += [pscustomobject]@{ Id = $id; Path = $relative; Bytes = $file.Length; SHA256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash }
    if ($relative -eq 'DesktopOrganizer.exe') { $mainFileId = $id }
}
if (!$mainFileId) { throw '发布目录缺少 DesktopOrganizer.exe' }
Add-Row Component @('Component','ComponentId','Directory_','Attributes','KeyPath') @('C_Shortcuts',(Stable-Guid 'shortcuts'),'INSTALLDIR',260,'R_Shortcuts')
Add-Row Registry @('Registry','Root','Key','Name','Value','Component_') @('R_Shortcuts',1,'Software\DesktopOrganizer\Installer','InstallDirectory','[INSTALLDIR]','C_Shortcuts')
Add-Row FeatureComponents @('Feature_','Component_') @('MainFeature','C_Shortcuts')
foreach ($shortcut in @(@('DesktopShortcut','DesktopFolder'),@('MenuShortcut','AppProgramMenu'))) {
    Add-Row Shortcut @('Shortcut','Directory_','Name','Component_','Target','Description','Icon_','IconIndex','ShowCmd','WkDir') @($shortcut[0],$shortcut[1],'DESKORG|桌面整理工具','C_Shortcuts',('[#' + $mainFileId + ']'),'桌面整理工具','AppIcon',0,1,'INSTALLDIR')
}
Add-Row RemoveFile @('FileKey','Component_','DirProperty','InstallMode') @('RemoveMenuFolder','C_Shortcuts','AppProgramMenu',2)
Add-Stream Icon 'AppIcon' (Join-Path $SourceDirectory 'Assets/app-v2.ico')

function Add-Sequence([string]$Table, [string]$Action, [int]$Number, [string]$Condition = '') {
    Add-Row $Table @('Action','Condition','Sequence') @($Action,$Condition,$Number)
}
$executeActions = [ordered]@{ FindRelatedProducts=25; LaunchConditions=100; ValidateProductID=700; CostInitialize=800; FileCost=900; CostFinalize=1000; InstallValidate=1400; InstallInitialize=1500; ProcessComponents=1600; UnpublishFeatures=1800; RemoveRegistryValues=2600; RemoveShortcuts=3200; RemoveFiles=3500; RemoveFolders=3600; CreateFolders=3700; InstallFiles=4000; CreateShortcuts=4500; WriteRegistryValues=5000; RegisterUser=6000; RegisterProduct=6100; PublishFeatures=6300; PublishProduct=6400; InstallFinalize=6600 }
foreach ($action in $executeActions.GetEnumerator()) { Add-Sequence InstallExecuteSequence $action.Key $action.Value }
Add-Sequence InstallExecuteSequence RemoveExistingProducts 1510 'OLDPRODUCTS'
foreach ($action in @('FindRelatedProducts','LaunchConditions','CostInitialize','FileCost','CostFinalize')) { Add-Sequence InstallUISequence $action $executeActions[$action] }
Add-Sequence InstallUISequence WelcomeDlg 1300 'NOT Installed'
Add-Sequence InstallUISequence MaintenanceDlg 1301 'Installed AND NOT RESUME AND NOT Preselected'
Add-Sequence InstallUISequence ProgressDlg 1400
Add-Sequence InstallUISequence ExecuteAction 1500
Add-Sequence InstallUISequence ExitDlg -1
Add-Sequence InstallUISequence UserExitDlg -2
Add-Sequence InstallUISequence FatalDlg -3
Add-Row TextStyle @('TextStyle','FaceName','Size','Color','StyleBits') @('Body','Microsoft YaHei UI',9,2500134,0)
Add-Row TextStyle @('TextStyle','FaceName','Size','Color','StyleBits') @('Heading','Microsoft YaHei UI',16,2500134,1)
function Add-Dialog([string]$Name, [string]$First, [string]$Default, [string]$Cancel, [int]$Attributes = 3) {
    Add-Row Dialog @('Dialog','HCentering','VCentering','Width','Height','Attributes','Title','Control_First','Control_Default','Control_Cancel') @($Name,50,50,390,280,$Attributes,'桌面整理工具 安装程序',$First,$Default,$Cancel)
}
function Add-Control([string]$Dialog, [string]$Name, [string]$Type, [int]$X, [int]$Y, [int]$Width, [int]$Height, [string]$Text = '', [string]$Property = '', [string]$Next = '', [int]$Attributes = 3) {
    Add-Row Control @('Dialog_','Control','Type','X','Y','Width','Height','Attributes','Property','Text','Control_Next') @($Dialog,$Name,$Type,$X,$Y,$Width,$Height,$Attributes,$Property,$Text,$Next)
}
function Add-Event([string]$Dialog, [string]$Control, [string]$Event, [string]$Argument, [int]$Order = 1, [string]$Condition = '1') {
    Add-Row ControlEvent @('Dialog_','Control_','Event','Argument','Condition','Ordering') @($Dialog,$Control,$Event,$Argument,$Condition,$Order)
}
function Add-Heading([string]$Dialog, [string]$Heading, [string]$Description) {
    Add-Control $Dialog Heading Text 22 20 346 30 ('{\Heading}' + $Heading)
    Add-Control $Dialog Description Text 22 57 346 42 $Description
    Add-Control $Dialog Separator Line 0 237 390 1
    Add-Control $Dialog Footer Text 22 249 180 16 ('桌面整理工具  ' + $Version + '  ·  x64')
}
Add-Dialog WelcomeDlg InstallDirectory Install Cancel
Add-Heading WelcomeDlg '让桌面更有序' '安装桌面整理工具，快速访问应用、目录和浏览器页面。'
Add-Control WelcomeDlg DirectoryLabel Text 22 107 346 17 '安装目录（当前用户）'
Add-Control WelcomeDlg InstallDirectory PathEdit 22 130 346 22 '' INSTALLDIR Install
Add-Control WelcomeDlg Detail Text 22 167 346 52 ('将创建桌面和开始菜单快捷方式。已包含 .NET 运行时。' + $nl + '安装前请从托盘退出旧版；已有偏好设置会保留。')
Add-Control WelcomeDlg Install PushButton 215 246 72 23 '安装(&I)' '' Cancel
Add-Control WelcomeDlg Cancel PushButton 297 246 72 23 '取消' '' InstallDirectory
Add-Event WelcomeDlg Install SetTargetPath INSTALLDIR 1
Add-Event WelcomeDlg Install EndDialog Return 2
Add-Event WelcomeDlg Cancel EndDialog Exit
Add-Dialog MaintenanceDlg Repair Repair Cancel
Add-Heading MaintenanceDlg '管理桌面整理工具' '可以修复程序文件，或卸载当前用户安装的桌面整理工具。'
Add-Control MaintenanceDlg Detail Text 22 110 346 55 ('修复和卸载均保留用户偏好文件。' + $nl + '卸载前请退出程序，并在设置中关闭开机自启。')
Add-Control MaintenanceDlg Repair PushButton 22 184 100 25 '修复(&R)' '' Remove
Add-Control MaintenanceDlg Remove PushButton 136 184 100 25 '卸载(&U)' '' Cancel
Add-Control MaintenanceDlg Cancel PushButton 297 246 72 23 '取消' '' Repair
Add-Event MaintenanceDlg Repair '[REINSTALL]' ALL 1
Add-Event MaintenanceDlg Repair '[REINSTALLMODE]' omus 2
Add-Event MaintenanceDlg Repair EndDialog Return 3
Add-Event MaintenanceDlg Remove '[REMOVE]' ALL 1
Add-Event MaintenanceDlg Remove EndDialog Return 2
Add-Event MaintenanceDlg Cancel EndDialog Exit
Add-Dialog ProgressDlg Cancel '' Cancel 1
Add-Heading ProgressDlg '正在处理' '正在安装、修复或移除程序文件，请稍候。'
Add-Control ProgressDlg Progress ProgressBar 22 120 346 17 '' '' '' 65539
Add-Control ProgressDlg ActionText Text 22 153 346 45 ''
Add-Control ProgressDlg Cancel PushButton 297 246 72 23 '取消' '' Cancel
Add-Event ProgressDlg Cancel EndDialog Exit
Add-Row EventMapping @('Dialog_','Control_','Event','Attribute') @('ProgressDlg','Progress','SetProgress','Progress')
Add-Row EventMapping @('Dialog_','Control_','Event','Attribute') @('ProgressDlg','ActionText','ActionText','Text')
foreach ($result in @(@('ExitDlg','处理完成','安装或维护操作已完成。安装后可从桌面或开始菜单打开程序。'),@('UserExitDlg','安装已取消','操作已取消。可以稍后重新运行此安装包。'),@('FatalDlg','安装未完成','安装程序遇到错误。请确认程序已退出、目标目录可写，然后重试。'))) {
    Add-Dialog $result[0] Finish Finish Finish
    Add-Heading $result[0] $result[1] $result[2]
    Add-Control $result[0] Finish PushButton 297 246 72 23 '完成' '' Finish
    Add-Event $result[0] Finish EndDialog Return
}
$ddfPath = Join-Path $buildDirectory 'payload.ddf'
$ansi = [Text.Encoding]::GetEncoding([Globalization.CultureInfo]::CurrentCulture.TextInfo.ANSICodePage)
[IO.File]::WriteAllLines($ddfPath, $ddf, $ansi)
& "$env:SystemRoot/System32/makecab.exe" /F $ddfPath /V1 *> (Join-Path $buildDirectory 'makecab.log')
if ($LASTEXITCODE -ne 0) { throw 'CAB 压缩失败，请检查 build/makecab.log。' }
Add-Row Media @('DiskId','LastSequence','Cabinet') @(1,$sequence,'#payload.cab')
Add-Stream _Streams 'payload.cab' (Join-Path $buildDirectory 'payload.cab')
$summary = $database.SummaryInformation(20)
$summaryValues = @{ 1=936; 2='桌面整理工具安装包'; 3='桌面整理工具'; 4='桌面整理工具'; 5='Installer'; 7='x64;2052'; 9=[guid]::NewGuid().ToString('B').ToUpperInvariant(); 14=500; 15=10; 18='DesktopOrganizer MSI packager'; 19=2 }
foreach ($item in $summaryValues.GetEnumerator()) { $summary.GetType().InvokeMember('Property','SetProperty',$null,$summary,@([int]$item.Key,$item.Value)) | Out-Null }
$summary.Persist()
$database.Commit()
[Runtime.InteropServices.Marshal]::FinalReleaseComObject($summary) | Out-Null
[Runtime.InteropServices.Marshal]::FinalReleaseComObject($database) | Out-Null
[Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer) | Out-Null
[GC]::Collect()
[GC]::WaitForPendingFinalizers()
$manifest | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'payload-manifest.json') -Encoding utf8
$properties | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $OutputDirectory 'package-properties.json') -Encoding utf8
$hash = (Get-FileHash -LiteralPath $msiPath -Algorithm SHA256).Hash
"$hash  $([IO.Path]::GetFileName($msiPath))" | Set-Content -LiteralPath ($msiPath + '.sha256') -Encoding ascii
[pscustomobject]@{ Package = $msiPath; Files = $sequence; SizeMB = [math]::Round((Get-Item -LiteralPath $msiPath).Length / 1MB,1); SHA256 = $hash } | ConvertTo-Json
