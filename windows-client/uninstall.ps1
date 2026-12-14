#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
if (Get-Service L0reVPNBroker -ErrorAction SilentlyContinue) {
    Stop-Service L0reVPNBroker
    sc.exe delete L0reVPNBroker
    if ($LASTEXITCODE -ne 0) { throw 'Could not remove the Windows service' }
}
if (Get-Service L0reVpnSplitTunnel -ErrorAction SilentlyContinue) {
    sc.exe stop L0reVpnSplitTunnel | Out-Null
    sc.exe delete L0reVpnSplitTunnel | Out-Null
}
$wireGuard = Join-Path $env:ProgramFiles 'WireGuard\wireguard.exe'
if (Test-Path -LiteralPath $wireGuard) { & $wireGuard /uninstalltunnelservice l0revpn }
$shortcut = Join-Path ([System.Environment]::GetFolderPath('CommonPrograms')) 'L0reVPN.lnk'
if (Test-Path -LiteralPath $shortcut -PathType Leaf) { Remove-Item -LiteralPath $shortcut -Force }
foreach ($path in @((Join-Path $env:ProgramFiles 'L0reVPN'), (Join-Path $env:ProgramData 'L0reVPN'))) {
    if (Test-Path -LiteralPath $path) {
        if ((Get-Item -LiteralPath $path).Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
            throw "Unexpected reparse point: $path"
        }
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
