using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SplashDown.App;

/// <summary>A published update manifest (latest.json).</summary>
public sealed record UpdateManifest(
    string Version,
    string DownloadUrl,
    string Sha256,
    string Notes);

/// <summary>Outcome of an update availability check.</summary>
public enum UpdateCheckStatus
{
    NotConfigured,
    UpToDate,
    UpdateAvailable,
    Failed
}

/// <summary>Result of an update availability check.</summary>
public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string Message,
    UpdateManifest? Manifest = null);

/// <summary>Result of a verified update download.</summary>
public sealed record UpdateDownloadResult(
    bool Success,
    string Message,
    string? FilePath = null);

/// <summary>
/// SHA-256 verified auto-updater. All network access is injectable for
/// offline tests; the default uses HttpClient over HTTPS only.
/// </summary>
public sealed class UpdateService
{
    private readonly Func<Uri, CancellationToken, Task<byte[]>>? _fetchBytes;
    private readonly Version? _currentVersion;

    public UpdateService()
        : this(null, null)
    {
    }

    public UpdateService(
        Func<Uri, CancellationToken, Task<byte[]>>? fetchBytes,
        Version? currentVersion)
    {
        _fetchBytes = fetchBytes;
        _currentVersion = currentVersion;
    }

    /// <summary>
    /// Reads the entry assembly version as a 3-part string (e.g. "0.1.0").
    /// </summary>
    public static string CurrentVersionString
    {
        get
        {
            var version = Assembly.GetEntryAssembly()?.GetName().Version
                ?? Assembly.GetExecutingAssembly().GetName().Version;
            if (version is null)
            {
                return "0.0.0";
            }

            return version.Major + "." + version.Minor + "." + version.Build;
        }
    }

    public Task<UpdateCheckResult> CheckForUpdateAsync(string? manifestUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(manifestUrl))
        {
            return Task.FromResult(new UpdateCheckResult(
                UpdateCheckStatus.NotConfigured,
                "Updates aren't configured for this build yet."));
        }

