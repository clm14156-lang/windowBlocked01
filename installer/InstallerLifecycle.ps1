#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Plan', 'Prepare', 'Verify', 'Install', 'Commit', 'Rollback', 'Uninstall', 'Recover', 'CompleteRecovery')]
    [string]$Action,
    [Parameter(Mandatory)]
    [string]$InstallDirectory,
    [Parameter(Mandatory)]
    [string]$TransactionDirectory,
    [version]$ReleaseVersion,
    [string]$ServiceScript,
    [string]$PayloadManifest,
    [string]$RecoveryId,
    [long]$TemporaryBytes,
    [switch]$UserDeployment,
    [switch]$UpdateMembershipTrust,
    [switch]$ApplyStagedClient
)

$ErrorActionPreference = 'Stop'
$env:PSModulePath = [IO.Path]::Combine($PSHOME, 'Modules')
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$serviceName = 'FocusAppService'
$manifestName = 'FocusTime.InstallManifest.txt'
$versionName = 'FocusTime.ReleaseVersion.txt'
$registryPath = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{9ED4ACF8-F19E-4DFD-863D-38E7CA3DEA62}_is1'
$deploymentRegistryPath = 'HKLM:\SOFTWARE\FocusTime\Deployments\{9ED4ACF8-F19E-4DFD-863D-38E7CA3DEA62}'
. (Join-Path $PSScriptRoot 'FocusAppInstallDirectory.ps1')

$journal = Join-Path $TransactionDirectory 'state.clixml'
$clientBackup = Join-Path $TransactionDirectory 'client'
$serviceBackup = Join-Path $TransactionDirectory 'service'
$stagedService = Join-Path $TransactionDirectory 'service-staging'
$stagedClient = Join-Path $TransactionDirectory 'client-staging'
$dataProgress = Join-Path $TransactionDirectory 'data-maintenance.stage'

# Only first-install, pre-data file copies are eligible for automatic recovery.
# Keep the proof outside Inno's temporary directory; never execute an old helper.
function Get-SetupRecoveryDirectory {
    Join-Path (Get-FocusAppProgramFilesDirectory) 'FocusApp Setup Recovery'
}

function Read-SetupRecovery {
    $directory = Get-SetupRecoveryDirectory
    if (!(Test-FocusAppDirectoryPath $directory)) { return }
    Assert-FocusAppInstallDirectory $directory
    $path = Join-Path $directory 'pending.json'
    if (![IO.File]::Exists($path)) { return }
    if ((Get-Item -LiteralPath $path).Length -gt 4MB) { throw 'FOCUSTIME_RECOVERY_REQUIRED: Invalid recovery record size.' }
    $record = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
    $id = [guid]::Empty
    if ($record.Schema -ne 1 -or ![guid]::TryParseExact([string]$record.Id, 'N', [ref]$id) -or
        $record.ServiceRoot -ne $serviceRoot) { throw 'FOCUSTIME_RECOVERY_REQUIRED: Invalid recovery record.' }
    return $record
}

