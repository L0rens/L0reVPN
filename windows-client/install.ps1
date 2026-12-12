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

if (Get-Service L0reVPNBroker -ErrorAction SilentlyContinue) { Stop-Service L0reVPNBroker }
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
Copy-Item -Path (Join-Path $AppSource '*') -Destination (Join-Path $install 'App') -Force -Recurse
Copy-Item -Path (Join-Path $ServiceSource '*') -Destination (Join-Path $install 'Service') -Force -Recurse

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
