#Requires -Version 5.1
<#
.SYNOPSIS
    Installs and starts the OMEN Control Center Hardware Service (LocalSystem Windows Service or Scheduled Task).
.PARAMETER Configuration
    Build configuration used when locating or building VictusControlCenter.Service.exe (default: Release).
.PARAMETER InstallDir
    Target installation directory accessible to LocalSystem (default: "$env:ProgramFiles\VictusControlCenter\Service").
.PARAMETER UseScheduledTask
    Register an elevated LocalSystem startup Scheduled Task (--console) instead of a Windows Service.
#>
[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",

    [string]$InstallDir = (Join-Path $env:ProgramFiles "VictusControlCenter\Service"),

    [switch]$UseScheduledTask,

    [switch]$SkipBuild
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
$DisplayName = "OMEN Control Center Hardware Service"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$CsprojPath = Join-Path $RepoRoot "VictusControlCenter.Service\VictusControlCenter.Service.csproj"
$BuildOutDir = Join-Path $RepoRoot "VictusControlCenter.Service\bin\x64\$Configuration\net11.0-windows10.0.19041.0\win-x64"

if (-not $SkipBuild) {
    Write-Host "Building VictusControlCenter.Service ($Configuration)..." -ForegroundColor Cyan
    & dotnet build $CsprojPath -c $Configuration -p:Platform=x64 --disable-build-servers
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed with exit code $LASTEXITCODE."
    }
}

if (-not (Test-Path (Join-Path $BuildOutDir "VictusControlCenter.Service.exe"))) {
    throw "Build output missing: $BuildOutDir\VictusControlCenter.Service.exe"
}

# Stop existing or legacy service / scheduled task before replacing files.
foreach ($svcToStop in @($ServiceName, "OmenControlCenterService")) {
    $existingSvc = Get-Service -Name $svcToStop -ErrorAction SilentlyContinue
    if ($null -ne $existingSvc) {
        Write-Host "Stopping existing service '$svcToStop'..." -ForegroundColor Yellow
        if ($existingSvc.Status -ne [System.ServiceProcess.ServiceControllerStatus]::Stopped) {
            Stop-Service -Name $svcToStop -Force -ErrorAction SilentlyContinue
            try {
                $existingSvc.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(15))
            }
            catch {
                Write-Warning "Service '$svcToStop' did not reach Stopped within 15s."
            }
        }
        & sc.exe delete $svcToStop | Out-Null
        Start-Sleep -Seconds 1
    }
}

foreach ($taskToRemove in @($TaskName, "OmenControlCenterServiceTask")) {
    $existingTask = Get-ScheduledTask -TaskName $taskToRemove -ErrorAction SilentlyContinue
    if ($null -ne $existingTask) {
        Stop-ScheduledTask -TaskName $taskToRemove -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $taskToRemove -Confirm:$false
    }
}

Get-Process -Name "OmenControlCenter.Service" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Get-Process -Name "VictusControlCenter.Service" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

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

$ExePath = Join-Path $InstallDir "VictusControlCenter.Service.exe"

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
