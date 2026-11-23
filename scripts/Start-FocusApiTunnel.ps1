[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_.-]*$')]
    [string]$SshUser = 'jingcai',
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9.-]*$')]
    [string]$SshHost = '192.168.1.8',
    [ValidateRange(1, 65535)]
    [int]$SshPort = 22,
    [ValidateRange(1024, 65535)]
    [int]$LocalPort = 5080,
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9.-]*$')]
    [string]$RemoteApiHost = '192.168.1.8',
    [ValidateRange(1, 65535)]
    [int]$RemoteApiPort = 5080
)

$ErrorActionPreference = 'Stop'
$ssh = Get-Command ssh.exe -CommandType Application -ErrorAction Stop

# Never replace an existing listener or expose the forwarded API to the LAN.
$probe = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $LocalPort)
try {
    $probe.Start()
} catch {
    throw "127.0.0.1:$LocalPort is already in use or cannot be bound. No existing process was stopped."
} finally {
    $probe.Stop()
}

$forward = '127.0.0.1:{0}:{1}:{2}' -f $LocalPort, $RemoteApiHost, $RemoteApiPort
$sshArguments = @(
    '-N', '-T',
    '-p', [string]$SshPort,
    '-L', $forward,
    '-o', 'ExitOnForwardFailure=yes',
    '-o', 'StrictHostKeyChecking=yes',
    '-o', 'ConnectTimeout=10',
    '-o', 'ServerAliveInterval=30',
    '-o', 'ServerAliveCountMax=3',
    ('{0}@{1}' -f $SshUser, $SshHost)
)

$Host.UI.RawUI.WindowTitle = 'FocusTime API SSH tunnel'
Write-Host ("Forwarding http://127.0.0.1:{0}/ to {1}:{2} through SSH {3}@{4}:{5}." -f
    $LocalPort, $RemoteApiHost, $RemoteApiPort, $SshUser, $SshHost, $SshPort)
Write-Host 'Enter the SSH password in this window if requested. Keep this window open while testing.'
Write-Host 'Press Ctrl+C to stop the tunnel. The Linux API will remain running.'

& $ssh.Source @sshArguments
if ($LASTEXITCODE -ne 0) {
    throw "SSH tunnel exited with code $LASTEXITCODE. Check authentication and port availability."
}