function Write-SetupRecovery($Record) {
    $directory = Get-SetupRecoveryDirectory
    Assert-FocusAppInstallParent $directory
    if (!(Test-FocusAppDirectoryPath $directory)) {
        # The verified Program Files parent already denies untrusted creation or
        # replacement. Apply the explicit ACL before writing any recovery proof.
        [IO.Directory]::CreateDirectory($directory) | Out-Null
        Set-Acl -LiteralPath $directory -AclObject (Get-FocusAppProtectedDirectorySecurity)
    }
    Assert-FocusAppInstallDirectory $directory
    $path = Join-Path $directory 'pending.json'
    $temporary = Join-Path $directory 'pending.tmp'
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes(($Record | ConvertTo-Json -Depth 8))
    $stream = [IO.FileStream]::new($temporary, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
    if ([IO.File]::Exists($path)) { [IO.File]::Replace($temporary, $path, [Management.Automation.Language.NullString]::Value) }
    else { [IO.File]::Move($temporary, $path) }
}

function Clear-SetupRecovery([string]$Id) {
    $record = Read-SetupRecovery
    if (!$record) { return }
    if ($record.Id -ne $Id) { throw 'FOCUSTIME_RECOVERY_REQUIRED: Recovery transaction changed.' }
    $directory = Get-SetupRecoveryDirectory
    # Delete the proof last. A failed cleanup must remain discoverable.
    [IO.File]::Delete((Join-Path $directory 'data-maintenance.stage'))
    [IO.File]::Delete((Join-Path $directory 'pending.json'))
}

function Start-SetupRecovery {
    $record = Read-SetupRecovery
    if ($record) {
        if ($record.Root -ne $installRoot) { throw "FOCUSTIME_RECOVERY_REQUIRED: Repair the unfinished installation at $($record.Root)." }
        # A full installer may still repair through the existing data-maintenance
        # rules, but it must never reclassify an earlier uncertain phase as safe.
        $record.AutoRecover = $false
    } else {
        if ($state.Upgrade -or $state.HadService -or $state.Recovering -or $state.TrustUpdateApproved) { return }
        $files = @(Get-ChildItem -LiteralPath $stagedService -File -Recurse | ForEach-Object {
            [pscustomobject]@{ Path=$_.FullName.Substring($stagedService.Length+1); Sha256=(Get-FileHash -LiteralPath $_.FullName).Hash }
        })
        $record = [pscustomobject]@{ Schema=1; Id=$state.UserTransaction; Root=$installRoot; ServiceRoot=$serviceRoot;
            AutoRecover=$true; UserDeployment=[bool]$UserDeployment; Volume=$state.UserVolume;
            CreatedServiceDirectory=[bool]$state.CreatedServiceDirectory; Files=$files }
    }
    Write-SetupRecovery $record
    $state | Add-Member -NotePropertyName SetupRecoveryId -NotePropertyValue $record.Id -Force
    $state | Export-Clixml -LiteralPath $journal
    $script:dataProgress = Join-Path (Get-SetupRecoveryDirectory) 'data-maintenance.stage'
    # Existing uncertain records are permanently ineligible even if a repair
    # writes a new progress marker through the normal registration script.
    [IO.File]::WriteAllText($dataProgress, 'NotStarted')
}

function Assert-SafeSetupRecovery($Record) {
    $progress = Join-Path (Get-SetupRecoveryDirectory) 'data-maintenance.stage'
    if (!$Record.AutoRecover -or ![IO.File]::Exists($progress) -or
        [IO.File]::ReadAllText($progress).Trim() -ne 'NotStarted') {
        throw 'FOCUSTIME_RECOVERY_REQUIRED: Data maintenance may have started; use the full installer to repair the original path.'
    }
    if ((Get-OwnedService) -or (Test-Path -LiteralPath $registryPath) -or
        (Test-Path -LiteralPath $deploymentRegistryPath)) {
        throw 'FOCUSTIME_RECOVERY_REQUIRED: An installation is registered; automatic file cleanup is not allowed.'
    }
    Assert-AllClientsClosed
    if ($Record.UserDeployment -and (Get-FocusAppVolumeIdentity $Record.Root) -ne $Record.Volume) {
        throw "FOCUSTIME_RECOVERY_REQUIRED: The original client volume is unavailable: $($Record.Root)"
    }
    if (!(Test-FocusAppDirectoryPath $serviceRoot)) { return }
    Assert-FocusAppInstallDirectory $serviceRoot
    $expected = @{}
    $parents = @{}
    foreach ($file in $Record.Files) {
        $relative = [string]$file.Path
        $full = [IO.Path]::GetFullPath((Join-Path $serviceRoot $relative))
        if ($relative -notmatch '^[^:\/]+(?:\\[^:\/]+)*$' -or $relative -match '(?:^|\\)\.\.?(?:\\|$)' -or
            !$full.StartsWith($serviceRoot+'\', [StringComparison]::OrdinalIgnoreCase) -or
            $file.Sha256 -notmatch '^[0-9A-Fa-f]{64}$' -or $expected.ContainsKey($relative)) {
            throw 'FOCUSTIME_RECOVERY_REQUIRED: Invalid recovery file inventory.'
        }
        $expected[$relative] = $file.Sha256
        $parent = [IO.Path]::GetDirectoryName($relative)
        while ($parent) { $parents[$parent]=$true; $parent=[IO.Path]::GetDirectoryName($parent) }
    }
    # Validate the entire remaining tree BEFORE removing any file. A partial copy
    # or partial previous cleanup is fine; unknown/changed files are never adopted.
    foreach ($item in Get-ChildItem -LiteralPath $serviceRoot -Force -Recurse) {
        $relative = $item.FullName.Substring($serviceRoot.Length+1)
        if ($item.PSIsContainer) {
            if (!$parents.ContainsKey($relative)) { throw "FOCUSTIME_RECOVERY_REQUIRED: Unknown directory: $relative" }
        } elseif (!$expected.ContainsKey($relative) -or (Get-FileHash -LiteralPath $item.FullName).Hash -ne $expected[$relative]) {
            throw "FOCUSTIME_RECOVERY_REQUIRED: Unknown or changed file: $relative"
        }
    }
}

function Invoke-SetupRecovery {
    $record = Read-SetupRecovery
    if (!$record) { return }
    if (!$record.AutoRecover -or ![IO.File]::Exists((Join-Path (Get-SetupRecoveryDirectory) 'data-maintenance.stage')) -or
        [IO.File]::ReadAllText((Join-Path (Get-SetupRecoveryDirectory) 'data-maintenance.stage')).Trim() -ne 'NotStarted') {
        if ($record.Root -ne $installRoot) { throw "FOCUSTIME_RECOVERY_REQUIRED: Repair the unfinished installation at $($record.Root)." }
        [Console]::WriteLine('FOCUSTIME_RECOVERY_REPAIR_REQUIRED: Automatic cleanup skipped; normal full-installer repair checks remain required.')
        return
    }
    Assert-SafeSetupRecovery $record
    if (Test-FocusAppDirectoryPath $serviceRoot) {
        Remove-PayloadFiles $serviceRoot @($record.Files | ForEach-Object { $_.Path })
        if ($record.CreatedServiceDirectory -and !(Get-ChildItem -LiteralPath $serviceRoot -Force | Select-Object -First 1)) {
            [IO.Directory]::Delete($serviceRoot)
        }
    }
    [Console]::WriteLine('FOCUSTIME_RECOVERY_ID: '+$record.Id)
    if ($record.UserDeployment) { [Console]::WriteLine('FOCUSTIME_RECOVERY_ROOT: '+$record.Root) }
    [Console]::WriteLine('FOCUSTIME_RECOVERY_FILES_RESTORED')
}

function Invoke-StagedMembershipTrust([string]$TrustAction, [switch]$AllowConflict) {
    $executable = Join-Path $stagedService 'FocusApp.Service.exe'
    $arguments = '--membership-trust ' + $TrustAction
    if ($TrustAction -in 'update','rollback') { $arguments += ' "' + $TransactionDirectory + '"' }
    $start = [Diagnostics.ProcessStartInfo]::new($executable, $arguments)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $start.StandardErrorEncoding = [Text.Encoding]::UTF8
    $helper = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $helper.StandardOutput.ReadToEndAsync()
        $stderr = $helper.StandardError.ReadToEndAsync()
        if (!$helper.WaitForExit(15000)) { throw 'FOCUSTIME_MEMBERSHIP_TRUST_ERROR: Maintenance timed out.' }
        $output = ($stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()).Trim()
        if ($output) { [Console]::WriteLine($output) }
        if ($helper.ExitCode -eq 41 -and $AllowConflict) { return }
        if ($helper.ExitCode -ne 0) { throw $output }
    } finally { $helper.Dispose() }
}

function Invoke-StagedDataPreflight {
    $executable = Join-Path $stagedService 'FocusApp.Service.exe'
    if (![IO.File]::Exists($executable)) { throw 'FOCUSTIME_DATA_MAINTENANCE: Staged preflight helper is missing.' }
    $start = [Diagnostics.ProcessStartInfo]::new($executable, '--service-data-maintenance Preflight')
    $start.WorkingDirectory = $stagedService
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $start.StandardErrorEncoding = [Text.Encoding]::UTF8
    $helper = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $helper.StandardOutput.ReadToEndAsync()
        $stderr = $helper.StandardError.ReadToEndAsync()
        $helper.WaitForExit()
        $output = ($stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()).Trim()
        if ($output) { [Console]::WriteLine($output) }
        if ($helper.ExitCode -ne 0) { throw "FOCUSTIME_DATA_MAINTENANCE: Preflight failed (exit $($helper.ExitCode)). $output" }
    } finally { $helper.Dispose() }
}

function Test-RecoverableServiceInstall($Service) {
    # Only an administrator-protected, standard-path, stopped LocalSystem payload
    # may be resumed without an Inno registration. Never adopt a running/foreign service.
    if (!$Service -or $Service.PathName -ne $servicePath -or $Service.StartMode -ne 'Disabled' -or
        $Service.State -ne 'Stopped' -or $Service.StartName -notin 'LocalSystem', 'NT AUTHORITY\SYSTEM') { return $false }
    Assert-FocusAppInstallDirectory $serviceRoot
    $manifest = Join-Path $serviceRoot $manifestName
    if (![IO.File]::Exists($manifest)) { return $false }
    $files = @(Get-PayloadFiles $manifest)
    foreach ($required in 'FocusApp.Service.exe', 'FocusApp.Service.dll', 'FocusApp.Service.deps.json', 'FocusApp.Service.runtimeconfig.json') {
        if ($required -notin $files -or ![IO.File]::Exists((Join-Path $serviceRoot $required))) { return $false }
    }
    $allowed = @($files) + $manifestName + @('InstallerLifecycle.ps1', 'FocusAppInstallDirectory.ps1', 'Launch-FocusApp.ps1')
    foreach ($file in Get-ChildItem -LiteralPath $serviceRoot -File -Recurse -Force) {
        $relative = $file.FullName.Substring($serviceRoot.Length + 1)
        if ($relative -notin $allowed -and $relative -notmatch '^unins\d+\.(exe|dat|msg)$') { return $false }
    }
    $version = [version]([Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $serviceRoot 'FocusApp.Service.exe')).ProductVersion.Split('+')[0])
    if ($ReleaseVersion -and $version -gt $ReleaseVersion) { throw "FOCUSTIME_DOWNGRADE: $version" }
    return $true
}

