#Requires -Version 5.1
<#
.SYNOPSIS
    Installs VictusControlCenterService (LocalSystem), trusts the dev certificate, and sideloads the VictusControlCenter.App MSIX package.
.PARAMETER InstallLightingDriver
    Also install the OMENLighting VHF driver for Windows Dynamic Lighting (LampArray).
.PARAMETER Configuration
    Build configuration (default: Release).
#>
[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [switch]$InstallLightingDriver,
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

$RepoRoot = Split-Path -Parent $PSScriptRoot

if (-not $SkipBuild) {
    Write-Host "0/3 Building VictusControlCenter.sln ($Configuration|x64)..." -ForegroundColor Cyan
    $SlnPath = Join-Path $RepoRoot "VictusControlCenter.sln"
    & dotnet build $SlnPath -c $Configuration -p:Platform=x64 -m:1 --disable-build-servers
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed with exit code $LASTEXITCODE."
    }
}

Write-Host "1/3 Installing VictusControlCenterService..." -ForegroundColor Cyan
& (Join-Path $PSScriptRoot "Install-OmenControlService.ps1") -Configuration $Configuration -SkipBuild:$true

if ($InstallLightingDriver) {
    Write-Host "Installing OMENLighting VHF driver..." -ForegroundColor Cyan
    & (Join-Path $PSScriptRoot "Install-OmenLightingDriver.ps1") -LightingDevice 0
}

$AppPackagesRoot = Join-Path $RepoRoot "VictusControlCenter.App\bin\x64\$Configuration\net11.0-windows10.0.19041.0\win-x64\AppPackages"
$PkgDir = Get-ChildItem -Path $AppPackagesRoot -Directory -Filter "VictusControlCenter.App_*_x64_Test" -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 1 -ExpandProperty FullName

if (-not $PkgDir) {
    throw "MSIX package folder not found under '$AppPackagesRoot'. Build VictusControlCenter.sln in $Configuration|x64 first."
}

$CerPath = Get-ChildItem -Path $PkgDir -Filter "*.cer" | Select-Object -First 1 -ExpandProperty FullName
$MsixPath = Get-ChildItem -Path $PkgDir -Filter "*.msix" | Select-Object -First 1 -ExpandProperty FullName

if (-not $CerPath -or -not $MsixPath) {
    throw "MSIX package or certificate not found in '$PkgDir'. Build VictusControlCenter.sln in $Configuration|x64 first."
}

Write-Host "2/3 Trusting MSIX signing certificate..." -ForegroundColor Cyan
Import-Certificate -FilePath $CerPath -CertStoreLocation "Cert:\LocalMachine\TrustedPeople" | Out-Null
Import-Certificate -FilePath $CerPath -CertStoreLocation "Cert:\LocalMachine\Root" | Out-Null

Write-Host "3/3 Installing MSIX package..." -ForegroundColor Cyan
$depDir = Join-Path $PkgDir "Dependencies\x64"
$deps = @()
if (Test-Path $depDir) {
    $deps += Get-ChildItem -Path $depDir -Filter "*.appx" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName
    $deps += Get-ChildItem -Path $depDir -Filter "*.msix" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName
}

if ($deps.Count -gt 0) {
    Add-AppxPackage -Path $MsixPath -DependencyPath $deps -ForceApplicationShutdown -ForceUpdateFromAnyVersion
}
else {
    Add-AppxPackage -Path $MsixPath -ForceApplicationShutdown -ForceUpdateFromAnyVersion
}

Write-Host "`nVerification:" -ForegroundColor Green
Get-Service -Name "VictusControlCenterService" | Format-Table Name, Status, StartType -AutoSize
Get-AppxPackage -Name "*VictusControlCenter*" | Select-Object Name, PackageFullName, Version | Format-List
