param(
    [Parameter(Mandatory = $true)][string]$PackagePath,
    [Parameter(Mandatory = $true)][string]$HelperScriptPath,
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$OutputDirectory
)
# Run with Windows PowerShell 5.1, matching the production update helper.
# Extract only validation functions; never execute the installation entry point.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -ne 5 -or -not [Environment]::Is64BitProcess) {
    throw 'Update validation checks require Windows PowerShell 5.1 x64.'
}
$PackagePath = (Resolve-Path -LiteralPath $PackagePath).Path
$HelperScriptPath = (Resolve-Path -LiteralPath $HelperScriptPath).Path
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Check output directory must not already exist.' }
[void][IO.Directory]::CreateDirectory($OutputDirectory)
$checks = New-Object 'System.Collections.Generic.List[string]'
function Assert-Check([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw ('FAIL: ' + $Message) }
    $checks.Add($Message)
    Write-Host ('PASS: ' + $Message)
}
function Assert-Rejected([scriptblock]$Action, [string]$ExpectedText, [string]$Message) {
    $failure = $null
    try { & $Action | Out-Null } catch { $failure = $_.Exception.Message }
    if ($null -eq $failure -or -not $failure.Contains($ExpectedText)) {
        throw ('FAIL: ' + $Message + '; actual error: ' + $failure)
    }
    Assert-Check ($null -ne $failure -and $failure.Contains($ExpectedText)) $Message
}

$tokens = $null
$parseErrors = $null
$helperSource = [IO.File]::ReadAllText($HelperScriptPath, [Text.Encoding]::UTF8)
$ast = [Management.Automation.Language.Parser]::ParseInput($helperSource, [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count -gt 0) { throw (($parseErrors | ForEach-Object Message) -join [Environment]::NewLine) }
$reader = @($ast.FindAll({ param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Read-MsiProperty'
}, $false))
if ($reader.Count -ne 1) { throw 'Expected one production Read-MsiProperty function.' }
. ([scriptblock]::Create($reader[0].Extent.Text))

# This product identity is an existing installer contract, independent of the helper's hash calculation.
$expectedUpgradeCode = '{724E3A37-2349-A5F0-C908-D76746FDB96D}'
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $null
try {
    $database = $installer.OpenDatabase($PackagePath, 0)
    $versionOutput = @(Read-MsiProperty $database 'ProductVersion')
    Assert-Check ($versionOutput.Count -eq 1 -and $versionOutput[0] -is [string]) 'ProductVersion returns exactly one string without COM null output'
    Assert-Check ($versionOutput[0] -ceq $Version) 'Package version matches the release version'
    $upgradeOutput = @(Read-MsiProperty $database 'UpgradeCode')
    Assert-Check ($upgradeOutput.Count -eq 1 -and $upgradeOutput[0] -is [string]) 'UpgradeCode returns exactly one string without COM null output'
    Assert-Check ($upgradeOutput[0] -ieq $expectedUpgradeCode) 'Package keeps the existing product upgrade identity'

    $validator = @($ast.FindAll({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Assert-MsiPackageIdentity'
    }, $false))
    if ($validator.Count -ne 1) { throw 'Expected one production Assert-MsiPackageIdentity function.' }
    . ([scriptblock]::Create($validator[0].Extent.Text))
    $validationOutput = @(Assert-MsiPackageIdentity $database $Version $expectedUpgradeCode)
    Assert-Check ($validationOutput.Count -eq 0) 'The real x64 release package passes the production identity and architecture checks'
    $wrongVersion = if ($Version -eq '0.0.0') { '0.0.1' } else { '0.0.0' }
    Assert-Rejected { Assert-MsiPackageIdentity $database $wrongVersion $expectedUpgradeCode } $wrongVersion 'A different requested version is rejected'
    $wrongProduct = '{00000000-0000-0000-0000-000000000000}'
    Assert-Rejected { Assert-MsiPackageIdentity $database $Version $wrongProduct } $wrongProduct 'A different product identity is rejected'
    Assert-Rejected { Read-MsiProperty $database '__MissingFixtureProperty__' } '__MissingFixtureProperty__' 'Missing MSI properties are rejected'
    Assert-Check ((Read-MsiProperty $database 'ProductVersion') -ceq $Version) 'Properties remain readable after a rejected validation'

    # A minimal MSI fixture exercises the architecture guard without registering or installing a product.
    $fixturePath = Join-Path $OutputDirectory 'wrong-architecture.msi'
    $fixture = $null
    $summary = $null
    try {
        $fixture = $installer.OpenDatabase($fixturePath, 3)
        $sql = 'CREATE TABLE ~Property~ (~Property~ CHAR(72) NOT NULL, ~Value~ CHAR(0) NOT NULL PRIMARY KEY ~Property~)'
        $view = $fixture.OpenView($sql.Replace('~', [string][char]96))
        try { [void]$view.Execute() } finally { [void]$view.Close(); [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view) }
        foreach ($property in @(@('ProductVersion', $Version), @('UpgradeCode', $expectedUpgradeCode))) {
            $view = $fixture.OpenView('INSERT INTO ~Property~ (~Property~, ~Value~) VALUES (?, ?)'.Replace('~', [string][char]96))
            $record = $installer.CreateRecord(2)
            try {
                [void]$record.GetType().InvokeMember('StringData', 'SetProperty', $null, $record, @(1, $property[0]))
                [void]$record.GetType().InvokeMember('StringData', 'SetProperty', $null, $record, @(2, $property[1]))
                [void]$view.Execute($record)
            } finally {
                [void]$view.Close()
                [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($record)
                [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)
            }
        }
        $summary = $fixture.SummaryInformation(1)
        [void]$summary.GetType().InvokeMember('Property', 'SetProperty', $null, $summary, @(7, 'Intel;2052'))
        [void]$summary.Persist()
        [void]$fixture.Commit()
    } finally {
        if ($null -ne $summary) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($summary) }
        if ($null -ne $fixture) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($fixture) }
    }
    # Reopen the committed fixture read-only, exactly as the updater opens its package.
    $fixture = $null
    try {
        $fixture = $installer.OpenDatabase($fixturePath, 0)
        Assert-Rejected { Assert-MsiPackageIdentity $fixture $Version $expectedUpgradeCode } 'x64' 'A non-x64 MSI is rejected even when version and product match'
    } finally {
        if ($null -ne $fixture) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($fixture) }
    }
} finally {
    if ($null -ne $database) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($database) }
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer)
}
[pscustomobject]@{ Checks=$checks.Count; Passed=@($checks.ToArray()); PowerShell=$PSVersionTable.PSVersion.ToString();
    Package=$PackagePath; Helper=$HelperScriptPath; InstallExecuted=$false } | ConvertTo-Json -Depth 4 |
    Set-Content -LiteralPath (Join-Path $OutputDirectory 'verification.json') -Encoding UTF8
Write-Host ('PASS: ' + $checks.Count + ' update-helper validation checks; no installation executed.')