function Test-DataMaintenanceMayHaveChanged($State) {
    if (!$State.DataMaintenanceStarted) { return $false }
    if (![IO.File]::Exists($dataProgress)) { return $true }
    # A torn/unknown progress record is conservative. Only the explicit pre-data
    # marker authorizes restoring the old service's start policy after rollback.
    return [IO.File]::ReadAllText($dataProgress).Trim() -ne 'NotStarted'
}

function Get-OwnedService {
    $service = Get-CimInstance Win32_Service -Filter "Name='$serviceName'"
    if ($service -and $service.PathName -notin @($servicePath, $legacyServicePath)) {
        throw "FOCUSTIME_FOREIGN_SERVICE: $($service.PathName)"
    }
    $service
}

function Assert-ClientsClosed {
    $clients = @(Get-InstalledClientProcesses)
    if ($clients.Count) {
        $detail = ($clients | ForEach-Object { "$($_.Name) PID=$($_.ProcessId) Session=$($_.SessionId) Path=$($_.ExecutablePath)" }) -join ' | '
        throw "FOCUSTIME_CLIENTS_RUNNING: $detail"
    }
}

function Assert-AllClientsClosed {
    $clients = @(Get-CimInstance Win32_Process -Filter "Name='FocusApp.Desktop.exe' OR Name='FocusApp.Agent.exe'")
    if ($clients.Count) {
        $detail = ($clients | ForEach-Object { "$($_.Name) PID=$($_.ProcessId) Session=$($_.SessionId) Path=$($_.ExecutablePath)" }) -join ' | '
        throw "FOCUSTIME_CLIENTS_RUNNING: Save and exit all clients, including development builds. $detail"
    }
}

function Get-InstalledClientProcesses {
    foreach ($process in Get-CimInstance Win32_Process -Filter "Name='FocusApp.Desktop.exe' OR Name='FocusApp.Agent.exe'") {
        if (!$process.ExecutablePath) { throw "FOCUSTIME_ACCESS: Cannot inspect client PID=$($process.ProcessId) Session=$($process.SessionId)." }
        if ([IO.Path]::GetDirectoryName($process.ExecutablePath) -in @($installRoot, $protectedClient)) {
            $process
        }
    }
}

function Request-ClientsExit {
    $clients = @(Get-InstalledClientProcesses)
    if (!$clients.Count) { return }
    $session = (Get-Process -Id $PID).SessionId
    $otherSessions = @($clients | Where-Object SessionId -ne $session)
    if ($otherSessions.Count) {
        $detail = ($otherSessions | ForEach-Object { "$($_.Name) PID=$($_.ProcessId) Session=$($_.SessionId) Path=$($_.ExecutablePath)" }) -join ' | '
        throw "FOCUSTIME_CLIENTS_OTHER_SESSION: $detail"
    }
    $exitHelper = Join-Path $serviceRoot 'FocusApp.Service.exe'
    if (![IO.File]::Exists($exitHelper)) { throw "FOCUSTIME_CLIENTS_RUNNING: Exit helper is missing: $exitHelper" }
    if ($clients.Name -contains 'FocusApp.Agent.exe') {
        $service = Get-OwnedService
        if ($service -and $service.State -eq 'Stopped' -and $service.StartMode -in 'Auto', 'Manual') {
            # The Agent needs the service to check forced focus and save before exiting.
            Start-Service -Name $serviceName
            Confirm-ServiceReady
        }
    }
    # Notify the existing client windows. Their save and exit run under the
    # client's own token, without launching code from the client directory.
    foreach ($clientDirectory in ($clients | ForEach-Object { [IO.Path]::GetDirectoryName($_.ExecutablePath) } | Select-Object -Unique)) {
        Invoke-ClientExitHelper $exitHelper $clientDirectory
    }
    Assert-ClientsClosed
}

function Invoke-ClientExitHelper([string]$Executable, [string]$Directory) {
    $start = [Diagnostics.ProcessStartInfo]::new($Executable, ('--request-client-exit "' + $Directory + '"'))
    $start.WorkingDirectory = $serviceRoot
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $helper = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $helper.StandardOutput.ReadToEndAsync()
        $stderr = $helper.StandardError.ReadToEndAsync()
        if (!$helper.WaitForExit(35000)) { throw 'FOCUSTIME_CLIENTS_RUNNING: Client shutdown helper has not completed. No processes were terminated.' }
        $output = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
        if ($output) { [Console]::WriteLine($output.Trim()) }
        if ($helper.ExitCode -ne 0) { throw "FOCUSTIME_CLIENTS_RUNNING: Exit request failed ($($helper.ExitCode)). $output" }
    } finally { $helper.Dispose() }
}

function New-ServiceController {
    Add-Type -AssemblyName System.ServiceProcess
    [System.ServiceProcess.ServiceController]::new($serviceName)
}

function Stop-OwnedServiceForMaintenance {
    $service = Get-OwnedService
    if (!$service) { return }
    if ($service.StartMode -ne 'Disabled') {
        # A recovery action already queued by SCM can restart a manually stopped service.
        Set-Service -Name $serviceName -StartupType Disabled
    }
    # Capture the actual process before stopping; SCM Stopped can precede process
    # teardown and does not prove that native SQLite pools/mappings were released.
    $serviceProcess = if ($service.ProcessId) {
        try { Get-Process -Id $service.ProcessId -ErrorAction Stop }
        catch [Microsoft.PowerShell.Commands.ProcessCommandException] { $null }
    } else { $null }
    $controller = New-ServiceController
    try {
        $status = $controller.get_Status()
        if ($status -ne 'Stopped') {
            if ($status -ne 'StopPending') { $controller.Stop() }
            $controller.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(25))
        }
        if ($serviceProcess -and !$serviceProcess.WaitForExit(30000)) {
            throw 'FOCUSTIME_DATA_BUSY: Service process has not exited; no data migration was started.'
        }
    } finally {
        $controller.Dispose()
        if ($serviceProcess) { $serviceProcess.Dispose() }
    }
}

function Wait-OwnedServiceRemoval {
    $controller = New-ServiceController
    try {
        $deadline = [Diagnostics.Stopwatch]::StartNew()
        do {
            $controller.Refresh()
            # Windows PowerShell can turn a throwing property access into $null.
            try { $null = $controller.get_Status() }
            catch {
                $cause = $_.Exception.GetBaseException()
                if ($cause -isnot [ComponentModel.Win32Exception]) { throw }
                if ($cause.NativeErrorCode -eq 1060) { return }
                if ($cause.NativeErrorCode -ne 1072) { throw }
            }
            Start-Sleep -Milliseconds 250
        } while ($deadline.Elapsed -lt [TimeSpan]::FromSeconds(10))
        throw "$serviceName is still pending removal. Close windows that may hold the service open, then retry the uninstall."
    } finally { $controller.Dispose() }
}

