#Requires -Version 5.1
<#
.SYNOPSIS
    Stops and uninstalls VictusControlCenterService (and any fallback scheduled task).
.PARAMETER InstallDir
    Installation directory to remove (default: "$env:ProgramFiles\VictusControlCenter\Service").
.PARAMETER RemoveProgramData
    Also delete persisted %ProgramData%\VictusControlCenter\service-settings.json.
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:ProgramFiles "VictusControlCenter\Service"),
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

foreach ($svcName in @($ServiceName, "OmenControlCenterService")) {
    $svc = Get-Service -Name $svcName -ErrorAction SilentlyContinue
    if ($null -ne $svc) {
        Write-Host "Stopping '$svcName'..." -ForegroundColor Yellow
        if ($svc.Status -ne [System.ServiceProcess.ServiceControllerStatus]::Stopped) {
            Stop-Service -Name $svcName -Force -ErrorAction SilentlyContinue
            try {
                $svc.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(15))
            }
            catch {
                Write-Warning "Service '$svcName' did not reach Stopped within 15s."
            }
        }
        Write-Host "Removing service '$svcName'..." -ForegroundColor Cyan
        & sc.exe delete $svcName | Out-Null
    }
    elseif ($svcName -eq $ServiceName) {
        Write-Host "Windows Service '$svcName' is not installed." -ForegroundColor DarkGray
    }
}

foreach ($tName in @($TaskName, "OmenControlCenterServiceTask")) {
    $task = Get-ScheduledTask -TaskName $tName -ErrorAction SilentlyContinue
    if ($null -ne $task) {
        Write-Host "Removing Scheduled Task '$tName'..." -ForegroundColor Cyan
        Stop-ScheduledTask -TaskName $tName -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $tName -Confirm:$false
    }
}

# Terminate lingering console instances if any.
Get-Process -Name "VictusControlCenter.Service","OmenControlCenter.Service" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

if (Test-Path $InstallDir) {
    Write-Host "Removing installation directory '$InstallDir'..." -ForegroundColor Cyan
    Remove-Item -Path $InstallDir -Recurse -Force -ErrorAction SilentlyContinue
}

if ($RemoveProgramData) {
    $progDataDir = Join-Path $env:ProgramData "VictusControlCenter"
    if (Test-Path $progDataDir) {
        Write-Host "Removing persisted settings '$progDataDir'..." -ForegroundColor Yellow
        Remove-Item -Path $progDataDir -Recurse -Force
    }
}

Write-Host "OMEN Control Center Hardware Service uninstalled." -ForegroundColor Green
