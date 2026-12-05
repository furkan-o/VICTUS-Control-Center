#Requires -Version 5.1
<#
.SYNOPSIS
    Installs the HP OMENLighting Virtual HID Framework (VHF) driver for Windows Dynamic Lighting (LampArray).
.PARAMETER LightingDevice
    Driver LightingDevice value (0 = FourZone, 1 = LightBar, 2 = Chassis, 3 = FourZoneAni). Default: 0.
#>
[CmdletBinding()]
param(
    [ValidateRange(0, 3)]
    [int]$LightingDevice = 0
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Test-IsAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

if (-not (Test-IsAdministrator)) {
    throw "This script must be run from an elevated (Administrator) PowerShell prompt."
}

$RepoRoot = Split-Path -Parent $PSScriptRoot
$InfPath = Join-Path $RepoRoot "Drivers\OMENLighting\OMENLighting.inf"
if (-not (Test-Path $InfPath)) {
    $BundleServiceInf = Join-Path $RepoRoot "Service\Drivers\OMENLighting\OMENLighting.inf"
    if (Test-Path $BundleServiceInf) {
        $InfPath = $BundleServiceInf
    }
}

if (-not (Test-Path $InfPath)) {
    throw "OMENLighting.inf not found at '$InfPath'."
}

$DriverDir = Split-Path -Parent $InfPath
$TxtPath = Join-Path $DriverDir "LightingDevice.txt"
Set-Content -Path $TxtPath -Value $LightingDevice.ToString() -Encoding Ascii -NoNewline

Write-Host "Checking for previously published omenlighting.inf packages..." -ForegroundColor Cyan
$enumOut = (& pnputil.exe /enum-drivers /class HIDClass | Out-String)
$blocks = $enumOut -split "(\r?\n){2,}"
foreach ($block in $blocks) {
    if ($block -match "omenlighting\.inf" -and $block -match "(?m)^[^\r\n:]+:\s*(oem\d+\.inf)\b") {
        $oldInf = $Matches[1]
        Write-Host "Removing old driver package $oldInf..." -ForegroundColor Yellow
        & pnputil.exe /delete-driver $oldInf /uninstall /force | Out-Host
    }
}

$ParamsKey = "HKLM:\SYSTEM\CurrentControlSet\Services\OMENLighting\Parameters"
if (-not (Test-Path $ParamsKey)) {
    New-Item -Path $ParamsKey -Force | Out-Null
}
Set-ItemProperty -Path $ParamsKey -Name "LightingDevice" -Value $LightingDevice -Type DWord

Write-Host "Installing '$InfPath' via pnputil..." -ForegroundColor Cyan
& pnputil.exe /add-driver $InfPath /install | Out-Host
$pnpExit = $LASTEXITCODE
if ($pnpExit -ne 0 -and $pnpExit -ne 3010) {
    throw "pnputil /add-driver failed with exit code $pnpExit."
}

Set-ItemProperty -Path $ParamsKey -Name "LightingDevice" -Value $LightingDevice -Type DWord
& pnputil.exe /restart-device "ROOT\OMENLighting\0" 2>$null | Out-Null

Write-Host "Configured HKLM\...\OMENLighting\Parameters\LightingDevice = $LightingDevice" -ForegroundColor Green

$svc = Get-Service -Name "OMENLighting" -ErrorAction SilentlyContinue
if ($null -ne $svc -and $svc.Status -ne [System.ServiceProcess.ServiceControllerStatus]::Running) {
    Start-Service -Name "OMENLighting" -ErrorAction SilentlyContinue
}

if ($pnpExit -eq 3010) {
    Write-Host "Driver installed. A system reboot may be required before Windows Dynamic Lighting activates." -ForegroundColor Yellow
}
else {
    Write-Host "OMENLighting VHF driver installation completed." -ForegroundColor Green
}