function Test-DelayedAutoStart($Service) {
    if ($Service.StartMode -ne 'Auto') { return $false }
    $settings = Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$serviceName"
    $settings.DelayedAutoStart -eq 1
}

function Restore-ServiceStartMode([string]$Mode, [bool]$DelayedAutoStart) {
    if ($Mode -eq 'Auto' -and $DelayedAutoStart) {
        & (Join-Path ([Environment]::SystemDirectory) 'sc.exe') config $serviceName 'start=' 'delayed-auto' | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Could not restore delayed automatic start for $serviceName." }
        return
    }
    if ($Mode -eq 'Auto') { $Mode = 'Automatic' }
    Set-Service -Name $serviceName -StartupType $Mode
}

function Remove-OwnedService([switch]$RestoreStartOnFailure) {
    $service = Get-OwnedService
    if ($service) {
        $delayed = $RestoreStartOnFailure -and (Test-DelayedAutoStart $service)
        try {
            Stop-OwnedServiceForMaintenance
            & (Join-Path ([Environment]::SystemDirectory) 'sc.exe') delete $serviceName | Out-Host
            $code = $LASTEXITCODE
            if ($code -notin 0, 1060, 1072) { throw "sc.exe delete $serviceName failed (Windows error $code)." }
        } catch {
            $failure = $_
            $cause = $failure.Exception.GetBaseException()
            if ($cause -isnot [ComponentModel.Win32Exception] -or $cause.NativeErrorCode -notin 1060, 1072) {
                if ($RestoreStartOnFailure -and $service.StartMode -ne 'Disabled') {
                    $remaining = Get-OwnedService
                    if ($remaining -and $remaining.StartMode -eq 'Disabled') {
                        Restore-ServiceStartMode $service.StartMode $delayed
                    }
                }
                throw $failure
            }
        }
    }

    # SCM keeps a deleted service visible until the last handle closes.
    Wait-OwnedServiceRemoval
}

function Get-PayloadFiles([string]$Manifest) {
    foreach ($file in Get-Content -LiteralPath $Manifest -Encoding UTF8) {
        if ($file -notmatch '^[^:\/]+(?:\\[^:\/]+)*$' -or $file -match '(?:^|\\)\.\.?(?:\\|$)') {
            throw 'The installed file manifest is invalid.'
        }
        $file
    }
}

function Copy-InstallTree([string]$Source, [string]$Destination) {
    if (!(Assert-FocusAppPlainDirectory $Source)) { throw "Copy source is missing: $Source" }
    $null = Assert-FocusAppPlainDirectory $Destination
    [IO.Directory]::CreateDirectory($Destination) | Out-Null
    foreach ($item in [IO.DirectoryInfo]::new($Source).EnumerateFileSystemInfos()) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "FOCUSTIME_REPARSE: $($item.FullName)" }
        $target = Join-Path $Destination $item.Name
        if ($item -is [IO.DirectoryInfo]) {
            Copy-InstallTree $item.FullName $target
            continue
        }
        $targetAttributes = $null
        try { $targetAttributes = [IO.File]::GetAttributes($target) }
        catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] { }
        if ($targetAttributes -band [IO.FileAttributes]::ReparsePoint) { throw "FOCUSTIME_REPARSE: $target" }
        $blockingAttributes = [IO.FileAttributes]::ReadOnly -bor [IO.FileAttributes]::Hidden
        if ($targetAttributes -band $blockingAttributes) {
            [IO.File]::SetAttributes($target, $targetAttributes -band (-bnot $blockingAttributes))
        }
        try {
            [IO.File]::Copy($item.FullName, $target, $true)
            $copiedAttributes = [IO.File]::GetAttributes($target)
            $archive = [IO.FileAttributes]::Archive
            if (($copiedAttributes -band $archive) -ne ($item.Attributes -band $archive)) {
                [IO.File]::SetAttributes($target, ($copiedAttributes -band (-bnot $archive)) -bor ($item.Attributes -band $archive))
            }
        }
        catch {
            if ($targetAttributes -band $blockingAttributes -and [IO.File]::Exists($target)) {
                [IO.File]::SetAttributes($target, $targetAttributes)
            }
            throw
        }
    }
}

function Get-BackupSize([string]$Root) {
    $directories = [Collections.Generic.Stack[string]]::new()
    $directories.Push($Root)
    [long]$bytes = 0
    while ($directories.Count) {
        foreach ($file in Get-ChildItem -LiteralPath $directories.Pop() -Force) {
            if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
            if ($file.PSIsContainer) { $directories.Push($file.FullName) }
            else { $bytes += $file.Length }
        }
    }
    $bytes
}

function Remove-PayloadFiles([string]$Root, [string[]]$Files, [Collections.Generic.List[string]]$Failures) {
    $parents = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $Files) {
        $path = Join-Path $Root $file
        try { [IO.File]::Delete($path) }
        catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] { }
        catch {
            if ($null -eq $Failures) { throw }
            $Failures.Add("${path}: $($_.Exception.Message)")
        }
        $parent = [IO.Path]::GetDirectoryName($path)
        while ($parent -ne $Root -and $parents.Add($parent)) { $parent = [IO.Path]::GetDirectoryName($parent) }
    }
    foreach ($parent in $parents | Sort-Object { $_.Length } -Descending) {
        try {
            if (!(Get-ChildItem -LiteralPath $parent -Force | Select-Object -First 1)) {
                [IO.Directory]::Delete($parent)
            }
        } catch [System.Management.Automation.ItemNotFoundException], [IO.DirectoryNotFoundException] { }
        catch {
            if ($null -eq $Failures) { throw }
            $Failures.Add("${parent}: $($_.Exception.Message)")
        }
    }
}

function Confirm-ServiceReady {
    $service = Get-OwnedService
    if (!$service -or $service.PathName -ne $servicePath -or $service.State -ne 'Running') {
        throw 'FocusAppService did not start from the protected service directory.'
    }
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', 'FocusApp.Service.v2', [IO.Pipes.PipeDirection]::InOut)
    try { $pipe.Connect(6000) } finally { $pipe.Dispose() }
}

