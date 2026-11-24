#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Plan', 'Prepare', 'Verify', 'Install', 'Commit', 'Rollback', 'Uninstall')]
    [string]$Action,
    [Parameter(Mandatory)]
    [string]$InstallDirectory,
    [Parameter(Mandatory)]
    [string]$TransactionDirectory,
    [version]$ReleaseVersion,
    [string]$ServiceScript,
    [string]$PayloadManifest,
    [long]$TemporaryBytes
)

$ErrorActionPreference = 'Stop'
$env:PSModulePath = [IO.Path]::Combine($PSHOME, 'Modules')
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$serviceName = 'FocusAppService'
$manifestName = 'FocusTime.InstallManifest.txt'
$versionName = 'FocusTime.ReleaseVersion.txt'
$registryPath = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{9ED4ACF8-F19E-4DFD-863D-38E7CA3DEA62}_is1'
. (Join-Path $PSScriptRoot 'FocusAppInstallDirectory.ps1')

$journal = Join-Path $TransactionDirectory 'state.clixml'
$clientBackup = Join-Path $TransactionDirectory 'client'
$serviceBackup = Join-Path $TransactionDirectory 'service'
$stagedService = Join-Path $TransactionDirectory 'service-staging'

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

function Get-InstalledClientProcesses {
    foreach ($process in Get-CimInstance Win32_Process -Filter "Name='FocusApp.Desktop.exe' OR Name='FocusApp.Agent.exe'") {
        if (!$process.ExecutablePath) { throw "FOCUSTIME_ACCESS: Cannot inspect client PID=$($process.ProcessId) Session=$($process.SessionId)." }
        if ([string]::Equals([IO.Path]::GetDirectoryName($process.ExecutablePath), $installRoot, [StringComparison]::OrdinalIgnoreCase)) {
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
    $agent = Join-Path $installRoot 'FocusApp.Agent.exe'
    if (![IO.File]::Exists($agent)) { throw "FOCUSTIME_CLIENTS_RUNNING: Exit helper is missing: $agent" }
    if ($clients.Name -contains 'FocusApp.Agent.exe') {
        $service = Get-OwnedService
        if ($service -and $service.State -eq 'Stopped' -and $service.StartMode -in 'Auto', 'Manual') {
            # The Agent needs the service to check forced focus and save before exiting.
            Start-Service -Name $serviceName
            Confirm-ServiceReady
        }
    }
    $start = [Diagnostics.ProcessStartInfo]::new($agent, '--exit-for-uninstall')
    $start.WorkingDirectory = $installRoot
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
    Assert-ClientsClosed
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
    $controller = New-ServiceController
    try {
        $status = $controller.get_Status()
        if ($status -eq 'Stopped') { return }
        if ($status -ne 'StopPending') { $controller.Stop() }
        $controller.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(25))
    } finally { $controller.Dispose() }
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

function Remove-OwnedService([switch]$RestoreStartOnFailure) {
    $service = Get-OwnedService
    if ($service) {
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
                        $startMode = if ($service.StartMode -eq 'Auto') { 'Automatic' } else { $service.StartMode }
                        Set-Service -Name $serviceName -StartupType $startMode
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

function Remove-StartupEntries {
    $agent = Join-Path $installRoot 'FocusApp.Agent.exe'
    $commands = @('"' + $agent + '" --autostart'; '"' + $agent + '"'; $agent)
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
                    $key.DeleteValue('FocusApp', $false)
                    $entry = $key.GetValue('FocusApp', $null)
                    if ($entry -is [string] -and $entry -in $commands) { throw 'The startup value remains after removal.' }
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
    $installRoot = Get-FocusAppInstallPath $InstallDirectory
    $serviceRoot = Get-FocusAppInstallPath (Get-FocusAppServiceDirectory)
    $servicePath = '"' + (Join-Path $serviceRoot 'FocusApp.Service.exe') + '"'
    $legacyServicePath = $null
    if ($Action -in 'Install', 'Commit', 'Rollback') {
        $state = Import-Clixml -LiteralPath $journal
        if ($state.Root -ne $installRoot) { throw 'Installation transaction directory mismatch.' }
        $legacyServicePath = $state.PreviousServicePath
    }
    switch ($Action) {
        'Plan' {
            $registration = Get-ItemProperty -LiteralPath $registryPath -ErrorAction SilentlyContinue
            $installedPath = $registration.'Inno Setup: App Path'
            if ($installedPath) {
                if ($installRoot -ne $installedPath.TrimEnd('\')) { throw "FOCUSTIME_RELOCATION: $installedPath" }
                [Console]::WriteLine('FOCUSTIME_UPGRADE')
            } elseif ((Test-FocusAppDirectoryPath $installRoot) -and
                (Get-ChildItem -LiteralPath $installRoot -Force | Select-Object -First 1)) {
                # Use a dedicated child in an occupied folder so that no pre-existing file can be overwritten.
                $installRoot = Join-Path $installRoot 'FocusApp'
            }
            if ($installRoot -eq $serviceRoot -or
                $installRoot.StartsWith($serviceRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
                throw "FOCUSTIME_RESERVED: $installRoot"
            }
            $null = Test-FocusAppDirectoryPath $installRoot
            Assert-InstallPathLength $installRoot $PayloadManifest
            [Console]::WriteLine('FOCUSTIME_TARGET: ' + $installRoot)
        }
        'Prepare' {
            Assert-ClientsClosed
            $registration = Get-ItemProperty -LiteralPath $registryPath -ErrorAction SilentlyContinue
            $installedPath = $registration.'Inno Setup: App Path'
            $upgrade = [bool]$installedPath
            $existing = Test-FocusAppDirectoryPath $installRoot
            $clientManifest = Join-Path $installRoot $manifestName
            $legacyUninstaller = $null

            if ($upgrade) {
                if ($installRoot -ne $installedPath.TrimEnd('\')) { throw "FOCUSTIME_RELOCATION: $installedPath" }
                Assert-FocusAppInstallDirectory $installRoot -Client
                $installedVersion = [version](Get-Content -Raw -LiteralPath (Join-Path $installRoot $versionName)).Trim()
                if ($ReleaseVersion -lt $installedVersion) { throw "FOCUSTIME_DOWNGRADE: $installedVersion" }
                if ($installedVersion -lt [version]'0.1.3') {
                    # Only a registered legacy installation can authorize migrating an existing service.
                    Assert-FocusAppInstallDirectory $installRoot
                    $legacyServicePath = '"' + (Join-Path $installRoot 'FocusApp.Service.exe') + '"'
                    $previousUninstaller = ([string]$registration.UninstallString).Trim('"')
                    if ([IO.Path]::GetDirectoryName($previousUninstaller) -eq $installRoot -and
                        [IO.Path]::GetFileName($previousUninstaller) -match '^unins\d+\.exe$') {
                        $legacyUninstaller = $previousUninstaller
                    }
                }
            } elseif ($existing -and (Get-ChildItem -LiteralPath $installRoot -Force | Select-Object -First 1)) {
                throw "FOCUSTIME_OCCUPIED_PATH: $installRoot"
            }

            Assert-FocusAppInstallParent $serviceRoot
            $serviceDirectoryExists = Test-FocusAppDirectoryPath $serviceRoot
            if ($serviceDirectoryExists) {
                Assert-FocusAppInstallDirectory $serviceRoot
                if (!$upgrade -and (Get-ChildItem -LiteralPath $serviceRoot -Force | Select-Object -First 1)) {
                    throw "FOCUSTIME_OCCUPIED_PATH: $serviceRoot"
                }
            }
            $service = Get-OwnedService
            if ($service -and !$upgrade) { throw "FOCUSTIME_FOREIGN_SERVICE: $($service.PathName)" }

            New-Item -ItemType Directory -Path $TransactionDirectory -Force | Out-Null
            $previousFiles = @()
            $previousServiceFiles = @()
            if ($upgrade) {
                $backupBytes = Get-BackupSize $installRoot
                if ($serviceDirectoryExists) { $backupBytes += Get-BackupSize $serviceRoot }
                $temporaryDrive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($TransactionDirectory))
                if ($temporaryDrive.AvailableFreeSpace -lt ($TemporaryBytes + $backupBytes)) {
                    throw "FOCUSTIME_DISK_SPACE: $($temporaryDrive.Name)"
                }
                $previousFiles = @(Get-PayloadFiles $clientManifest)
                Copy-InstallTree $installRoot $clientBackup
                if ($serviceDirectoryExists) {
                    $serviceManifest = Join-Path $serviceRoot $manifestName
                    if ([IO.File]::Exists($serviceManifest)) { $previousServiceFiles = @(Get-PayloadFiles $serviceManifest) }
                    Copy-InstallTree $serviceRoot $serviceBackup
                }
            }
            $state = [pscustomobject]@{
                Root = $installRoot
                Upgrade = $upgrade
                HadService = [bool]$service
                WasRunning = $service -and $service.State -eq 'Running'
                StartMode = if ($service) { $service.StartMode } else { '' }
                PreviousServicePath = if ($service) { $service.PathName } else { $null }
                PreviousFiles = $previousFiles
                PreviousServiceFiles = $previousServiceFiles
                LegacyUninstaller = $legacyUninstaller
                CreatedClient = $false
                CreatedServiceDirectory = $false
                OriginalClientSecurity = if ($existing -and !$upgrade) {
                    (Get-Acl -LiteralPath $installRoot).GetSecurityDescriptorBinaryForm()
                } else { $null }
            }
            $state | Export-Clixml -LiteralPath $journal
            if (!$upgrade) {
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
            Stop-OwnedServiceForMaintenance
        }
        'Verify' {
            Assert-FocusAppInstallDirectory $installRoot -Client
            Assert-FocusAppInstallDirectory $serviceRoot
        }
        'Install' {
            Assert-FocusAppInstallDirectory $installRoot -Client
            Assert-FocusAppInstallDirectory $serviceRoot
            try {
                [Console]::WriteLine('FOCUSTIME_SERVICE_COPY')
                Copy-InstallTree $stagedService $serviceRoot
                [Console]::WriteLine('FOCUSTIME_SERVICE_REGISTER')
                & $ServiceScript -InstallDirectory $serviceRoot -PreviousBinaryPath $legacyServicePath
                [Console]::WriteLine('FOCUSTIME_SERVICE_VERIFY')
                Confirm-ServiceReady
            } catch {
                $failure = $_
                try { Stop-OwnedServiceForMaintenance } catch { Write-Output "Could not stop service: $($_.Exception.Message)" }
                throw $failure
            }
        }
        'Commit' {
            Assert-FocusAppInstallDirectory $installRoot -Client
            Assert-FocusAppInstallDirectory $serviceRoot
            foreach ($part in @(
                @{ Root = $installRoot; Before = $state.PreviousFiles }
                @{ Root = $serviceRoot; Before = $state.PreviousServiceFiles }
            )) {
                $current = @(Get-PayloadFiles (Join-Path $part.Root $manifestName))
                Remove-PayloadFiles $part.Root @($part.Before | Where-Object { $_ -notin $current })
            }
            if ($state.LegacyUninstaller) {
                foreach ($extension in '.exe', '.dat', '.msg') {
                    [IO.File]::Delete([IO.Path]::ChangeExtension($state.LegacyUninstaller, $extension))
                }
            }
        }
        'Rollback' {
            Stop-AndRestoreService $state
            $stagedManifest = Join-Path $stagedService $manifestName
            if ([IO.File]::Exists($stagedManifest)) {
                Assert-FocusAppInstallDirectory $serviceRoot
                $newServiceFiles = @(Get-PayloadFiles $stagedManifest | Where-Object { $_ -notin $state.PreviousServiceFiles })
                if (![IO.Directory]::Exists($serviceBackup)) { $newServiceFiles += $manifestName }
                Remove-PayloadFiles $serviceRoot $newServiceFiles
            }
            if ($state.Upgrade) {
                Assert-FocusAppInstallDirectory $installRoot -Client
                Copy-InstallTree $clientBackup $installRoot
                if ([IO.Directory]::Exists($serviceBackup)) {
                    Assert-FocusAppInstallDirectory $serviceRoot
                    Copy-InstallTree $serviceBackup $serviceRoot
                }
            } elseif ($state.CreatedClient -and (Test-FocusAppDirectoryPath $installRoot) -and
                !(Get-ChildItem -LiteralPath $installRoot -Force | Select-Object -First 1)) {
                Assert-FocusAppInstallDirectory $installRoot -Client
                [IO.Directory]::Delete($installRoot)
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
            if ($state.HadService) {
                $startMode = if ($state.StartMode -eq 'Auto') { 'Automatic' } else { $state.StartMode }
                Set-Service -Name $serviceName -StartupType $startMode
                if ($state.WasRunning) { Start-Service -Name $serviceName }
            }
        }
        'Uninstall' {
            $files = @(Get-UninstallServiceFiles)
            if (Test-FocusAppDirectoryPath $installRoot) { Assert-FocusAppInstallDirectory $installRoot -Client }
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
                try { Remove-UninstallServiceFiles $files }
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
