<#
.SYNOPSIS
    Runs unit tests and publishes KryonDesk as a portable single-file self-contained win-x64 executable
    along with its SHA-256 checksum file.
#>
param(
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [switch]$SkipTests
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$rootDir = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$slnPath = Join-Path $rootDir 'KryonDesk.slnx'
$appProj = Join-Path $rootDir 'src\KryonDesk.App\KryonDesk.App.csproj'
$distDir = Join-Path $rootDir "dist\$Runtime"
$exePath = Join-Path $distDir 'KryonDesk.exe'
$shaPath = Join-Path $distDir 'KryonDesk.exe.sha256'

Write-Host '============================================================'
Write-Host ' KryonDesk Portable Build & Publish'
Write-Host '============================================================'

if (-not $SkipTests) {
    Write-Host '[1/3] Running unit tests...'
    & dotnet test $slnPath -c $Configuration --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "Unit tests failed with exit code $LASTEXITCODE."
    }
}

Write-Host '[2/3] Publishing single-file self-contained win-x64 executable...'
New-Item -ItemType Directory -Force -Path $distDir | Out-Null
Get-ChildItem -Path $distDir -File | Remove-Item -Force

& dotnet publish $appProj `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $distDir `
    --nologo

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

if (-not (Test-Path $exePath)) {
    throw "Expected output binary not found: $exePath"
}

Get-ChildItem -Path $distDir -Filter '*.pdb' -File | Remove-Item -Force

Write-Host '[3/3] Generating SHA-256 checksum...'
$hashObj = Get-FileHash -Path $exePath -Algorithm SHA256
$hashHex = $hashObj.Hash.ToLowerInvariant()
$shaLine = "$hashHex  KryonDesk.exe"
[System.IO.File]::WriteAllText($shaPath, "$shaLine`r`n", [System.Text.Encoding]::ASCII)

$sizeMb = [Math]::Round(((Get-Item $exePath).Length / 1MB), 2)
Write-Host ''
Write-Host 'Build & Publish Summary:'
Write-Host "  Executable : $exePath ($sizeMb MB)"
Write-Host "  SHA-256    : $hashHex"
Write-Host "  Checksum   : $shaPath"
Write-Host '============================================================'