function Remove-StartupEntries([string]$Replacement) {
    $agent = Join-Path $installRoot 'FocusApp.Agent.exe'
    $protectedAgent = Join-Path $protectedClient 'FocusApp.Agent.exe'
    $commands = @('"' + $agent + '" --autostart'; '"' + $agent + '"'; $agent)
    if (!$Replacement) { $commands += @('"' + $protectedAgent + '" --autostart'; '"' + $protectedAgent + '"'; $protectedAgent) }
    $users = [Microsoft.Win32.Registry]::Users
    $failures = [Collections.Generic.List[string]]::new()
    foreach ($sid in $users.GetSubKeyNames()) {
        if ($sid -notmatch '^S-1-(?:5-21|12-1)-[\d-]+$') { continue }
        $path = "$sid\Software\Microsoft\Windows\CurrentVersion\Run"
        try {
            $key = $users.OpenSubKey($path, $false)
            if ($null -eq $key) { continue }
            try { $entry = $key.GetValue('FocusApp', $null) }
            finally { $key.Dispose() }
            if ($entry -isnot [string] -or $entry -notin $commands) { continue }

            $key = $users.OpenSubKey($path, [Microsoft.Win32.RegistryKeyPermissionCheck]::ReadWriteSubTree,
                [Security.AccessControl.RegistryRights]'QueryValues, SetValue')
            if ($null -eq $key) { continue }
            try {
                # The value may have been removed or changed since opening the read-only key.
                $entry = $key.GetValue('FocusApp', $null)
                if ($entry -is [string] -and $entry -in $commands) {
                    if ($Replacement) { $key.SetValue('FocusApp', ('"' + $Replacement + '" --autostart')) }
                    else {
                        $key.DeleteValue('FocusApp', $false)
                        $entry = $key.GetValue('FocusApp', $null)
                        if ($entry -is [string] -and $entry -in $commands) { throw 'The startup value remains after removal.' }
                    }
                }
            } finally { $key.Dispose() }
        } catch {
            $failures.Add("HKEY_USERS\$path [FocusApp]: $($_.Exception.Message)")
        }
    }
    if ($failures.Count) { throw ($failures -join ' | ') }
}

function Get-UninstallServiceFiles {
    if (!(Test-FocusAppDirectoryPath $serviceRoot)) { return }
    Assert-FocusAppInstallDirectory $serviceRoot
    $manifest = Join-Path $serviceRoot $manifestName
    try { Get-PayloadFiles $manifest }
    catch [System.Management.Automation.ItemNotFoundException], [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
        # Inno removes the uninstaller and its helpers after this step.
        $remaining = Get-ChildItem -LiteralPath $serviceRoot -Force | Where-Object {
            $_.PSIsContainer -or ($_.Name -notmatch '^unins\d+\.(exe|dat|msg)$' -and
                $_.Name -notin 'InstallerLifecycle.ps1', 'FocusAppInstallDirectory.ps1', 'Launch-FocusApp.ps1')
        } | Select-Object -First 1
        if ($remaining) { throw "FOCUSTIME_UNINSTALL_FILES: The service file manifest is missing. Remaining item: $($remaining.FullName). Repair the installation before retrying." }
    }
}

function Remove-UninstallServiceFiles([string[]]$Files) {
    if (!(Test-FocusAppDirectoryPath $serviceRoot)) { return }
    Assert-FocusAppInstallDirectory $serviceRoot
    $failures = [Collections.Generic.List[string]]::new()
    Remove-PayloadFiles $serviceRoot $Files $failures
    if ($failures.Count) { throw ($failures -join ' | ') }
    # Keep the manifest available for retry until all listed resources have been removed.
    [IO.File]::Delete((Join-Path $serviceRoot $manifestName))
}

function Assert-InstallPathLength([string]$Root, [string]$Manifest) {
    foreach ($file in Get-PayloadFiles $Manifest) {
        $path = Join-Path $Root $file
        if ($path.Length -ge 260 -or [IO.Path]::GetDirectoryName($path).Length -ge 248) {
            throw "FOCUSTIME_TOO_LONG: $Root"
        }
    }
}

function Get-LegacyUninstaller([string]$Command, [string]$Root) {
    if ($Command -notmatch '^\s*"([^"\r\n]+)"(?:\s+[^\r\n]*)?$') { return }
    $path = $Matches[1]
    if ([IO.Path]::GetFileName($path) -match '^unins\d+\.exe$' -and
        [string]::Equals($path, (Join-Path $Root ([IO.Path]::GetFileName($path))), [StringComparison]::OrdinalIgnoreCase)) {
        $path
    }
}

function Stop-AndRestoreService($State) {
    if (!$State.HadService) {
        Remove-OwnedService
        return
    }
    Stop-OwnedServiceForMaintenance
    $service = Get-OwnedService
    if ($service.PathName -ne $State.PreviousServicePath) {
        $result = Invoke-CimMethod -InputObject $service -MethodName Change -Arguments @{ PathName = $State.PreviousServicePath }
        if ($result.ReturnValue -ne 0) { throw "Restoring the FocusApp service executable failed: $($result.ReturnValue)." }
    }
}

