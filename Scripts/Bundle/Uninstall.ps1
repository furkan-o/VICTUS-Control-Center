#Requires -Version 5.1
<#
.SYNOPSIS
    Uninstalls VictusControlCenter.App (MSIX) and VictusControlCenterService (Windows Service / Scheduled Task).
.PARAMETER RemoveProgramData
    Also delete persisted %ProgramData%\VictusControlCenter\service-settings.json.
#>
[CmdletBinding()]
param(
    [switch]$RemoveProgramData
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

$ServiceName = "VictusControlCenterService"
$TaskName = "VictusControlCenterServiceTask"
$InstallDir = Join-Path $env:ProgramFiles "VictusControlCenter\Service"

Write-Host "1/2 Removing VICTUS Control Center MSIX package(s)..." -ForegroundColor Cyan
$pkgs = Get-AppxPackage -Name "*VictusControlCenter*" -ErrorAction SilentlyContinue
if ($pkgs) {
    foreach ($pkg in $pkgs) {
        Write-Host "Removing $($pkg.PackageFullName)..." -ForegroundColor Yellow
        Remove-AppxPackage -Package $pkg.PackageFullName
    }
}
else {
    Write-Host "No VictusControlCenter MSIX package installed for current user." -ForegroundColor DarkGray
}

Write-Host "2/2 Stopping and removing hardware control service..." -ForegroundColor Cyan
foreach ($svcName in @($ServiceName, "OmenControlCenterService")) {
    $svc = Get-Service -Name $svcName -ErrorAction SilentlyContinue
    if ($null -ne $svc) {
        if ($svc.Status -ne [System.ServiceProcess.ServiceControllerStatus]::Stopped) {
            Stop-Service -Name $svcName -Force -ErrorAction SilentlyContinue
            try {
                $svc.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(15))
            }
            catch {
                Write-Warning "Service '$svcName' did not reach Stopped within 15s."
            }
        }
        & sc.exe delete $svcName | Out-Null
    }
}

foreach ($tName in @($TaskName, "OmenControlCenterServiceTask")) {
    $task = Get-ScheduledTask -TaskName $tName -ErrorAction SilentlyContinue
    if ($null -ne $task) {
        Stop-ScheduledTask -TaskName $tName -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $tName -Confirm:$false
    }
}

Get-Process -Name "VictusControlCenter.Service","OmenControlCenter.Service" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

if (Test-Path $InstallDir) {
    Remove-Item -Path $InstallDir -Recurse -Force -ErrorAction SilentlyContinue
}

if ($RemoveProgramData) {
    $progDataDir = Join-Path $env:ProgramData "VictusControlCenter"
    if (Test-Path $progDataDir) {
        Write-Host "Removing persisted settings '$progDataDir'..." -ForegroundColor Yellow
        Remove-Item -Path $progDataDir -Recurse -Force
    }
}

Write-Host "VICTUS Control Center uninstalled." -ForegroundColor Green
