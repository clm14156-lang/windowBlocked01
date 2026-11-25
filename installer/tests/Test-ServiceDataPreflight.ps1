param([Parameter(Mandatory)][string]$ServicePayload)

# Run the same native helper wrappers as Inno/standalone registration. Read-only
# Preflight and an invalid action only; never invoke Prepare/Activate or install.
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$stagedService = (Resolve-Path -LiteralPath $ServicePayload).ProviderPath
foreach ($spec in @(
    @{ Path='installer\InstallerLifecycle.ps1'; Name='Invoke-StagedDataPreflight' },
    @{ Path='scripts\Install-FocusAppService.ps1'; Name='Invoke-FocusAppDataMaintenance' }
)) {
    $tokens=$null; $errors=$null
    $ast=[Management.Automation.Language.Parser]::ParseFile((Join-Path $repo $spec.Path), [ref]$tokens, [ref]$errors)
    if ($errors) { throw ($errors | Out-String) }
    $definition=$ast.FindAll({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $spec.Name
    }, $false)
    . ([scriptblock]::Create($definition.Extent.Text))
}
$programData=[Environment]::GetFolderPath('CommonApplicationData')
$beforeAcl=(Get-Acl -LiteralPath $programData).Sddl
$data=Join-Path $programData 'FocusApp'
$maintenance=Join-Path $programData 'FocusApp.Maintenance'
$beforePaths=@([IO.Directory]::Exists($data), [IO.Directory]::Exists($maintenance)) -join ','
$serviceRegistry='HKLM:\SYSTEM\CurrentControlSet\Services\FocusAppService'
function Read-ServiceConfig {
    if (Test-Path -LiteralPath $serviceRegistry) {
        Get-ItemProperty -LiteralPath $serviceRegistry | Select-Object ImagePath,ObjectName,Start | ConvertTo-Json -Compress
    } else { 'missing' }
}
$beforeService=Read-ServiceConfig
Invoke-StagedDataPreflight
Invoke-FocusAppDataMaintenance (Join-Path $stagedService 'FocusApp.Service.exe') 'Preflight'
try {
    Invoke-FocusAppDataMaintenance (Join-Path $stagedService 'FocusApp.Service.exe') 'Unsupported'
    throw 'Expected an invalid-action error.'
} catch {
    # Chinese suffix is checked by its Unicode value to keep this script usable
    # with Windows PowerShell 5.1 even when stored as UTF-8 without BOM.
    $expected=-join ([char[]](0x4E0D,0x652F,0x6301))
    if ($_.Exception.Message -notlike 'FOCUSTIME_DATA_MAINTENANCE:*Unsupported*' -or
        !$_.Exception.Message.Contains($expected)) { throw }
}
if ($beforeAcl -ne (Get-Acl -LiteralPath $programData).Sddl -or
    $beforePaths -ne (@([IO.Directory]::Exists($data),[IO.Directory]::Exists($maintenance)) -join ',') -or
    $beforeService -ne (Read-ServiceConfig)) { throw 'Read-only helper changed ACL, data paths or SCM configuration.' }
'PASS packaged native preflight through both installer wrappers; UTF-8 errors retained; system ACL, paths and service configuration unchanged'
