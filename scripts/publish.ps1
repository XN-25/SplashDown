[CmdletBinding()]
param(
    [string]$Version = "",
    [string]$Runtime = "win-x64",
    [string]$DownloadBaseUrl = "https://github.com/XN-25/SplashDown/releases/download"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Path $PSScriptRoot -Parent
$csprojPath = Join-Path $repoRoot "src\SplashDown.App\SplashDown.App.csproj"
$distDir = Join-Path $repoRoot "dist"
$publishDir = Join-Path $distDir "SplashDown-$Runtime"
$iconSource = Join-Path $repoRoot "src\SplashDown.App\Assets\rocket.ico"
$issPath = Join-Path $PSScriptRoot "SplashDown.iss"

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$csprojXml = Get-Content -Path $csprojPath -Raw
    $versionNode = $csprojXml.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1
    if (-not $versionNode) {
        throw "Could not read <Version> from $csprojPath"
    }
    $Version = $versionNode.Trim()
}

if (-not (Test-Path $distDir)) {
    New-Item -ItemType Directory -Path $distDir -Force | Out-Null
}

Write-Host "Publishing SplashDown v$Version ($Runtime)..." -ForegroundColor Cyan
dotnet publish $csprojPath `
    -c Release `
    -r $Runtime `
    --self-contained true `
    -o $publishDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

$exePath = Join-Path $publishDir "SplashDown.exe"
$iconInPublish = Join-Path $publishDir "Assets\rocket.ico"
if (-not (Test-Path $exePath)) {
    throw "Missing published executable: $exePath"
}
if (-not (Test-Path $iconInPublish)) {
    throw "Missing published icon: $iconInPublish"
}

$zipName = "SplashDown-v$Version-$Runtime.zip"
$zipPath = Join-Path $distDir $zipName
if (Test-Path $zipPath) {
    Remove-Item -Path $zipPath -Force
}

Write-Host "Creating portable zip: $zipPath" -ForegroundColor Cyan
Compress-Archive -Path (Join-Path $publishDir "*") -DestinationPath $zipPath -CompressionLevel Optimal

$setupExePath = $null
$iscc = Get-Command iscc.exe -ErrorAction SilentlyContinue
$isccCandidates = @(
    $(if ($iscc) { $iscc.Source }),
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe",
    (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
) | Where-Object { $_ -and (Test-Path $_) }
$isccPath = $isccCandidates | Select-Object -First 1

if ($isccPath) {
    Write-Host "Compiling Inno Setup installer using $isccPath..." -ForegroundColor Cyan
    & $isccPath "/DAppVersion=$Version" "/DPublishDir=$publishDir" "/DSourceIcon=$iconSource" "/DOutputDir=$distDir" $issPath
    if ($LASTEXITCODE -ne 0) {
        throw "ISCC failed with exit code $LASTEXITCODE"
    }
    $candidateExe = Join-Path $distDir "SplashDown-Setup-v$Version.exe"
    if (Test-Path $candidateExe) {
        $setupExePath = $candidateExe
    }
} else {
    Write-Host "Note: Inno Setup (iscc.exe) not found; skipping Setup .exe build. Portable zip was created." -ForegroundColor Yellow
}

$zipHash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash
$checksumLines = @("$zipHash  $zipName")
if ($setupExePath) {
    $exeName = Split-Path -Path $setupExePath -Leaf
    $exeHash = (Get-FileHash -Path $setupExePath -Algorithm SHA256).Hash
    $checksumLines += "$exeHash  $exeName"
}

$sumsPath = Join-Path $distDir "SHA256SUMS.txt"
$sumsText = ($checksumLines -join "`r`n") + "`n"
[System.IO.File]::WriteAllText($sumsPath, $sumsText, (New-Object System.Text.UTF8Encoding($false)))

$baseTrimmed = $DownloadBaseUrl.TrimEnd('/')
$manifest = [ordered]@{
    version     = $Version
    downloadUrl = "$baseTrimmed/v$Version/$zipName"
    sha256      = $zipHash
    notes       = "SplashDown v$Version release"
}
$manifestPath = Join-Path $distDir "latest.json"
$manifestJson = $manifest | ConvertTo-Json -Depth 4
[System.IO.File]::WriteAllText($manifestPath, $manifestJson + "`n", (New-Object System.Text.UTF8Encoding($false)))

Write-Host ""
Write-Host "Release artifacts ready:" -ForegroundColor Green
Write-Host "  ZIP:      $zipPath"
Write-Host "  SHA256:   $zipHash"
if ($setupExePath) {
    Write-Host "  SETUP:    $setupExePath"
    Write-Host "  SHA256:   $exeHash"
}
Write-Host "  SUMS:     $sumsPath"
Write-Host "  MANIFEST: $manifestPath"
