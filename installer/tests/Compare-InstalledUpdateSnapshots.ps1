#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BeforeFile,
    [Parameter(Mandatory)][string]$AfterFile,
    [Parameter(Mandatory)][string]$OutputFile
)
$ErrorActionPreference='Stop'
$before=Get-Content -LiteralPath $BeforeFile -Raw | ConvertFrom-Json
$after=Get-Content -LiteralPath $AfterFile -Raw | ConvertFrom-Json
$differences=[Collections.Generic.List[string]]::new()
$checkedTables=0
if ($before.databases.Count -ne $after.databases.Count) { $differences.Add('Database count changed.') }
foreach ($database in $before.databases) {
    $matches=@($after.databases | Where-Object path -EQ $database.path)
    if ($matches.Count -ne 1) { $differences.Add('Database missing: '+$database.path); continue }
    $updated=$matches[0]
    foreach ($snapshot in $database,$updated) {
        if (($snapshot.contents.integrity -join ',') -ne 'ok' -or $snapshot.contents.foreignKeyErrors -ne 0) {
            $differences.Add('Database integrity check failed: '+$database.path)
        }
    }
    if ($database.contents.tables.Count -ne $updated.contents.tables.Count) { $differences.Add('Table count changed: '+$database.path) }
    foreach ($table in $database.contents.tables) {
        $checkedTables++
        $updatedTable=@($updated.contents.tables | Where-Object name -EQ $table.name)
        if ($updatedTable.Count -ne 1 -or $updatedTable[0].count -ne $table.count -or $updatedTable[0].sha256 -ne $table.sha256) {
            $differences.Add($database.path+': '+$table.name)
        }
    }
}
$report=[ordered]@{capturedAt=[DateTimeOffset]::Now;beforeVersion=$before.installedVersion;afterVersion=$after.installedVersion;
    databases=$before.databases.Count;checkedTables=$checkedTables;unchanged=($differences.Count -eq 0);differences=@($differences)}
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($OutputFile))) | Out-Null
$report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $OutputFile -Encoding utf8
Write-Output ("Compared {0} databases, {1} tables; differences: {2}." -f $report.databases,$checkedTables,$differences.Count)
if ($differences.Count -gt 0) { throw 'Installed database snapshots differ; inspect the comparison report.' }
