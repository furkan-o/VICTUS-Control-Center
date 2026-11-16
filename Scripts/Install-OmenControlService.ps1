#Requires -Version 5.1
<#
.SYNOPSIS
    Installs and starts the OMEN Control Center Hardware Service (LocalSystem Windows Service or Scheduled Task).
.PARAMETER Configuration
    Build configuration used when locating or building OmenControlCenter.Service.exe (default: Release).
.PARAMETER InstallDir
    Target installation directory accessible to LocalSystem (default: "$env:ProgramFiles\OmenControlCenter\Service").
.PARAMETER UseScheduledTask
    Register an elevated LocalSystem startup Scheduled Task (--console) instead of a Windows Service.
#>
[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",

    [string]$InstallDir = (Join-Path $env:ProgramFiles "OmenControlCenter\Service"),

    [switch]$UseScheduledTask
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
$DisplayName = "OMEN Control Center Hardware Service"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$CsprojPath = Join-Path $RepoRoot "OmenControlCenter.Service\OmenControlCenter.Service.csproj"
$BuildOutDir = Join-Path $RepoRoot "OmenControlCenter.Service\bin\x64\$Configuration\net11.0-windows10.0.19041.0\win-x64"

if (-not (Test-Path (Join-Path $BuildOutDir "OmenControlCenter.Service.exe"))) {
    Write-Host "Building OmenControlCenter.Service ($Configuration)..." -ForegroundColor Cyan
    & dotnet build $CsprojPath -c $Configuration -p:Platform=x64 --disable-build-servers
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed with exit code $LASTEXITCODE."
    }
}

if (-not (Test-Path (Join-Path $BuildOutDir "OmenControlCenter.Service.exe"))) {
    throw "Build output missing: $BuildOutDir\OmenControlCenter.Service.exe"
}

# Stop existing service or scheduled task before replacing files.
$existingSvc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($null -ne $existingSvc) {
    Write-Host "Stopping existing service '$ServiceName'..." -ForegroundColor Yellow
    if ($existingSvc.Status -ne [System.ServiceProcess.ServiceControllerStatus]::Stopped) {
        Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 2
    }
    & sc.exe delete $ServiceName | Out-Null
    Start-Sleep -Seconds 1
}

$existingTask = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
if ($null -ne $existingTask) {
    Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
}

Write-Host "Copying service binaries and assets to '$InstallDir'..." -ForegroundColor Cyan
New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
Copy-Item -Path (Join-Path $BuildOutDir "*") -Destination $InstallDir -Recurse -Force

# Install WHQL-signed PawnIO kernel driver if not already installed (used for CPU Package / per-core DTS).
$pawnIoExe = Join-Path $InstallDir "Drivers\PawnIO\PawnIO_setup.exe"
$pawnIoSvc = Get-Service -Name "PawnIO" -ErrorAction SilentlyContinue
if ($null -eq $pawnIoSvc -and (Test-Path $pawnIoExe)) {
    Write-Host "Installing PawnIO driver (for CPU Package & per-core DTS telemetry)..." -ForegroundColor Cyan
    $proc = Start-Process -FilePath $pawnIoExe -ArgumentList "-install", "-silent" -Wait -PassThru -NoNewWindow
    if ($proc.ExitCode -eq 0) {
        Write-Host "PawnIO driver installed successfully." -ForegroundColor Green
    }
    else {
        Write-Warning "PawnIO installer exited with code $($proc.ExitCode). CPU temps will still work via BIOS EC fallback."
    }
}
elseif ($null -ne $pawnIoSvc) {
    Write-Host "PawnIO driver already present ($($pawnIoSvc.Status))." -ForegroundColor DarkGreen
}

$ExePath = Join-Path $InstallDir "OmenControlCenter.Service.exe"

if ($UseScheduledTask) {
    Write-Host "Registering elevated LocalSystem Scheduled Task '$TaskName'..." -ForegroundColor Cyan
    $action = New-ScheduledTaskAction -Execute $ExePath -Argument "--console" -WorkingDirectory $InstallDir
    $trigger = New-ScheduledTaskTrigger -AtStartup
    $principal = New-ScheduledTaskPrincipal -UserId "NT AUTHORITY\SYSTEM" -LogonType ServiceAccount -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -ExecutionTimeLimit (New-TimeSpan -Days 0)
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
    Start-ScheduledTask -TaskName $TaskName
    Write-Host "Scheduled Task '$TaskName' registered and started." -ForegroundColor Green
}
else {
    Write-Host "Installing Windows Service '$ServiceName' (LocalSystem)..." -ForegroundColor Cyan
    $serviceDesc = "Provides elevated BIOS WMI, thermal fan curve, power mode sync, GPU MUX, and OMENLighting driver control for OMEN Control Center."
    New-Service -Name $ServiceName -BinaryPathName "`"$ExePath`"" -DisplayName $DisplayName -StartupType Automatic -DependsOn "Winmgmt" -Description $serviceDesc | Out-Null
    & sc.exe config $ServiceName depend= Winmgmt | Out-Null
    & sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/10000/restart/30000 | Out-Null

    Start-Service -Name $ServiceName
    $svc = Get-Service -Name $ServiceName
    Write-Host "Service '$ServiceName' installed and status is: $($svc.Status)" -ForegroundColor Green
}
