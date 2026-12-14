#Requires -RunAsAdministrator
param(
    [Parameter(Mandatory)] [string] $AppSource,
    [Parameter(Mandatory)] [string] $ServiceSource,
    [Parameter(Mandatory)] [string] $UserSid
)
$ErrorActionPreference = 'Stop'
$owner = [System.Security.Principal.SecurityIdentifier]::new($UserSid)
$system = [System.Security.Principal.SecurityIdentifier]::new('S-1-5-18')
$administrators = [System.Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$install = Join-Path $env:ProgramFiles 'L0reVPN'
$state = Join-Path $env:ProgramData 'L0reVPN'
$wireGuard = Join-Path $env:ProgramFiles 'WireGuard'

foreach ($file in @((Join-Path $AppSource 'LoreVpn.exe'), (Join-Path $ServiceSource 'LoreVpn.Service.exe'))) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Required file not found: $file" }
}
$awgRuntime = Join-Path $ServiceSource 'awg-runtime'
$missingAwgFiles = @('lorevpn-awg-service.exe', 'wintun.dll', 'awg.exe' |
    Where-Object { -not (Test-Path -LiteralPath (Join-Path $awgRuntime $_) -PathType Leaf) })
if ($missingAwgFiles.Count -gt 0 -and
    (-not (Test-Path -LiteralPath (Join-Path $wireGuard 'wireguard.exe') -PathType Leaf) -or
     -not (Test-Path -LiteralPath (Join-Path $wireGuard 'wg.exe') -PathType Leaf))) {
    throw 'Install the complete AmneziaWG runtime or official WireGuard.'
}

foreach ($path in @($install, $state, (Join-Path $install 'App'), (Join-Path $install 'Service'))) {
    $directory = New-Item -ItemType Directory -Force -Path $path
    if ($directory.Attributes -band [System.IO.FileAttributes]::ReparsePoint) { throw "Invalid install path: $path" }
}

$installedExe = Join-Path $install 'App\LoreVpn.exe'
$running = @(Get-Process -Name LoreVpn -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -eq $installedExe })
if ($running.Count -gt 0) {
    Add-Type -AssemblyName System.Windows.Forms
    $choice = [System.Windows.Forms.MessageBox]::Show(
        'Close L0reVPN and install the update? Any active VPN connection will be disconnected.',
        'L0reVPN Update',
        [System.Windows.Forms.MessageBoxButtons]::OKCancel,
        [System.Windows.Forms.MessageBoxIcon]::Question)
    if ($choice -ne [System.Windows.Forms.DialogResult]::OK) { exit 21 }
}
foreach ($process in $running) {
    if (-not $process.HasExited) {
        try { Stop-Process -InputObject $process -Force }
        catch { if (-not $process.HasExited) { throw } }
    }
    if (-not $process.WaitForExit(10000)) { throw 'Timed out waiting for L0reVPN to close.' }
}

$broker = Get-Service L0reVPNBroker -ErrorAction SilentlyContinue
if ($broker) {
    Stop-Service L0reVPNBroker
    $broker.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(30))
}
# The split tunnel driver keeps its .sys file open while loaded; unload it so the files can be replaced.
if (Get-Service L0reVpnSplitTunnel -ErrorAction SilentlyContinue) {
    sc.exe stop L0reVpnSplitTunnel | Out-Null
    Start-Sleep -Milliseconds 700
}
$acl = [System.Security.AccessControl.DirectorySecurity]::new()
$acl.SetOwner($administrators)
$acl.SetAccessRuleProtection($true, $false)
foreach ($sid in @($system, $administrators)) {
    $rule = [System.Security.AccessControl.FileSystemAccessRule]::new(
        $sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
    $acl.AddAccessRule($rule)
}
Set-Acl -LiteralPath $state -AclObject $acl
$ownerFile = Join-Path $state 'owner.sid'
if ((Test-Path -LiteralPath $ownerFile) -and ((Get-Item -LiteralPath $ownerFile).Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
    throw 'Invalid owner file'
}
Set-Content -LiteralPath $ownerFile -Encoding ASCII -Value $owner.Value
function Copy-ClientDirectory([string]$SourceDirectory, [string]$TargetDirectory) {
    for ($attempt = 0; $attempt -lt 6; $attempt++) {
        try {
            Copy-Item -Path (Join-Path $SourceDirectory '*') -Destination $TargetDirectory -Force -Recurse -ErrorAction Stop
            return
        } catch [System.IO.IOException] {
            if ($attempt -eq 5 -or ($_.Exception.HResult -band 65535) -notin @(32, 33)) { throw }
            Start-Sleep -Milliseconds 750
        }
    }
}
Copy-ClientDirectory $ServiceSource (Join-Path $install 'Service')
Copy-ClientDirectory $AppSource (Join-Path $install 'App')

if (-not (Get-Service L0reVPNBroker -ErrorAction SilentlyContinue)) {
    $service = Join-Path $install 'Service\LoreVpn.Service.exe'
    New-Service -Name L0reVPNBroker -BinaryPathName ('"' + $service + '"') -DisplayName 'L0reVPN Broker' -StartupType Automatic
}
Start-Service L0reVPNBroker
$app = Join-Path $install 'App\LoreVpn.exe'
$programs = [System.Environment]::GetFolderPath('CommonPrograms')
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut((Join-Path $programs 'L0reVPN.lnk'))
$shortcut.TargetPath = $app
$shortcut.WorkingDirectory = Split-Path $app
$shortcut.IconLocation = "$app,0"
$shortcut.Description = 'L0reVPN'
$shortcut.Save()
Write-Output $app
