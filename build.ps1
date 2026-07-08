<#
.SYNOPSIS
  Build a distributable Downbeat release: a self-contained, single-file Windows
  x64 exe that runs on any machine (no .NET install required), zipped into dist/.

.USAGE
  ./build.ps1                 # build using the <Version> in the csproj
  ./build.ps1 -Version 1.2.0  # override the version (stamps exe + names the zip)

.OUTPUT
  dist/Downbeat-v<version>-win-x64.zip   (the shippable archive)
  dist/Downbeat-v<version>-win-x64/      (the unzipped publish folder)

.NOTES
  The zip contains the app only, NOT the show content. Downbeat loads content
  via File -> Open Show at run time, so the show library ships separately.
#>
[CmdletBinding()]
param(
    [string]$Version
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$proj = Join-Path $root 'ShowApp/ShowApp.csproj'
$distDir = Join-Path $root 'dist'

# Resolve version: -Version arg wins, else read <Version> from the csproj.
if (-not $Version) {
    $csproj = Get-Content $proj -Raw
    if ($csproj -match '<Version>([^<]+)</Version>') { $Version = $Matches[1].Trim() }
    else { $Version = '1.0.0' }
}
Write-Host "Building Downbeat v$Version (self-contained, single-file, win-x64)..." -ForegroundColor Cyan

$outName = "Downbeat-v$Version-win-x64"
$publishDir = Join-Path $distDir $outName
$zipPath = Join-Path $distDir "$outName.zip"

# Clean any previous output for this version so the zip is pristine.
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

# Publish. -p:Dist=true flips on the distribution PropertyGroup in the csproj.
dotnet publish $proj `
    -c Release `
    -p:Dist=true `
    -p:Version=$Version `
    -o $publishDir `
    --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)" }

# Report what landed in the publish folder.
$exe = Join-Path $publishDir 'Downbeat.exe'
if (-not (Test-Path $exe)) { throw "Publish did not produce Downbeat.exe" }
$files = Get-ChildItem $publishDir -Recurse -File
$sizeMB = [math]::Round(($files | Measure-Object Length -Sum).Sum / 1MB, 1)
Write-Host "Published $($files.Count) files, $sizeMB MB -> $publishDir"

# Zip it for distribution.
Compress-Archive -Path (Join-Path $publishDir '*') -DestinationPath $zipPath -Force
$zipMB = [math]::Round((Get-Item $zipPath).Length / 1MB, 1)
Write-Host ""
Write-Host "DONE." -ForegroundColor Green
Write-Host "  Zip : $zipPath  ($zipMB MB)"
Write-Host "  Exe : $exe"
Write-Host ""
Write-Host "Distribute the zip via a GitHub Release (see build/RELEASE.md), or hand"
Write-Host "someone the zip directly — they unzip and run Downbeat.exe."
