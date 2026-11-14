#Requires -Version 5.1
<#
.SYNOPSIS
    Stops and uninstalls OmenControlCenterService (and any fallback scheduled task).
.PARAMETER InstallDir
    Installation directory to remove (default: "$env:ProgramFiles\OmenControlCenter\Service").
.PARAMETER RemoveProgramData
    Also delete persisted %ProgramData%\OmenControlCenter\service-settings.json.
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:ProgramFiles "OmenControlCenter\Service"),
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

$ServiceName = "OmenControlCenterService"
$TaskName = "OmenControlCenterServiceTask"

$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($null -ne $svc) {
    Write-Host "Stopping '$ServiceName'..." -ForegroundColor Yellow
    if ($svc.Status -ne [System.ServiceProcess.ServiceControllerStatus]::Stopped) {
        Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 2
    }
    Write-Host "Removing service '$ServiceName'..." -ForegroundColor Cyan
    & sc.exe delete $ServiceName | Out-Null
}
else {
    Write-Host "Windows Service '$ServiceName' is not installed." -ForegroundColor DarkGray
}

$task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
if ($null -ne $task) {
    Write-Host "Removing Scheduled Task '$TaskName'..." -ForegroundColor Cyan
    Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
}

# Terminate lingering console instances if any.
Get-Process -Name "OmenControlCenter.Service" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

if (Test-Path $InstallDir) {
    Write-Host "Removing installation directory '$InstallDir'..." -ForegroundColor Cyan
    Remove-Item -Path $InstallDir -Recurse -Force -ErrorAction SilentlyContinue
}

if ($RemoveProgramData) {
    $progDataDir = Join-Path $env:ProgramData "OmenControlCenter"
    if (Test-Path $progDataDir) {
        Write-Host "Removing persisted settings '$progDataDir'..." -ForegroundColor Yellow
        Remove-Item -Path $progDataDir -Recurse -Force
    }
}

Write-Host "OMEN Control Center Hardware Service uninstalled." -ForegroundColor Green
