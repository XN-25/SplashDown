# Installing SplashDown

SplashDown is a Windows desktop assistant built with WinUI 3 and .NET 8 (self-contained `win-x64`, no single-file bundling so WinUI 3 resources stay intact).

## Option 1: Prebuilt Installer or Portable Zip

1. Go to the [SplashDown Releases](https://github.com/XN-25/SplashDown/releases) page.
2. Download either:
   - **`SplashDown-Setup-v<version>.exe`** (per-user installer; installs to `%LOCALAPPDATA%\Programs\SplashDown`, adds a Start Menu shortcut and optional Desktop shortcut, no admin required), or
   - **`SplashDown-v<version>-win-x64.zip`** (portable; extract anywhere and run `SplashDown.exe`).
3. Verify the download against **`SHA256SUMS.txt`** from the same release:
   ```powershell
   Get-FileHash .\SplashDown-Setup-v0.1.0.exe -Algorithm SHA256
   Get-FileHash .\SplashDown-v0.1.0-win-x64.zip -Algorithm SHA256
   ```
4. **Windows SmartScreen**: unsigned open-source builds may show "Windows protected your PC". Verify the SHA-256 hash matches `SHA256SUMS.txt`, then click **More info** -> **Run anyway**.

> **Updates**: SplashDown checks `https://github.com/XN-25/SplashDown/releases/latest/download/latest.json` over HTTPS only, verifies the downloaded zip's SHA-256 hash before extracting, and rejects unsafe archive paths.

## Option 2: Build Locally from Source (Power Users)

Requires the **.NET 8 SDK** (or newer with .NET 8 targeting) on Windows x64.

```powershell
git clone https://github.com/XN-25/SplashDown.git
cd SplashDown
powershell -ExecutionPolicy Bypass -File .\scripts\build-local.ps1
```

This publishes a self-contained Release build to `dist\local\SplashDown.exe`.
Pass `-Launch` to start SplashDown immediately after compiling:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build-local.ps1 -Launch
```

## Automated GitHub Actions Release

Pushing a `v*` tag (e.g. `v0.1.0`) triggers [`.github/workflows/release.yml`](../.github/workflows/release.yml), which builds in Release, runs all offline tests, compiles the Inno Setup installer, verifies all 4 artifacts, uploads them to Actions artifacts, and publishes the GitHub Release (`SplashDown-Setup-vX.Y.Z.exe`, portable `.zip`, `SHA256SUMS.txt`, and `latest.json`). You can also trigger it manually from the Actions tab (`workflow_dispatch`).

## GitHub Release Checklist

1. Bump `<Version>`, `<AssemblyVersion>`, and `<FileVersion>` in `src/SplashDown.App/SplashDown.App.csproj`.
2. Run `dotnet build SplashDown.sln` (0 warnings, 0 errors) and `dotnet test SplashDown.sln --no-build`.
3. Run `.\scripts\publish.ps1` (install [Inno Setup 6](https://jrsoftware.org/isinfo.php) first to also produce `dist\SplashDown-Setup-v<version>.exe`; otherwise only the portable `.zip` is generated).
4. Create a GitHub Release tagged `v<version>` and upload:
   - `dist/SplashDown-v<version>-win-x64.zip`
   - `dist/SplashDown-Setup-v<version>.exe` (if built)
   - `dist/SHA256SUMS.txt`
   - `dist/latest.json`
5. Confirm `https://github.com/XN-25/SplashDown/releases/latest/download/latest.json` resolves and matches the uploaded zip hash.
