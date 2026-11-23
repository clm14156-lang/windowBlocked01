param([Parameter(Mandatory)][string]$InstallDirectory)

$ErrorActionPreference = 'Stop'
$InstallDirectory = [IO.Path]::GetFullPath($InstallDirectory)
$agent = Join-Path $InstallDirectory 'FocusApp.Agent.exe'
if (!(Test-Path -LiteralPath $agent -PathType Leaf)) { throw "Installed client was not found: $agent" }
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        Start-Process -FilePath $agent -WorkingDirectory $InstallDirectory -ArgumentList '--open'
        return
    }

    # Setup may already have been elevated at startup. Use the interactive desktop's
    # Explorer instance so the client starts with the same token as its shortcut.
    $shell = New-Object -ComObject Shell.Application
    [int]$handle = 0
    $desktop = $shell.Windows().FindWindowSW(0, 0, 8, [ref]$handle, 1)
    if (!$desktop -or !$handle) { throw 'Could not find the interactive Explorer desktop.' }
    $desktop.Document.Application.ShellExecute($agent, '--open', $InstallDirectory, 'open', 1)
} finally { $identity.Dispose() }