try {
    if ($Action -eq 'Rollback' -and ![IO.File]::Exists($journal)) { exit 0 }
    $selectedDrive = $Action -eq 'Plan' -and $InstallDirectory -match '^[A-Za-z]:\\?$'
    $requestedPath = if ($selectedDrive) { $InstallDirectory.TrimEnd('\') + '\FocusApp' } else { $InstallDirectory }
    $installRoot = Get-FocusAppInstallPath $requestedPath -UserVolumes:($Action -eq 'Plan' -or $UserDeployment)
    $serviceRoot = Get-FocusAppInstallPath (Get-FocusAppServiceDirectory)
    $protectedClient = Join-Path $serviceRoot 'ClientRuntime'
    $clientDeployment = Get-ItemProperty -LiteralPath $deploymentRegistryPath -ErrorAction SilentlyContinue
    $servicePath = '"' + (Join-Path $serviceRoot 'FocusApp.Service.exe') + '"'
    $legacyServicePath = $null
    if ($Action -eq 'Recover') { Invoke-SetupRecovery; exit 0 }
    if ($Action -eq 'CompleteRecovery') {
        $pending = Read-SetupRecovery
        if ($pending) {
            if ($pending.Id -ne $RecoveryId) { throw 'FOCUSTIME_RECOVERY_REQUIRED: Recovery transaction changed.' }
            Assert-SafeSetupRecovery $pending
            if ((Test-FocusAppDirectoryPath $serviceRoot) -and (Get-ChildItem -LiteralPath $serviceRoot -Force | Select-Object -First 1)) {
                throw 'FOCUSTIME_RECOVERY_REQUIRED: Program file recovery has not completed.'
            }
            Clear-SetupRecovery $pending.Id
        }
        [Console]::WriteLine('FOCUSTIME_RECOVERY_COMPLETE')
        exit 0
    }
    if ($Action -in 'Verify', 'Install', 'Commit', 'Rollback') {
        $state = Import-Clixml -LiteralPath $journal
        if ($state.Root -ne $installRoot) { throw 'Installation transaction directory mismatch.' }
        if ([bool]$state.UserDeployment -ne [bool]$UserDeployment) { throw 'Client deployment mode changed during installation.' }
        $legacyServicePath = $state.PreviousServicePath
        if ($state.SetupRecoveryId) {
            $pending = Read-SetupRecovery
            if ($pending -and $pending.Id -eq $state.SetupRecoveryId) {
                $dataProgress = Join-Path (Get-SetupRecoveryDirectory) 'data-maintenance.stage'
            }
        }
    }
    switch ($Action) {
        'Plan' {
            $registration = Get-ItemProperty -LiteralPath $registryPath -ErrorAction SilentlyContinue
            $installedPath = $registration.'Inno Setup: App Path'
            $registeredUserPath = $clientDeployment.ClientLocation
            if ($registeredUserPath) { $installedPath = $registeredUserPath }
            if ($installedPath) {
                if ($installRoot -ne $installedPath.TrimEnd('\')) { throw "FOCUSTIME_RELOCATION: $installedPath" }
                [Console]::WriteLine('FOCUSTIME_UPGRADE')
            }

            $useUserDeployment = $true
            try {
                $exists = Test-FocusAppDirectoryPath $installRoot
                $onlyPendingStage = $false
                if (!$installedPath -and $exists) {
                    $pending = Read-SetupRecovery
                    $entries = @(Get-ChildItem -LiteralPath $installRoot -Force)
                    $onlyPendingStage = $pending -and $pending.AutoRecover -and $pending.UserDeployment -and
                        $pending.Root -eq $installRoot -and $entries.Count -eq 1 -and
                        $entries[0].PSIsContainer -and $entries[0].Name -eq ('.FocusTime-stage-'+$pending.Id)
                }
                if (!$installedPath -and !$selectedDrive -and $exists -and
                    !$onlyPendingStage -and (Get-ChildItem -LiteralPath $installRoot -Force | Select-Object -First 1)) {
                    $installRoot = Join-Path $installRoot 'FocusApp'
                    $null = Test-FocusAppDirectoryPath $installRoot
                }
                $useUserDeployment = $registeredUserPath -or !(Test-FocusAppProtectedClientPath $installRoot)
            } catch [UnauthorizedAccessException], [Security.SecurityException] {
                # An administrator from another account may not be able to inspect the
                # original user's location. The non-elevated worker will validate it.
            }
            if ($installRoot -eq $serviceRoot -or
                $installRoot.StartsWith($serviceRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
                throw "FOCUSTIME_RESERVED: $installRoot"
            }
            $payloadRoot = if ($useUserDeployment) { Join-Path $installRoot 'FocusTime.Client' } else { $installRoot }
            Assert-InstallPathLength $payloadRoot $PayloadManifest
            if ($useUserDeployment) { [Console]::WriteLine('FOCUSTIME_USER_CLIENT') }
            [Console]::WriteLine('FOCUSTIME_TARGET: ' + $installRoot)
        }
        'Prepare' {
            Assert-AllClientsClosed
            if (!$UserDeployment) { Assert-FocusAppInstallParent $installRoot -ClientAncestors }
            Assert-ClientsClosed
            $registration = Get-ItemProperty -LiteralPath $registryPath -ErrorAction SilentlyContinue
            $installedPath = $registration.'Inno Setup: App Path'
            if ($clientDeployment.ClientLocation) { $installedPath = $clientDeployment.ClientLocation }
            $upgrade = [bool]$installedPath
            $existing = !$UserDeployment -and (Test-FocusAppDirectoryPath $installRoot)
            $clientManifest = Join-Path $installRoot $manifestName
            $legacyUninstaller = $null

            if ($upgrade) {
                if ($installRoot -ne $installedPath.TrimEnd('\')) { throw "FOCUSTIME_RELOCATION: $installedPath" }
                if (!$UserDeployment) { Assert-FocusAppInstallDirectory $installRoot -Client }
                $installedVersion = if ($UserDeployment) { [version]$registration.DisplayVersion }
                    else { [version](Get-Content -Raw -LiteralPath (Join-Path $installRoot $versionName)).Trim() }
                if ($ReleaseVersion -lt $installedVersion) { throw "FOCUSTIME_DOWNGRADE: $installedVersion" }
                if ($installedVersion -lt [version]'0.1.3') {
                    # Only a registered legacy installation can authorize migrating an existing service.
                    Assert-FocusAppInstallDirectory $installRoot
                    $legacyServicePath = '"' + (Join-Path $installRoot 'FocusApp.Service.exe') + '"'
                    $legacyUninstaller = Get-LegacyUninstaller $registration.UninstallString $installRoot
                }
            } elseif ($existing -and (Get-ChildItem -LiteralPath $installRoot -Force | Select-Object -First 1)) {
                throw "FOCUSTIME_OCCUPIED_PATH: $installRoot"
            }

            Assert-FocusAppInstallParent $serviceRoot
            $service = Get-OwnedService
            $serviceDirectoryExists = Test-FocusAppDirectoryPath $serviceRoot
            $recovering = $false
            if ($serviceDirectoryExists) {
                Assert-FocusAppInstallDirectory $serviceRoot
                if (!$upgrade -and (Get-ChildItem -LiteralPath $serviceRoot -Force | Select-Object -First 1)) {
                    $recovering = Test-RecoverableServiceInstall $service
                    if (!$recovering) { throw "FOCUSTIME_OCCUPIED_PATH: $serviceRoot" }
                }
            }
            if ($service -and !$upgrade -and !$recovering) { throw "FOCUSTIME_FOREIGN_SERVICE: $($service.PathName)" }

            New-Item -ItemType Directory -Path $TransactionDirectory -Force | Out-Null
            if (!(Assert-FocusAppPlainDirectory $TransactionDirectory)) { throw 'Missing installer transaction directory.' }
            # Trust rollback journals must not be replaceable by the original non-elevated user.
            Set-Acl -LiteralPath $TransactionDirectory -AclObject (Get-FocusAppProtectedDirectorySecurity)
            $previousFiles = @()
            $previousServiceFiles = @()
            if ($upgrade) {
                $backupBytes = if ($UserDeployment) { 0 } else { Get-BackupSize $installRoot }
                if ($serviceDirectoryExists) { $backupBytes += Get-BackupSize $serviceRoot }
                $temporaryDrive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($TransactionDirectory))
                if ($temporaryDrive.AvailableFreeSpace -lt ($TemporaryBytes + $backupBytes)) {
                    throw "FOCUSTIME_DISK_SPACE: $($temporaryDrive.Name)"
                }
                if (!$UserDeployment) {
                    $previousFiles = @(Get-PayloadFiles $clientManifest)
                    Copy-InstallTree $installRoot $clientBackup
                }
                if ($serviceDirectoryExists) {
                    $serviceManifest = Join-Path $serviceRoot $manifestName
                    if ([IO.File]::Exists($serviceManifest)) { $previousServiceFiles = @(Get-PayloadFiles $serviceManifest) }
                    Copy-InstallTree $serviceRoot $serviceBackup
                }
            }
            if ($recovering) {
                $previousServiceFiles = @(Get-PayloadFiles (Join-Path $serviceRoot $manifestName))
                Copy-InstallTree $serviceRoot $serviceBackup
            }
            $state = [pscustomobject]@{
                Root = $installRoot
                UserDeployment = [bool]$UserDeployment
                PreviousClientLocation = $clientDeployment.ClientLocation
                PreviousClientVolume = $clientDeployment.ClientVolume
                Upgrade = $upgrade
                Recovering = $recovering
                HadService = [bool]$service
                WasRunning = $service -and $service.State -eq 'Running'
                StartMode = if ($service) { $service.StartMode } else { '' }
                DelayedAutoStart = $service -and (Test-DelayedAutoStart $service)
                PreviousServiceDacl = if ($service) { Get-FocusAppServiceDacl $serviceName } else { $null }
                PreviousServicePath = if ($service) { $service.PathName } else { $null }
                PreviousServiceAccount = if ($service) { $service.StartName } else { $null }
                DataMaintenanceStarted = $false
                TrustUpdateApproved = $false
                PreviousFiles = $previousFiles
                PreviousServiceFiles = $previousServiceFiles
                LegacyUninstaller = $legacyUninstaller
                CreatedClient = $false
                CreatedServiceDirectory = $false
                OriginalClientSecurity = if ($existing -and !$upgrade) {
                    (Get-Acl -LiteralPath $installRoot).GetSecurityDescriptorBinaryForm()
                } else { $null }
                MaintenanceStarted = $false
                StagedClientApplied = $false
                UserTransaction = [guid]::NewGuid().ToString('N')
                UserVolume = $null
            }
            $state | Export-Clixml -LiteralPath $journal
            if (!$upgrade -and !$UserDeployment) {
                if ($existing) { [IO.Directory]::Delete($installRoot) }
                [IO.Directory]::CreateDirectory($installRoot, (Get-FocusAppProtectedDirectorySecurity)) | Out-Null
                $state.CreatedClient = $true
                $state | Export-Clixml -LiteralPath $journal
            }
            if (!$serviceDirectoryExists) {
                [IO.Directory]::CreateDirectory($serviceRoot, (Get-FocusAppProtectedDirectorySecurity)) | Out-Null
                $state.CreatedServiceDirectory = $true
                $state | Export-Clixml -LiteralPath $journal
            }
            if ($UserDeployment) {
                $volumeIdentity = Get-FocusAppVolumeIdentity $installRoot
                if (!$volumeIdentity -or ($clientDeployment.ClientVolume -and $volumeIdentity -ne $clientDeployment.ClientVolume)) {
                    throw "FOCUSTIME_VOLUME: $installRoot"
                }
                foreach ($stage in $stagedService,$stagedClient) {
                    if (!(Assert-FocusAppPlainDirectory $stage)) { throw "Missing protected installer payload: $stage" }
                    Set-Acl -LiteralPath $stage -AclObject (Get-FocusAppProtectedDirectorySecurity)
                }
                [Console]::WriteLine('FOCUSTIME_USER_VOLUME: ' + $volumeIdentity)
                $state.UserVolume = $volumeIdentity
                $state | Export-Clixml -LiteralPath $journal
                [Console]::WriteLine('FOCUSTIME_USER_TRANSACTION: ' + $state.UserTransaction)
            }
        }
        'Verify' {
            if (!$UserDeployment) {
                Assert-FocusAppInstallParent $installRoot -ClientAncestors
                Assert-FocusAppInstallDirectory $installRoot -Client
            }
            Assert-FocusAppInstallDirectory $serviceRoot
            # Detect conflicts before stopping the previous service or changing any trust.
            Invoke-StagedMembershipTrust 'check' -AllowConflict:$UpdateMembershipTrust
            $state.TrustUpdateApproved = [bool]$UpdateMembershipTrust
            Invoke-StagedDataPreflight
            Assert-AllClientsClosed
            $state.MaintenanceStarted = $true
            $state | Export-Clixml -LiteralPath $journal
            Stop-OwnedServiceForMaintenance
        }
        'Install' {
            Assert-AllClientsClosed
            if (!$UserDeployment) { Assert-FocusAppInstallDirectory $installRoot -Client }
            Assert-FocusAppInstallDirectory $serviceRoot
            try {
                if ($ApplyStagedClient) {
                    if ($UserDeployment -or !$state.Upgrade -or !$state.MaintenanceStarted) {
                        throw 'Staged updates require an existing protected client and completed verification.'
                    }
                    $state.StagedClientApplied = $true
                    $state | Export-Clixml -LiteralPath $journal
                    Copy-InstallTree $stagedClient $installRoot
                }
                [Console]::WriteLine('FOCUSTIME_SERVICE_COPY')
                if ($UserDeployment) {
                    # Runtime files come from the installer, never from the user's volume.
                    Copy-InstallTree $stagedClient (Join-Path $stagedService 'ClientRuntime')
                    $runtimeFiles = @(Get-PayloadFiles (Join-Path $stagedClient $manifestName)) + $manifestName
                    $runtimeFiles | ForEach-Object { 'ClientRuntime\' + $_ } |
                        Add-Content -LiteralPath (Join-Path $stagedService $manifestName) -Encoding UTF8
                }
                Start-SetupRecovery
                Copy-InstallTree $stagedService $serviceRoot
                if ($state.TrustUpdateApproved) { Invoke-StagedMembershipTrust 'update' }
                else { Invoke-StagedMembershipTrust 'check' }
                [Console]::WriteLine('FOCUSTIME_SERVICE_REGISTER')
                $state.DataMaintenanceStarted = $true
                $state | Export-Clixml -LiteralPath $journal
                [IO.File]::WriteAllText($dataProgress, 'NotStarted')
                & $ServiceScript -InstallDirectory $serviceRoot -PreviousBinaryPath $legacyServicePath -MaintenanceProgressFile $dataProgress
                [Console]::WriteLine('FOCUSTIME_SERVICE_VERIFY')
                Confirm-ServiceReady
            } catch {
                $failure = $_
                try { Stop-OwnedServiceForMaintenance } catch { Write-Output "Could not stop service: $($_.Exception.Message)" }
                throw $failure
            }
        }
        'Commit' {
            if (!$UserDeployment) { Assert-FocusAppInstallDirectory $installRoot -Client }
            Assert-FocusAppInstallDirectory $serviceRoot
            foreach ($part in @(
                @{ Root = $installRoot; Before = $state.PreviousFiles }
                @{ Root = $serviceRoot; Before = $state.PreviousServiceFiles }
            )) {
                if ($UserDeployment -and $part.Root -eq $installRoot) { continue }
                $current = @(Get-PayloadFiles (Join-Path $part.Root $manifestName))
                Remove-PayloadFiles $part.Root @($part.Before | Where-Object { $_ -notin $current })
            }
            if ($UserDeployment) { Remove-StartupEntries -Replacement (Join-Path $protectedClient 'FocusApp.Agent.exe') }
            if ($state.LegacyUninstaller) {
                foreach ($extension in '.exe', '.dat', '.msg') {
                    [IO.File]::Delete([IO.Path]::ChangeExtension($state.LegacyUninstaller, $extension))
                }
            }
            if ($state.SetupRecoveryId) { Clear-SetupRecovery $state.SetupRecoveryId }
        }
        'Rollback' {
            $trustRollbackFailure = $null
            if ([IO.File]::Exists((Join-Path $TransactionDirectory 'membership-trust-state.json'))) {
                try { Invoke-StagedMembershipTrust 'rollback' }
                catch { $trustRollbackFailure = $_.Exception.Message }
            }
            if ($state.MaintenanceStarted) { Stop-AndRestoreService $state }
            $stagedManifest = Join-Path $stagedService $manifestName
            if ($state.MaintenanceStarted -and [IO.File]::Exists($stagedManifest) -and (Test-FocusAppDirectoryPath $serviceRoot)) {
                Assert-FocusAppInstallDirectory $serviceRoot
                $newServiceFiles = @(Get-PayloadFiles $stagedManifest | Where-Object { $_ -notin $state.PreviousServiceFiles })
                if (![IO.Directory]::Exists($serviceBackup)) { $newServiceFiles += $manifestName }
                Remove-PayloadFiles $serviceRoot $newServiceFiles
            }
            if ($state.Upgrade -and $state.MaintenanceStarted) {
                if (!$UserDeployment) {
                    Assert-FocusAppInstallDirectory $installRoot -Client
                    if ($state.StagedClientApplied) {
                        $newClientFiles = @(Get-PayloadFiles (Join-Path $stagedClient $manifestName) | Where-Object { $_ -notin $state.PreviousFiles })
                        Remove-PayloadFiles $installRoot $newClientFiles
                    }
                    Copy-InstallTree $clientBackup $installRoot
                }
            } elseif ($state.CreatedClient -and (Test-FocusAppDirectoryPath $installRoot) -and
                !(Get-ChildItem -LiteralPath $installRoot -Force | Select-Object -First 1)) {
                Assert-FocusAppInstallDirectory $installRoot -Client
                [IO.Directory]::Delete($installRoot)
            }
            if ($state.MaintenanceStarted -and [IO.Directory]::Exists($serviceBackup)) {
                Assert-FocusAppInstallDirectory $serviceRoot
                Copy-InstallTree $serviceBackup $serviceRoot
            }
            if ($state.OriginalClientSecurity -and !(Test-FocusAppDirectoryPath $installRoot)) {
                $security = [Security.AccessControl.DirectorySecurity]::new()
                $security.SetSecurityDescriptorBinaryForm([byte[]]$state.OriginalClientSecurity)
                [IO.Directory]::CreateDirectory($installRoot, $security) | Out-Null
            }
            if ($state.CreatedServiceDirectory -and (Test-FocusAppDirectoryPath $serviceRoot) -and
                !(Get-ChildItem -LiteralPath $serviceRoot -Force | Select-Object -First 1)) {
                Assert-FocusAppInstallDirectory $serviceRoot
                [IO.Directory]::Delete($serviceRoot)
            }
            if ($state.UserDeployment -and $state.MaintenanceStarted) {
                if ($state.PreviousClientLocation) {
                    if (!(Test-Path -LiteralPath $deploymentRegistryPath)) {
                        New-Item -Path $deploymentRegistryPath -Force | Out-Null
                    }
                    Set-ItemProperty -LiteralPath $deploymentRegistryPath -Name ClientLocation -Value $state.PreviousClientLocation
                    Set-ItemProperty -LiteralPath $deploymentRegistryPath -Name ClientVolume -Value $state.PreviousClientVolume
                } elseif (Test-Path -LiteralPath $deploymentRegistryPath) {
                    Remove-Item -LiteralPath $deploymentRegistryPath
                }
            }
            if ($state.HadService -and $state.MaintenanceStarted) {
                if ((Get-FocusAppServiceDacl $serviceName) -ne $state.PreviousServiceDacl) {
                    Set-FocusAppServiceDacl $serviceName $state.PreviousServiceDacl
                }
                if (Test-DataMaintenanceMayHaveChanged $state) {
                    # The new service may already have written/schema-migrated data.
                    # Do not start an older binary or restore a non-System identity
                    # against it. Retain both trees and require the installer to repair.
                    Set-Service -Name $serviceName -StartupType Disabled
                    [Console]::WriteLine('FOCUSTIME_DATA_REPAIR_REQUIRED: Original data retained; service remains disabled until repair verifies the data and LocalSystem account.')
                } else {
                    Restore-ServiceStartMode $state.StartMode $state.DelayedAutoStart
                    if ($state.WasRunning) { Start-Service -Name $serviceName }
                }
            }
            if ($trustRollbackFailure) { throw $trustRollbackFailure }
            if ($state.SetupRecoveryId -and !(Test-DataMaintenanceMayHaveChanged $state)) {
                # Inno clears this only after its original-user cleanup also
                # succeeds. Otherwise the next installer can finish Discard.
                [Console]::WriteLine('FOCUSTIME_RECOVERY_ID: '+$state.SetupRecoveryId)
            }
            [Console]::WriteLine('FOCUSTIME_ROLLBACK_COMPLETE')
        }
        'Uninstall' {
            $files = @(Get-UninstallServiceFiles)
            $userPath = $clientDeployment.ClientLocation
            if (Test-FocusAppDirectoryPath $installRoot) {
                Assert-FocusAppInstallParent $installRoot -ClientAncestors
                Assert-FocusAppInstallDirectory $installRoot -Client
            }
            $null = Get-OwnedService
            Request-ClientsExit
            Assert-ClientsClosed
            $serviceRemoved = $false
            $failed = $false
            try {
                Remove-OwnedService -RestoreStartOnFailure
                $serviceRemoved = $true
            } catch {
                $failed = $true
                [Console]::WriteLine('FOCUSTIME_ERROR: FOCUSTIME_UNINSTALL_SERVICE: ' + $_.Exception.Message)
            }
            try { Remove-StartupEntries }
            catch {
                $failed = $true
                [Console]::WriteLine('FOCUSTIME_ERROR: FOCUSTIME_UNINSTALL_STARTUP: ' + $_.Exception.Message)
            }
            if ($serviceRemoved) {
                try {
                    if ($userPath -and $clientDeployment.ClientVolume -eq (Get-FocusAppVolumeIdentity $userPath)) {
                        & (Join-Path $serviceRoot 'FocusApp.Service.exe') --interactive-client-deployment Uninstall $userPath $protectedClient ([guid]::NewGuid().ToString('N'))
                        if ($LASTEXITCODE -ne 0) { throw "FOCUSTIME_USER_UNINSTALL: $userPath ($LASTEXITCODE)" }
                    }
                    Remove-UninstallServiceFiles $files
                }
                catch {
                    $failed = $true
                    [Console]::WriteLine('FOCUSTIME_ERROR: FOCUSTIME_UNINSTALL_FILES: ' + $_.Exception.Message)
                }
            }
            if ($failed) { exit 1 }
        }
    }
} catch [UnauthorizedAccessException] {
    [Console]::WriteLine('FOCUSTIME_ERROR: FOCUSTIME_ACCESS: ' + $_.Exception.Message)
    exit 1
} catch {
    [Console]::WriteLine('FOCUSTIME_ERROR: ' + $_.Exception.Message)
    exit 1
}
