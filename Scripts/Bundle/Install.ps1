#Requires -Version 5.1
<#
.SYNOPSIS
    Installs VictusControlCenterService (LocalSystem), trusts the package signing certificate, and installs the VictusControlCenter.App MSIX package.
.PARAMETER InstallLightingDriver
    Also install the OMENLighting VHF driver for Windows Dynamic Lighting (LampArray).
.PARAMETER UseScheduledTask
    Register an elevated LocalSystem startup Scheduled Task (--console) instead of a Windows Service.
.PARAMETER RelaunchApp
    Relaunch the VICTUS Control Center app after MSIX installation finishes (used by the in-app updater).
#>
[CmdletBinding()]
param(
    [switch]$InstallLightingDriver,
    [switch]$UseScheduledTask,
    [switch]$RelaunchApp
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
$InstallDir = Join-Path $env:ProgramFiles "VictusControlCenter\Service"

$BundleServiceDir = Join-Path $PSScriptRoot "Service"
$BundleAppDir = Join-Path $PSScriptRoot "App"
$ServiceExeSource = Join-Path $BundleServiceDir "VictusControlCenter.Service.exe"

if (-not (Test-Path $ServiceExeSource)) {
    throw "Bundled service executable not found at '$ServiceExeSource'."
}

$CerFile = Get-ChildItem -Path $BundleAppDir -Filter "*.cer" -ErrorAction SilentlyContinue | Select-Object -First 1
$MsixFile = Get-ChildItem -Path $BundleAppDir -Filter "*.msix" -ErrorAction SilentlyContinue | Select-Object -First 1

if (-not $CerFile -or -not $MsixFile) {
    throw "Bundled MSIX package or certificate (.cer) not found under '$BundleAppDir'."
}

Write-Host "1/4 Stopping any existing control service instances..." -ForegroundColor Cyan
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
        $deleteDeadline = (Get-Date).AddSeconds(10)
        while ((Get-Service -Name $svcToStop -ErrorAction SilentlyContinue) -and ((Get-Date) -lt $deleteDeadline)) {
            Start-Sleep -Milliseconds 250
        }
        Start-Sleep -Milliseconds 500
    }
}

foreach ($taskToRemove in @($TaskName, "OmenControlCenterServiceTask")) {
    $existingTask = Get-ScheduledTask -TaskName $taskToRemove -ErrorAction SilentlyContinue
    if ($null -ne $existingTask) {
        Stop-ScheduledTask -TaskName $taskToRemove -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $taskToRemove -Confirm:$false
    }
}

$killedServiceProcess = $false
foreach ($procName in @("OmenControlCenter.Service", "VictusControlCenter.Service")) {
    $procs = @(Get-Process -Name $procName -ErrorAction SilentlyContinue)
    if ($procs.Count -gt 0) {
        $procs | Stop-Process -Force -ErrorAction SilentlyContinue
        $killedServiceProcess = $true
    }
}
if ($killedServiceProcess) {
    Start-Sleep -Milliseconds 500
}

Write-Host "2/4 Copying service files to '$InstallDir'..." -ForegroundColor Cyan
New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
# Use robocopy so deep extraction paths (>260 chars in Windows PowerShell 5.1) never fail on long OmenData JSON filenames.
$roboSrc = $BundleServiceDir.TrimEnd('\')
$roboDst = $InstallDir.TrimEnd('\')
$roboOut = & robocopy.exe $roboSrc $roboDst /E /IS /IT /R:3 /W:1 /NFL /NDL /NJH /NJS /NC /NS /NP 2>&1
$roboRc = $LASTEXITCODE
if ($roboRc -ge 8) {
    $detail = ($roboOut | Out-String).Trim()
    throw "Failed to copy service files from '$roboSrc' to '$roboDst' (robocopy exit code $roboRc). $detail"
}

# Install WHQL-signed PawnIO kernel driver if not already installed.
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

if ($InstallLightingDriver) {
    $lightingScript = Join-Path $PSScriptRoot "Scripts\Install-OmenLightingDriver.ps1"
    if (Test-Path $lightingScript) {
        Write-Host "Installing OMENLighting VHF driver..." -ForegroundColor Cyan
        & $lightingScript -LightingDevice 0
    }
    else {
        Write-Warning "OMENLighting installer script not found at '$lightingScript'."
    }
}

Write-Host "3/4 Trusting MSIX signing certificate..." -ForegroundColor Cyan
Import-Certificate -FilePath $CerFile.FullName -CertStoreLocation "Cert:\LocalMachine\TrustedPeople" | Out-Null
Import-Certificate -FilePath $CerFile.FullName -CertStoreLocation "Cert:\LocalMachine\Root" | Out-Null

Write-Host "4/4 Installing MSIX package ($($MsixFile.Name))..." -ForegroundColor Cyan
$depDir = Join-Path $BundleAppDir "Dependencies\x64"
$deps = @()
if (Test-Path $depDir) {
    $deps += Get-ChildItem -Path $depDir -Filter "*.appx" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName
    $deps += Get-ChildItem -Path $depDir -Filter "*.msix" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName
}

if ($deps.Count -gt 0) {
    Add-AppxPackage -Path $MsixFile.FullName -DependencyPath $deps -ForceApplicationShutdown -ForceUpdateFromAnyVersion
}
else {
    Add-AppxPackage -Path $MsixFile.FullName -ForceApplicationShutdown -ForceUpdateFromAnyVersion
}

Write-Host "`nVerification:" -ForegroundColor Green
Get-Service -Name $ServiceName -ErrorAction SilentlyContinue | Format-Table Name, Status, StartType -AutoSize
Get-AppxPackage -Name "*VictusControlCenter*" | Select-Object Name, PackageFullName, Version | Format-List

# Remind if .NET 11 Desktop Runtime (x64) is missing on the target machine.
try {
    $dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($null -ne $dotnetCmd) {
        $fxCheck = (& $dotnetCmd.Source --list-runtimes 2>$null) | Out-String
        if ($fxCheck -notmatch "Microsoft\.WindowsDesktop\.App\s+11\.") {
            Write-Warning ".NET 11 Windows Desktop Runtime (x64) was not detected on PATH. Install .NET 11 Desktop Runtime (x64) if the app fails to launch."
        }
    }
}
catch {
    Write-Warning "Skipped .NET runtime check: $($_.Exception.Message)"
}

if ($RelaunchApp) {
    Write-Host "Relaunching VICTUS Control Center..." -ForegroundColor Cyan
    Start-Sleep -Seconds 1
    $installedPkg = Get-AppxPackage -Name "VictusControlCenter.App" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -ne $installedPkg -and -not [string]::IsNullOrWhiteSpace($installedPkg.PackageFamilyName)) {
        Start-Process -FilePath "explorer.exe" -ArgumentList "shell:AppsFolder\$($installedPkg.PackageFamilyName)!App"
    }
    else {
        Start-Process -FilePath "explorer.exe" -ArgumentList "victuscontrolcenter://open"
    }
}
