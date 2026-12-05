#Requires -Version 5.1
<#
.SYNOPSIS
    Stages and packages the built Service + MSIX App + standalone installer scripts into a GitHub Release bundle.
.PARAMETER Configuration
    Build configuration (default: Release).
.PARAMETER OutputDir
    Directory where release artifacts (ZIP, MSIX, CER, SHA256SUMS.txt) are written (default: release-out).
.PARAMETER Version
    Expected 4-part version string. Auto-read from Directory.Build.props if omitted.
#>
[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [string]$OutputDir = "release-out",
    [string]$Version
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$RepoRoot = Split-Path -Parent $PSScriptRoot
$PropsPath = Join-Path $RepoRoot "Directory.Build.props"
$ManifestPath = Join-Path $RepoRoot "VictusControlCenter.App\Package.appxmanifest"

[xml]$propsXml = Get-Content -Path $PropsPath -Encoding UTF8
$propsVersion = ([string]$propsXml.Project.PropertyGroup.Version).Trim()

[xml]$manifestXml = Get-Content -Path $ManifestPath -Encoding UTF8
$ns = New-Object System.Xml.XmlNamespaceManager($manifestXml.NameTable)
$ns.AddNamespace("m", "http://schemas.microsoft.com/appx/manifest/foundation/windows10")
$identityNode = $manifestXml.SelectSingleNode("/m:Package/m:Identity", $ns)
$manifestVersion = ([string]$identityNode.GetAttribute("Version")).Trim()

if ($propsVersion -ne $manifestVersion) {
    throw "Version mismatch: Directory.Build.props='$propsVersion' vs Package.appxmanifest='$manifestVersion'."
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = $propsVersion
}
elseif ($Version.Trim() -ne $propsVersion) {
    throw "Requested version '$Version' does not match Directory.Build.props '$propsVersion'."
}

$ServiceBuildDir = Join-Path $RepoRoot "VictusControlCenter.Service\bin\x64\$Configuration\net11.0-windows10.0.19041.0\win-x64"
$ServiceExe = Join-Path $ServiceBuildDir "VictusControlCenter.Service.exe"
if (-not (Test-Path $ServiceExe)) {
    throw "Built service executable not found at '$ServiceExe'."
}

$AppPkgDir = Join-Path $RepoRoot "VictusControlCenter.App\bin\x64\$Configuration\net11.0-windows10.0.19041.0\win-x64\AppPackages\VictusControlCenter.App_${Version}_x64_Test"
if (-not (Test-Path $AppPkgDir)) {
    throw "MSIX AppPackages directory not found at '$AppPkgDir'."
}

$MsixFile = Get-ChildItem -Path $AppPkgDir -Filter "*.msix" | Select-Object -First 1
$CerFile = Get-ChildItem -Path $AppPkgDir -Filter "*.cer" | Select-Object -First 1
if (-not $MsixFile -or -not $CerFile) {
    throw "MSIX or CER file missing in '$AppPkgDir'."
}

$ResolvedOutDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
if (Test-Path $ResolvedOutDir) {
    Remove-Item -Path $ResolvedOutDir -Recurse -Force
}
New-Item -ItemType Directory -Path $ResolvedOutDir -Force | Out-Null

$BundleName = "VICTUS-Control-Center-v${Version}-win-x64"
$StageRoot = Join-Path $ResolvedOutDir "_stage"
$BundleDir = Join-Path $StageRoot $BundleName
New-Item -ItemType Directory -Path $BundleDir -Force | Out-Null

# Stage standalone installer scripts
$ReleaseScriptsSrc = Join-Path $PSScriptRoot "Bundle"
foreach ($scriptName in @("Install.ps1", "Install.cmd", "Uninstall.ps1")) {
    $srcPath = Join-Path $ReleaseScriptsSrc $scriptName
    if (-not (Test-Path $srcPath)) {
        throw "Missing release installer script: '$srcPath'."
    }
    Copy-Item -Path $srcPath -Destination (Join-Path $BundleDir $scriptName) -Force
}

$BundleScriptsDir = Join-Path $BundleDir "Scripts"
New-Item -ItemType Directory -Path $BundleScriptsDir -Force | Out-Null
Copy-Item -Path (Join-Path $PSScriptRoot "Install-OmenLightingDriver.ps1") -Destination (Join-Path $BundleScriptsDir "Install-OmenLightingDriver.ps1") -Force

# Stage Service binaries, drivers, and OMEN hardware profiles
$BundleServiceDir = Join-Path $BundleDir "Service"
New-Item -ItemType Directory -Path $BundleServiceDir -Force | Out-Null
Copy-Item -Path (Join-Path $ServiceBuildDir "*") -Destination $BundleServiceDir -Recurse -Force

# Stage MSIX, signing certificate, and optional dependencies
$BundleAppDir = Join-Path $BundleDir "App"
New-Item -ItemType Directory -Path $BundleAppDir -Force | Out-Null
Copy-Item -Path $MsixFile.FullName -Destination (Join-Path $BundleAppDir $MsixFile.Name) -Force
Copy-Item -Path $CerFile.FullName -Destination (Join-Path $BundleAppDir $CerFile.Name) -Force

$DepsSrc = Join-Path $AppPkgDir "Dependencies\x64"
if (Test-Path $DepsSrc) {
    $DepsDst = Join-Path $BundleAppDir "Dependencies\x64"
    New-Item -ItemType Directory -Path $DepsDst -Force | Out-Null
    Copy-Item -Path (Join-Path $DepsSrc "*") -Destination $DepsDst -Recurse -Force
}

# Guard against accidental private key leakage in staged bundle or output root
$leakedKeys = Get-ChildItem -Path $StageRoot -Recurse -File -Include "*.pfx","*.key","*.p12" -ErrorAction SilentlyContinue
if ($leakedKeys) {
    throw "Refusing to package private key file(s): $($leakedKeys.FullName -join ', ')"
}

$ZipPath = Join-Path $ResolvedOutDir "${BundleName}.zip"
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $StageRoot,
    $ZipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false)

# Remove staging folder and also copy standalone MSIX + CER to output root
Remove-Item -Path $StageRoot -Recurse -Force
Copy-Item -Path $MsixFile.FullName -Destination (Join-Path $ResolvedOutDir $MsixFile.Name) -Force
Copy-Item -Path $CerFile.FullName -Destination (Join-Path $ResolvedOutDir $CerFile.Name) -Force

$outLeakedKeys = Get-ChildItem -Path $ResolvedOutDir -Recurse -File -Include "*.pfx","*.key","*.p12" -ErrorAction SilentlyContinue
if ($outLeakedKeys) {
    throw "Refusing to publish private key file(s): $($outLeakedKeys.FullName -join ', ')"
}

# Generate SHA256SUMS.txt
$hashLines = Get-ChildItem -Path $ResolvedOutDir -File |
    Sort-Object Name |
    ForEach-Object {
        $h = (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        "$h  $($_.Name)"
    }
$ShaPath = Join-Path $ResolvedOutDir "SHA256SUMS.txt"
Set-Content -Path $ShaPath -Value $hashLines -Encoding Ascii

Write-Host "Release bundle ready in '$ResolvedOutDir':" -ForegroundColor Green
Get-ChildItem -Path $ResolvedOutDir -File | Select-Object Name, Length | Format-Table -AutoSize
