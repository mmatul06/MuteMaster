<#
.SYNOPSIS
    Publishes MuteMaster and compiles the Windows installer.

.DESCRIPTION
    Produces dist\MuteMaster-<version>-Setup.exe.

    The version is read from MuteMaster.csproj and passed to the installer
    script, so the csproj stays the single place a release number is set.

.EXAMPLE
    .\Installer\build-release.ps1
#>
[CmdletBinding()]
param(
    # Skip dotnet publish and package whatever is already in the publish folder.
    [switch] $SkipPublish
)

$ErrorActionPreference = 'Stop'

$repo    = Split-Path -Parent $PSScriptRoot
$csproj  = Join-Path $repo 'MuteMaster\MuteMaster.csproj'
$publish = Join-Path $repo 'MuteMaster\bin\Release\net9.0-windows\win-x64\publish'
$dist    = Join-Path $repo 'dist'

# --- Version -------------------------------------------------------------

[xml] $proj = Get-Content $csproj
$version = $proj.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw "No <Version> found in $csproj" }
Write-Host "MuteMaster $version" -ForegroundColor Cyan

# --- Locate ISCC ---------------------------------------------------------

$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $iscc) {
    throw "Inno Setup 6 not found. Install it with: winget install JRSoftware.InnoSetup"
}

# --- Publish -------------------------------------------------------------

if (-not $SkipPublish) {
    Write-Host "`nPublishing (self-contained win-x64)..." -ForegroundColor Cyan
    # Wipe first: a stale native DLL from an older runtime would otherwise be
    # swept up by the installer's wildcard and shipped alongside the new one.
    if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }

    dotnet publish $csproj -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
}

$exe = Join-Path $publish 'MuteMaster.exe'
if (-not (Test-Path $exe)) { throw "Publish output missing: $exe" }

# The installer ships the publish folder wholesale, so make sure the version
# actually built matches the one the installer will be stamped with.
$built = (Get-Item $exe).VersionInfo.ProductVersion -replace '\+.*$', ''
if ($built -ne $version) {
    throw "Built exe reports $built but the csproj says $version. Rebuild without -SkipPublish."
}

# --- Compile the installer ----------------------------------------------

Write-Host "`nCompiling installer..." -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $dist | Out-Null

& $iscc "/DAppVersion=$version" (Join-Path $PSScriptRoot 'MuteMaster.iss')
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }

$setup = Join-Path $dist "MuteMaster-$version-Setup.exe"
if (-not (Test-Path $setup)) { throw "Installer not produced: $setup" }

$sha = (Get-FileHash $setup -Algorithm SHA256).Hash
$mb  = [math]::Round((Get-Item $setup).Length / 1MB, 1)

Write-Host "`nDone." -ForegroundColor Green
Write-Host "  $setup"
Write-Host "  $mb MB"
Write-Host "  SHA256  $sha"
