[CmdletBinding()]
param(
    [switch]$Launch
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Path $PSScriptRoot -Parent
$csprojPath = Join-Path $repoRoot "src\SplashDown.App\SplashDown.App.csproj"
$outputDir = Join-Path $repoRoot "dist\local"

$dotnetVersion = & dotnet --version
if ($LASTEXITCODE -ne 0) {
    throw "The .NET SDK is required to build SplashDown from source."
}
Write-Host "Using .NET SDK $dotnetVersion" -ForegroundColor Cyan

Write-Host "Publishing SplashDown locally into $outputDir..." -ForegroundColor Cyan
dotnet publish $csprojPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -o $outputDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

$exePath = Join-Path $outputDir "SplashDown.App.exe"
if (-not (Test-Path $exePath)) {
    throw "Expected output executable not found: $exePath"
}

Write-Host "Build complete: $exePath" -ForegroundColor Green

if ($Launch) {
    Write-Host "Launching SplashDown..." -ForegroundColor Cyan
    Start-Process -FilePath $exePath -WorkingDirectory $outputDir
}