        if (!manifestUrl.TrimStart().StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new UpdateCheckResult(
                UpdateCheckStatus.Failed,
                "Update manifest URL must use HTTPS."));
        }

        return CheckForUpdateCoreAsync(manifestUrl.Trim(), ct);
    }

    private async Task<UpdateCheckResult> CheckForUpdateCoreAsync(string url, CancellationToken ct)
    {
        byte[]? json;
        try
        {
            json = await FetchAsync(url, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            json = null;
        }
        catch
        {
            json = null;
        }

        if (json is null)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.Failed,
                "No published update found yet.");
        }

        string? versionText;
        string? downloadUrl;
        string? sha256;
        string notes;
        try
        {
            var manifestText = Encoding.UTF8.GetString(json).TrimStart('\uFEFF');
            using var document = JsonDocument.Parse(manifestText);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !TryGetStringProperty(root, "version", out versionText) ||
                !TryGetStringProperty(root, "downloadUrl", out downloadUrl) ||
                !TryGetStringProperty(root, "sha256", out sha256) ||
                string.IsNullOrWhiteSpace(versionText) ||
                string.IsNullOrWhiteSpace(downloadUrl) ||
                string.IsNullOrWhiteSpace(sha256))
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.Failed,
                    "Update manifest is invalid.");
            }

            notes = string.Empty;
            if (root.TryGetProperty("notes", out var notesToken) &&
                notesToken.ValueKind == JsonValueKind.String)
            {
                notes = notesToken.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.Failed,
                "Update manifest is invalid.");
        }

        if (!Version.TryParse(versionText, out var manifestVersion))
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.Failed,
                "Update manifest version is invalid.");
        }

        if (!downloadUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.Failed,
                "Manifest download URL must use HTTPS.");
        }

        if (!IsSha256Hex(sha256))
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.Failed,
                "Manifest sha256 is invalid.");
        }

        var current = _currentVersion ?? ParseVersion(CurrentVersionString);
        var normalizedManifest = NormalizeVersion(manifestVersion);
        var normalizedCurrent = current is null ? null : NormalizeVersion(current);
        if (normalizedCurrent is null || normalizedManifest.CompareTo(normalizedCurrent) > 0)
        {
            var currentText = current is null ? CurrentVersionString : FormatVersion(current);
            return new UpdateCheckResult(
                UpdateCheckStatus.UpdateAvailable,
                $"Update available: v{versionText} (current v{currentText}).",
                new UpdateManifest(versionText, downloadUrl, sha256, notes));
        }

        return new UpdateCheckResult(
            UpdateCheckStatus.UpToDate,
            "Already up to date.");
    }

    public async Task<UpdateDownloadResult> DownloadAndVerifyAsync(
        UpdateManifest manifest,
        string downloadDirectory,
        CancellationToken ct,
        IProgress<int>? progressPercent = null)
    {
        if (string.IsNullOrWhiteSpace(manifest.DownloadUrl) ||
            !manifest.DownloadUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            !IsSha256Hex(manifest.Sha256))
        {
            return new UpdateDownloadResult(false, "Update manifest is invalid.");
        }

        byte[]? zipBytes;
        try
        {
            if (_fetchBytes is not null)
            {
                zipBytes = await FetchAsync(manifest.DownloadUrl, ct).ConfigureAwait(false);
                progressPercent?.Report(100);
            }
            else
            {
                zipBytes = await DownloadStreamedAsync(manifest.DownloadUrl, ct, progressPercent).ConfigureAwait(false);
            }
        }
        catch
        {
            zipBytes = null;
        }

        if (zipBytes is null)
        {
            return new UpdateDownloadResult(false, "Update download failed.");
        }

        Directory.CreateDirectory(downloadDirectory);
        var tempPath = Path.Combine(downloadDirectory, Path.GetRandomFileName() + ".zip");
        File.WriteAllBytes(tempPath, zipBytes);

        var actualHash = Convert.ToHexString(SHA256.HashData(zipBytes));
        if (!string.Equals(actualHash, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(tempPath);
            return new UpdateDownloadResult(false, "Update failed integrity check.");
        }

        return new UpdateDownloadResult(true, "Update downloaded and verified.", tempPath);
    }

    /// <summary>
    /// Extracts a zip archive into <paramref name="stagingDirectory"/>,
    /// rejecting any entry whose resolved path escapes the staging root
    /// (Zip Slip protection).
    /// </summary>
    public static void ExtractSafely(string zipPath, string stagingDirectory)
    {
        var root = Path.GetFullPath(stagingDirectory);
        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        if (!Directory.Exists(root))
        {
            Directory.CreateDirectory(root);
        }

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name) ||
                entry.FullName.EndsWith('/') ||
                entry.FullName.EndsWith('\\'))
            {
                continue;
            }

            var fullPath = Path.GetFullPath(Path.Combine(root, entry.FullName));
            if (!fullPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Zip slip detected: " + entry.FullName);
            }

            var destinationDirectory = Path.GetDirectoryName(fullPath);
            if (destinationDirectory is not null && !Directory.Exists(destinationDirectory))
            {
                Directory.CreateDirectory(destinationDirectory);
            }

            entry.ExtractToFile(fullPath, overwrite: true);
        }
    }

    /// <summary>
    /// Extracts the verified update into the staging directory, writes
    /// apply-update.ps1, and launches the detached helper that waits for
    /// the current process to exit, copies the staged files over the
    /// install directory and relaunches SplashDown.exe.
    /// </summary>
    public void StageAndScheduleRestart(string verifiedZipPath, string installDirectory, int currentPid)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var stagingDirectory = Path.Combine(localAppData, "SplashDown", "updates");
        var payloadDirectory = Path.Combine(stagingDirectory, "payload");
        if (Directory.Exists(payloadDirectory))
        {
            Directory.Delete(payloadDirectory, recursive: true);
        }

        Directory.CreateDirectory(payloadDirectory);
        ExtractSafely(verifiedZipPath, payloadDirectory);

        var applyPath = Path.Combine(stagingDirectory, "apply-update.ps1");
        File.WriteAllText(applyPath, BuildApplyUpdateScript(payloadDirectory, installDirectory, currentPid));

        var startInfo = BuildApplyUpdateStartInfo(applyPath);
        System.Diagnostics.Process.Start(startInfo);
    }

    internal static System.Diagnostics.ProcessStartInfo BuildApplyUpdateStartInfo(string applyPath)
    {
        return new System.Diagnostics.ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File \"" + applyPath + "\"",
            UseShellExecute = true,
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
        };
    }

    private static string BuildApplyUpdateScript(
        string payloadDirectory,
        string installDirectory,
        int currentPid)
    {
        var escapedPayload = payloadDirectory.Replace("'", "''", StringComparison.Ordinal);
        var escapedInstall = installDirectory.Replace("'", "''", StringComparison.Ordinal);
        var script = @"$targetPid = __PID__
while ($true) {
    Start-Sleep -Milliseconds 500
    $p = Get-Process -Id $targetPid -ErrorAction SilentlyContinue
    if ($null -eq $p) { break }
}
$source = '__STAGING__'
$dest = '__INSTALL__'
Get-ChildItem -Path $source -Recurse -File | ForEach-Object {
    $rel = $_.FullName.Substring($source.Length).TrimStart('\')
    $target = Join-Path $dest $rel
    $targetDir = Split-Path -Path $target -Parent
    if (-not (Test-Path $targetDir)) {
        New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
    }
    Copy-Item -Path $_.FullName -Destination $target -Force
}
$exe = Join-Path $dest 'SplashDown.exe'
if (Test-Path $exe) { Start-Process -FilePath $exe -WorkingDirectory $dest }";
        script = script
            .Replace("__PID__", currentPid.ToString(), StringComparison.Ordinal)
            .Replace("__STAGING__", escapedPayload, StringComparison.Ordinal)
            .Replace("__INSTALL__", escapedInstall, StringComparison.Ordinal);
        return script;
    }

    private async Task<byte[]?> FetchAsync(string url, CancellationToken ct)
    {
        if (_fetchBytes is not null)
        {
            return await _fetchBytes(new Uri(url), ct).ConfigureAwait(false);
        }

        using var client = new HttpClient();
        return await client.GetByteArrayAsync(url, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Streams a download in 64 KB chunks and reports integer progress
    /// (0..100) whenever Content-Length is known and the integer value
    /// advances. Returns null on cancellation or transport failure.
    /// </summary>
    private static async Task<byte[]?> DownloadStreamedAsync(
        string url,
        CancellationToken ct,
        IProgress<int>? progressPercent)
    {
        using var client = new HttpClient();
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        response.EnsureSuccessStatusCode();

        var totalLength = response.Content.Headers.ContentLength;
        var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

        using var ms = new MemoryStream();
        var buffer = new byte[64 * 1024];
        var totalRead = 0L;
        var lastReported = -1;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await ms.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
            totalRead += read;

            if (totalLength is { } len && len > 0)
            {
                var pct = (int)((totalRead * 100) / len);
                if (pct > lastReported && pct <= 100)
                {
                    lastReported = pct;
                    progressPercent?.Report(pct);
                }
            }
        }

        progressPercent?.Report(100);
        return ms.ToArray();
    }

    private static bool TryGetStringProperty(JsonElement element, string name, out string? value)
    {
        value = null;
        if (!element.TryGetProperty(name, out var token) || token.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = token.GetString();
        return true;
    }

    private static bool IsSha256Hex(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length != 64)
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!Uri.IsHexDigit(character))
            {
                return false;
            }
        }

        return true;
    }

    private static Version NormalizeVersion(Version version) =>
        new(
            Math.Max(0, version.Major),
            Math.Max(0, version.Minor),
            Math.Max(0, version.Build),
            Math.Max(0, version.Revision));

    private static string FormatVersion(Version version) =>
        $"{Math.Max(0, version.Major)}.{Math.Max(0, version.Minor)}.{Math.Max(0, version.Build)}";

    private static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !Version.TryParse(text, out var version))
        {
            return null;
        }

        return version;
    }
}
